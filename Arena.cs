using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Saves.Validation;

namespace TrainingGround;

[ModInitializer(nameof(Initialize))]
public static class Plugin
{
    internal static readonly MegaCrit.Sts2.Core.Logging.Logger Log = new("TrainingGround", LogType.Generic);
    public static void Initialize()
    {
        try
        {
            Diagnostics.Attach();
            PatchSetup.EnsureMenu();
            Log.Info($"TrainingGround {typeof(Plugin).Assembly.GetName().Version?.ToString(3)} ready");
        }
        catch (Exception e)
        {
            Log.Error("TrainingGround disabled: " + e);
        }
    }
}

// The only entry to a session is Start on NMainMenu. Keep the same player while
// changing encounters. A character owns its deck, animation controllers, orbs,
// companions, etc., so switching characters replaces the temporary run as a unit.
internal static class Arena
{
    private static ProgressState? _originalProgress;
    private static bool _transition;
    private static bool _replacing;
    private static bool _ended;
    private static bool _won;
    // A victory hook can resume after CleanUp or after a new training room
    // has been installed. Remember only runs created here, without rooting them.
    private static readonly ConditionalWeakTable<RunState, object> TrainingRuns = new();
    internal static bool IsTrainingRun(IRunState? run) =>
        run is RunState state && TrainingRuns.TryGetValue(state, out _);

    internal static bool IsTrainingRoom(AbstractRoom? room) =>
        room is CombatRoom combat && IsTrainingRun(combat.CombatState.RunState);

    internal static bool IsCurrentRoom(CombatRoom room) =>
        Player is { } player && ReferenceEquals(player.RunState.CurrentRoom, room) &&
        ReferenceEquals(player.Creature.CombatState, room.CombatState);

    // The native manager clears IsInProgress before awaiting victory hooks.
    // A finished result already belongs to the player and may be retried.
    private static bool Settling => !_ended && Player?.RunState.CurrentRoom is CombatRoom room &&
        IsCurrentRoom(room) && CombatManager.Instance is
            { CurrentCombatId: not null, IsStarting: false, IsOverOrEnding: true };
    private static Player? _owner;
    private static int _appliedLevel;
    private static string[] _appliedDominions = [];
    private static Presets.Data? _fieldPreset;
    internal static bool Restoring { get; private set; }
    public static bool Active => _originalProgress != null;
    public static bool Ready => Active && !_transition && !_ended && Player != null &&
        !RunManager.Instance.IsChangingRooms && !RunManager.Instance.IsCleaningUp;
    public static Player? Player => Active ? _owner : null;
    public static MonsterModel? Opponent { get; private set; }
    // Keep picks, not expanded encounters. Each restart creates fresh companions.
    internal static IReadOnlyList<MonsterModel> Lineup { get; private set; } = [];
    internal static ActModel? LineupMap { get; private set; }
    public static bool Busy => _transition;
    public static bool Editing => !_ended && (ItemsUi.Busy || PlayerTools.Busy || ExtraResource.Busy || DrawPicker.Busy || Behaviors.Busy);
    public static bool Ended => _ended;
    public static IEnumerable<CharacterModel> Heroes =>
        ModelDb.AllCharacters.Where(c => c is not (RandomCharacter or RotatingCharacter));

    public static void Notify(string message)
    {
        Plugin.Log.Info(message);
        if (Active) ArenaUi.Toast(message);
    }

    public static async Task Start()
    {
        if (Active || _transition || NGame.Instance?.MainMenu == null || RunManager.Instance.IsInProgress) return;
        bool stoppedMenuMusic = false;
        _transition = true;
        try
        {
            var saves = SaveManager.Instance;
            if (saves.CurrentRunSaveTask is { IsCompleted: false } saving) await saving;
            if (NGame.Instance?.MainMenu == null || RunManager.Instance.IsInProgress) return;
            // Fail before touching progress, music or the run if any guard cannot bind.
            PatchSetup.EnsureTraining();
            // ToSerializable alone shares mutable statistics. A JSON round trip
            // creates detached lists and objects even for per-enemy counters.
            var data = JsonSerializationUtility.FromJson<SerializableProgress>(
                JsonSerializationUtility.ToJson(saves.Progress.ToSerializable())).SaveData
                ?? throw new InvalidOperationException(Lang.Text("无法创建独立训练进度"));
            var detached = ProgressState.FromSerializable(data, new DeserializationContext());
            detached.EnableFtues = false;
            _originalProgress = saves.Progress;
            saves.Progress = detached;
            SkinBridge.EnableCompatibility();
            ArenaUi.Attach();
            var start = Presets.StartConfig.Load(out var warning);
            Player? prepared = null;
            Difficulty.Restore(start.Level, start.Dominions);
            try
            {
                if (start.Build != null) prepared = Presets.DecodeInventory(start.Build, true);
            }
            catch (Exception e)
            {
                Plugin.Log.Warn("默认开场不可用 " + e.Message);
                warning = (warning == null ? "" : warning + " · ") +
                    (e is System.IO.InvalidDataException ? e.Message + "，" : "") + Lang.Text("暂用角色初始构筑");
                start = start with { Build = null };
            }
            var opponents = start.Opponents();
            Lineup = opponents;
            LineupMap = Presets.ResolveMap(start.Build, opponents);
            Opponent = Lineup[0];
            ArenaUi.Loading(Lang.Text("准备训练场"));
            // We bypass NCharacterSelectScreen.BeginRun, which normally ends
            // the menu track before NRun starts its own music controller.
            if (NAudioManager.Instance is { } audio)
            {
                audio.StopMusic();
                stoppedMenuMusic = true;
            }
            await NewSession(start.Character, false, prepared);
            if (start.Build?.Floor is int floor) TrainingFloor.ApplyFloor(floor);
            await Fight(Opponent, field: start.Build);
            if (Presets.RecoverySaved)
            {
                warning = Lang.Text("上次未能恢复的构筑已另存到训练预设") + (warning == null ? "" : " · " + warning);
                Presets.RecoverySaved = false;
            }
            if (SkinBridge.BackgroundWarning is { } scenery)
                warning = warning == null ? scenery : warning + "\n" + scenery;
            Notify(warning ?? Lang.Text("点左上头像换人  ·  右键角色或怪物换肤  ·  右侧图鉴换怪"));
        }
        catch (Exception ex)
        {
            Plugin.Log.Error("进入训练场失败 " + ex);
            if (Active) await LeaveAfterError(stoppedMenuMusic);
            if (NGame.Instance?.MainMenu is { } menu)
            {
                var dialog = new AcceptDialog
                {
                    Title = Lang.Text("训练场"), DialogText = Lang.Text("训练场载入失败，已返回主菜单。\n") + ex.GetBaseException().Message,
                    OkButtonText = Lang.Text("确定"), Exclusive = true
                };
                dialog.VisibilityChanged += () => { if (!dialog.Visible) dialog.QueueFree(); };
                menu.AddChild(dialog);
                dialog.PopupCentered(new Vector2I(590, 210));
            }
        }
        finally { FinishTransition(); }
    }

    public static Task ChooseHero(CharacterModel hero) => Change(hero, null, reset: true);
    public static Task ChooseEnemy(MonsterModel enemy) => ChooseLineup([enemy]);
    internal static Task ChooseFromBook(MonsterCatalog.Row[] rows) => rows.Length == 0
        ? Task.CompletedTask : Change(null, rows.Select(r => r.Monster).ToArray(), reset: false,
            map: rows.Length == 1 ? MonsterCatalog.MapFor(rows[0]) : null);
    internal static Task ChooseLineup(IReadOnlyList<MonsterModel> picks) => picks.Count == 0
        ? Task.CompletedTask : Change(null, picks.ToArray(), reset: false);
    public static Task Restart() => Change(null, null, reset: false);
    internal static Task Reconfigure() => Change(null, null, reset: false, reconfigure: true);

    internal static Task LoadPreset(Player restored, MonsterModel[] picks, int? floor, Presets.Data? data = null) =>
        Change(null, picks, reset: false, prepared: restored, presetFloor: floor, preset: data,
            map: Presets.ResolveMap(data, picks));

    internal static Task SwapBuild(Player restored) =>
        Change(null, null, reset: false, prepared: restored, presetFloor: TrainingFloor.CurrentFloor,
            previousFloor: _owner?.RunState.TotalFloor);

    private static OpeningSnapshot? _opening;
    internal static bool CanReloadOpening => Active && !Busy && _opening != null && (_ended || Ready);

    internal static async Task ReloadOpening()
    {
        if (!Active || Busy) return;
        if (_opening is not { } saved) { Notify(Lang.Text("本场没有可恢复的开局")); return; }
        if (Editing || (!_ended && (!Ready || Player is not { } player ||
            player.Creature.CombatState is not { } battle || !new TrainingItems(player, battle).CanEdit)))
        {
            Notify(Lang.Text("请等到自己的出牌阶段再回到开局"));
            return;
        }
        try
        {
            var restored = saved.Restore();
            await Change(null, saved.Picks, reset: false, prepared: restored,
                presetFloor: saved.ManualFloor, reload: saved);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warn("无法读取本场开局 " + ex);
            Notify(Lang.Text("无法读取本场开局，请检查角色和物品"));
        }
    }

    private static async Task Change(CharacterModel? hero, MonsterModel[]? picks, bool reset,
        bool reconfigure = false, Player? prepared = null, int? presetFloor = null, OpeningSnapshot? reload = null,
        int? previousFloor = null, Presets.Data? preset = null, ActModel? map = null)
    {
        if (!Active || _transition || _owner == null || Opponent == null) return;
        if (Editing) { Notify(Lang.Text("请先完成当前操作")); return; }
        if (Settling)
        {
            // A preset or difficulty picker may have staged its new level already.
            if (reconfigure || preset != null) Difficulty.Restore(_appliedLevel, _appliedDominions);
            Notify(Lang.Text("战斗正在结算，请稍后再试"));
            return;
        }
        var previousLineup = Lineup;
        var previousMap = LineupMap;
        var proposed = picks ?? previousLineup;
        if (proposed.Count > BattleRules.MaxPicks) { Notify(BattleRules.LineupLimit); return; }
        var enemy = picks?[0];
        // An unlocked swap can preflight the actual encounter and reuse it.
        // A seeded swap must generate it on the new run, after restoring RNG
        // and floor. Only validate the requested slots on the outgoing run.
        EncounterModel? next = null;
        if (enemy != null && prepared == null && !_ended &&
            !RunManager.Instance.HasRunEnded && !_owner.Creature.IsDead)
        {
            try
            {
                if (TrainingSeed.Selected != null) BattleRules.ValidatePicks(proposed);
                else next = BattleRules.CreateFormation(proposed, _owner.RunState);
            }
            catch (Exception e)
            {
                Plugin.Log.Warn($"无法创建 {enemy.Id} 的训练编队 {e}");
                var reason = e is InvalidOperationException && e.Message.Length <= 34 ? e.Message : Lang.Text("无法生成这组对手");
                Notify(reason + Lang.Text("，已保留当前战斗"));
                return;
            }
        }
        _transition = true;
        var previous = Opponent;
        var oldPlayer = _owner;
        int oldTotal = oldPlayer.RunState.TotalFloor;
        Presets.Data? rollback = null;
        var field = preset ?? (reconfigure || reset || (picks != null && reload == null) ? null : _fieldPreset);
        try
        {
            rollback = Presets.CaptureRecovery(oldPlayer, previous, _appliedLevel, _appliedDominions);
            ArenaUi.Loading(reload != null ? Lang.Text("回到本场开局") : prepared != null ? Lang.Text("载入训练预设") : reconfigure ? Lang.Text("调整训练难度") :
                hero != null ? Lang.Text("更换角色") : enemy != null ? Lang.Text("更换对手") : Lang.Text("重新挑战"));
            await NextFrame();
            if (!Active) return;
            if (Settling)
            {
                Difficulty.Restore(_appliedLevel, _appliedDominions);
                Notify(Lang.Text("战斗正在结算，请稍后再试"));
                return;
            }
            // A fixed seed needs a fresh run before rewinding the opening RNG.
            // The normal quick retry keeps the existing run and advances it.
            if (reset || reconfigure || prepared != null || TrainingSeed.Selected != null ||
                RunManager.Instance.HasRunEnded || _owner.Creature.IsDead)
            {
                next = null;
                if (reload != null) Difficulty.Restore(reload.DifficultyIndex, reload.Dominions);
                await NewSession(hero ?? _owner.Character, !reset, prepared, reload);
                if ((prepared == null ? rollback.Floor : presetFloor) is int floor) TrainingFloor.ApplyFloor(floor);
                else if (previousFloor is int total) TrainingFloor.RestoreProgress(Math.Max(0, total - 1));
                else if (TrainingSeed.Selected != null && reload == null && preset == null && !reset && !reconfigure)
                    TrainingFloor.RestoreProgress(Math.Max(0, oldTotal - 1));
            }
            else
                _owner.Creature.SetCurrentHpInternal(_owner.Creature.MaxHp);
            Lineup = proposed;
            if (picks != null && reload == null) LineupMap = map;
            await Fight(enemy ?? previous, next, reload, field);
        }
        catch (Exception e)
        {
            Plugin.Log.Error("换场失败 " + e);
            if (!Active) return;
            Lineup = previousLineup;
            LineupMap = previousMap;
            Opponent = previous;
            try
            {
                Difficulty.Restore(_appliedLevel, _appliedDominions);
                if (rollback == null)
                {
                    Notify(Lang.Text("无法备份当前构筑，未切换，请检查角色或物品模组"));
                    return;
                }
                var restored = Presets.Decode(rollback);
                await NewSession(restored.Character, true, restored);
                if (rollback.Floor is int floor) TrainingFloor.ApplyFloor(floor);
                else TrainingFloor.RestoreProgress(Math.Max(0, oldTotal - 1));
                await Fight(previous, field: rollback);
                Notify(Lang.Text("加载失败，已恢复原构筑和对手，重新发牌"));
            }
            catch (Exception re)
            {
                Plugin.Log.Error("恢复失败 " + re);
                if (rollback != null) Presets.SaveRecovery(rollback);
                await LeaveAfterError();
            }
        }
        finally { FinishTransition(); }
    }

    private static async Task NewSession(CharacterModel hero, bool keepInventory, Player? prepared = null,
        OpeningSnapshot? reload = null)
    {
        var game = NGame.Instance!;
        var manager = RunManager.Instance;
        var snapshot = keepInventory && prepared == null ? _owner?.ToSerializable() : null;
        var order = snapshot == null ? null : OpeningOrder.Export(_owner!);
        _replacing = true;
        try
        {
            if (manager.IsInProgress)
            {
                manager.CleanUp();
                // Detach the old NRun before starting another NetSingleplayerGameService.
                game.RootSceneContainer.SetCurrentScene(new Control { Name = "TrainingRoomLoading" });
                await NextFrame();
            }
            if (!Active) throw new OperationCanceledException();
            _ended = false;
            Restoring = snapshot != null || prepared != null;
            if (prepared != null)
            {
                _owner = prepared;
            }
            else if (snapshot != null)
            {
                // Only the live inventory passes through here. Explicit presets
                // and rollback snapshots were already prepared by the caller.
                order = OpeningOrder.ApplyDeckChange(snapshot, _appliedLevel, order);
                _owner = RestoreInventory(snapshot);
                OpeningOrder.Import(_owner, order);
            }
            else
            {
                _owner = MegaCrit.Sts2.Core.Entities.Players.Player.CreateForNewRun(hero,
                    SaveManager.Instance.GenerateUnlockStateFromProgress(), 1UL);
            }
            var seed = reload?.Seed ?? TrainingSeed.Selected ?? SeedHelper.GetRandomSeed();
            var run = await game.StartNewSingleplayerRun(_owner, shouldSave: false, ActModel.GetDefaultList(),
                Array.Empty<ModifierModel>(), seed, Difficulty.Mode,
                isCustomGame: true, ascensionLevel: Difficulty.Level);
            TrainingRuns.GetOrCreateValue(run);
            manager.CombatReplayWriter.IsEnabled = false;
            reload?.RestoreRandomness(_owner);
        }
        finally
        {
            Restoring = false;
            _replacing = false;
        }
    }

    // Player determines whether its relic hooks are active in its constructor.
    // Restore HP before construction, especially when restarting after a loss.
    internal static Player RestoreInventory(SerializablePlayer snapshot)
    {
        snapshot.MaxHp = Math.Max(1, snapshot.MaxHp);
        snapshot.CurrentHp = snapshot.MaxHp;
        return MegaCrit.Sts2.Core.Entities.Players.Player.FromSerializable(snapshot);
    }

    private static async Task Fight(MonsterModel enemy, EncounterModel? encounter = null,
        OpeningSnapshot? reload = null, Presets.Data? field = null)
    {
        ResourceRules.Reset();
        MonsterAppearance.Clear();
        _ended = false;
        Opponent = enemy;
        Difficulty.Prepare();
        if (reload == null) TrainingSeed.RestoreIfMatching(_owner!, _opening);
        var opening = reload ?? OpeningSnapshot.Capture(_owner!);
        OpeningOrder.Begin(_owner!, opening?.Deal ?? new OpeningOrder.Deal());
        await BattleRules.Enter(enemy, encounter);
        if (!Active) return;
        MonsterAppearance.BeginFight();
        _opening = opening;
        _appliedLevel = Difficulty.Ascension;
        _appliedDominions = Difficulty.Dominions;
        if (NRun.Instance?.GlobalUi?.TopBar?.Map is { } map)
        {
            map.Visible = false;
            map.Disable();
        }
        _fieldPreset = field?.Field is { Length: > 0 } ? field : null;
        Presets.QueueField(_fieldPreset);
        TrainingPreferences.BeginFight();
    }

    public static void FinishFight(bool won)
    {
        if (!Active || _ended) return;
        _ended = true;
        _won = won;
        if (!_transition) ArenaUi.ShowResult(won);
    }

    private static void FinishTransition()
    {
        _transition = false;
        if (!Active) return;
        ArenaUi.FinishLoading();
        // A victory can arrive while the loading curtain is still present.
        // Create the controls only once the next room or rollback is settled.
        if (_ended) ArenaUi.ShowResult(_won);
    }

    public static async Task Exit(bool fromPauseMenu = false)
    {
        if (!Active || _transition) return;
        _transition = true;
        try
        {
            ArenaUi.Loading(Settling ? Lang.Text("等待战斗结算") : Lang.Text("离开训练场"));
            await NextFrame();
            // The pause screen itself suspends combat. Close only that screen,
            // with our input curtain already in place, so hooks can finish.
            if (Active && Settling)
            {
                if (fromPauseMenu && NCapstoneContainer.Instance is
                    { CurrentCapstoneScreen: NCapstoneSubmenuStack menus } container &&
                    menus.Stack.Peek() is NPauseMenu) container.Close();
                // A third-party listener can wait indefinitely. Bound this wait
                // in real time even if combat playback was paused or slowed.
                long started = System.Environment.TickCount64;
                while (Active && Settling && System.Environment.TickCount64 - started < 2000)
                    await NextFrame();
                if (Active && Settling) Plugin.Log.Warn("等待战斗结算超时，退出训练场");
            }
            if (Active) await NGame.Instance!.ReturnToMainMenu();
        }
        catch (Exception e)
        {
            Plugin.Log.Error("离开训练场失败 " + e);
            await LeaveAfterError();
        }
        finally
        {
            try { if (Active && !RunManager.Instance.IsInProgress) Release(); }
            finally { FinishTransition(); }
        }
    }

    private static async Task LeaveAfterError(bool stoppedMenuMusic = false)
    {
        try
        {
            // If startup failed before the scene swap, the original menu is
            // still visible but silent. Let NMainMenu._Ready restore its track.
            if (NGame.Instance is { } game &&
                (stoppedMenuMusic || game.MainMenu == null || RunManager.Instance.IsInProgress))
                await game.ReturnToMainMenu();
        }
        catch (Exception e) { Plugin.Log.Error("无法返回菜单 " + e); }
        finally
        {
            if (!RunManager.Instance.IsInProgress) Release();
            else if (Active)
            {
                // ReturnToMainMenu fades to black before loading menu assets.
                // A failed preload leaves both our curtain and the native input
                // blocker up. Restore the latter before our caller removes ours.
                if (NGame.Instance?.Transition is { InTransition: true } transition)
                {
                    try { await transition.FadeIn(0f); }
                    catch (Exception e) { Plugin.Log.Warn("无法恢复训练场过渡画面 " + e.Message); }
                    if (Active && GodotObject.IsInstanceValid(transition))
                        transition.MouseFilter = Control.MouseFilterEnum.Ignore;
                }
                if (Active) ArenaUi.Toast(Lang.Text("加载失败，请从暂停菜单退出训练场"));
            }
        }
    }

    internal static void OnCleanUp()
    {
        if (Active && !_replacing) Release();
    }

    internal static void Release()
    {
        if (_originalProgress == null) return;
        ResourceRules.Reset();
        Difficulty.Reset();
        _appliedLevel = 0;
        _appliedDominions = [];
        SaveManager.Instance.Progress = _originalProgress;
        _originalProgress = null;
        _owner = null;
        _opening = null;
        _fieldPreset = null;
        SkinBridge.ResetBackgrounds();
        BattleRules.ResetTrainingBackground();
        MonsterAppearance.Clear();
        Presets.QueueField(null);
        Opponent = null;
        Lineup = [];
        LineupMap = null;
        MonsterShelf.ClearDraft();
        _ended = false;
        Restoring = false;
        ArenaUi.Detach();
    }

    internal static async Task NextFrame()
    {
        var tree = (SceneTree)Engine.GetMainLoop();
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
    }
}
