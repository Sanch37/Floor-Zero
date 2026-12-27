using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static partial class Behaviors
{
    private static readonly Dictionary<NIntent, IntentBinding> Bindings = new(ReferenceEqualityComparer.Instance);
    private static NCombatRoom? _intentRoom;
    private static SceneTree? _intentTree;
    private static bool _intentsDirty, _intentsEnabled;
    private static ulong _intentCheckAt;
    private static bool _warned;

    private static bool Ready() => Arena.Ready && !Arena.Editing && !Presentation.Capturing && Arena.Player is { } player &&
        player.PlayerCombatState?.Phase == PlayerTurnPhase.Play && player.Creature.CombatState is { } battle &&
        !player.Creature.IsDead && !CombatManager.Instance.PlayerActionsDisabled &&
        !CombatManager.Instance.IsPlayerReadyToEndTurn(player) && !CombatManager.Instance.IsPaused &&
        RunManager.Instance.ActionExecutor is { IsRunning: false, IsPaused: false } &&
        RunManager.Instance.ActionQueueSet is { IsEmpty: true } &&
        NCombatRoom.Instance?.Ui?.Hand is { InCardPlay: false, IsInCardSelection: false } &&
        NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection != true && new TrainingItems(player, battle).CanEdit;

    private static bool VisibleAndAlive(NCreature creature) =>
        GodotObject.IsInstanceValid(creature) && creature.IsInsideTree() && creature.IsVisibleInTree() &&
        !creature.IsPlayingDeathAnimation && creature.Entity.IsAlive;

    private static bool Live(NCreature creature) => VisibleAndAlive(creature) &&
        NCombatRoom.Instance?.GetCreatureNode(creature.Entity) == creature;

    // Use the native 64 x 64 intent controls. Their hover callbacks keep working,
    // and no training node is inserted into the game's indexed list of intents.
    private sealed class IntentBinding
    {
        internal readonly NIntent Icon;
        internal NCreature Body => _body;
        internal bool Seen;
        private readonly NCreature _body;
        private readonly Control.CursorShape _cursor;
        private Label? _badge;
        private Mode _mode;
        private bool _enabled, _pressed;

        internal IntentBinding(NIntent icon, NCreature body)
        {
            Icon = icon;
            _body = body;
            _cursor = icon.MouseDefaultCursorShape;
            icon.GuiInput += Input;
        }

        internal bool Attached => GodotObject.IsInstanceValid(Icon) && !Icon.IsQueuedForDeletion() &&
            Icon.IsInsideTree() && GodotObject.IsInstanceValid(_body) && !_body.IsQueuedForDeletion() &&
            _body.IsInsideTree() && Icon.GetParent() == _body.IntentContainer;

        internal void Suspend()
        {
            _pressed = _enabled = false;
            if (GodotObject.IsInstanceValid(Icon)) Icon.MouseDefaultCursorShape = _cursor;
            if (GodotObject.IsInstanceValid(_badge)) _badge!.Hide();
        }

        internal void Sync(Mode mode)
        {
            Seen = true;
            bool badgeLive = GodotObject.IsInstanceValid(_badge) && !_badge!.IsQueuedForDeletion();
            if (_enabled && mode == _mode && (mode == Mode.Automatic || badgeLive)) return;
            if (!_enabled) Icon.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            _enabled = true;
            if (!badgeLive) _badge = null;
            if (_mode == mode && _badge != null && mode != Mode.Automatic)
            {
                _badge.Show();
                return;
            }
            _mode = mode;
            if (mode == Mode.Automatic)
            {
                if (_badge != null) _badge.Visible = false;
                return;
            }
            if (_badge == null)
            {
                _badge = Text(Icon, "", -22, -48, 108, 27, 17, Gold);
                _badge.HorizontalAlignment = HorizontalAlignment.Center;
                _badge.AddThemeStyleboxOverride("normal", Box("112029ee", "896e45", 9));
            }
            _badge.Text = mode switch
            {
                Mode.Once => Lang.Text("指定一次"), Mode.Repeat => Lang.Text("已锁定"), Mode.Cycle => Lang.Text("循环中"), _ => Lang.Text("已暂停")
            };
            _badge.Visible = true;
        }

        private void Input(InputEvent e)
        {
            if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left } click) return;
            bool pressed = _pressed;
            _pressed = false;
            try
            {
                if (!_enabled || !_intentsEnabled || !StageView.IntentsVisible || !Ready() || Blocked ||
                    !Attached || !Live(_body) || !_body.Entity.IsEnemy || _body.Entity.Monster == null ||
                    !Icon.IsVisibleInTree() || _body.IntentContainer.Modulate.A < .1f || PointerOverTip() ||
                    !new Rect2(Vector2.Zero, Icon.Size).HasPoint(Icon.GetLocalMousePosition())) return;
                Icon.AcceptEvent();
                if (click.Pressed) _pressed = true;
                else if (pressed)
                {
                    _body.HideHoverTips();
                    OpenMoves(_body);
                }
            }
            catch (Exception error)
            {
                Plugin.Log.Warn("怪物意图暂不可编辑 " + error);
                Arena.Notify(Lang.Text("当前怪物暂不支持调整行动"));
            }
        }

        internal void Detach()
        {
            Suspend();
            if (GodotObject.IsInstanceValid(Icon)) Icon.GuiInput -= Input;
            if (GodotObject.IsInstanceValid(_badge) && !_badge!.IsQueuedForDeletion()) _badge.QueueFree();
        }
    }

    private static void UnbindIntents()
    {
        if (GodotObject.IsInstanceValid(_intentTree))
        {
            _intentTree!.NodeAdded -= IntentNodesChanged;
            _intentTree.NodeRemoved -= IntentNodesChanged;
        }
        _intentTree = null;
        _intentRoom = null;
        _intentsDirty = _intentsEnabled = false;
        _intentCheckAt = 0;
        foreach (var binding in Bindings.Values) binding.Detach();
        Bindings.Clear();
    }

    private static void IntentNodesChanged(Node node)
    {
        // Scene callbacks may run while Godot is modifying the child list.
        // Coalesce the whole batch and reconcile on the next process frame.
        if (node is NIntent or NCreature) _intentsDirty = true;
    }

    internal static void Tick(bool visible)
    {
        try
        {
            FormationEditor.Tick();
            var room = NCombatRoom.Instance;
            if (!ReferenceEquals(room, _intentRoom) && _intentRoom != null) UnbindIntents();
            if (!Arena.Ready || !GodotObject.IsInstanceValid(room) || room!.IsQueuedForDeletion() || !room.IsInsideTree())
            {
                if (_intentRoom != null) UnbindIntents();
                return;
            }
            if (!visible || Blocked ||
                Arena.Player?.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
            {
                // Dragging a card, aiming and opening dialogs are temporary.
                // Keep the original subscription and label, but cancel any press.
                if (_intentsEnabled)
                {
                    _intentsEnabled = false;
                    foreach (var binding in Bindings.Values) binding.Suspend();
                }
                if (_intentsDirty)
                {
                    _intentsDirty = false;
                    foreach (var binding in Bindings.Values)
                    {
                        if (binding.Attached) continue;
                        Bindings.Remove(binding.Icon);
                        binding.Detach();
                    }
                }
                return;
            }
            if (_intentRoom == null)
            {
                _intentRoom = room;
                _intentTree = room.GetTree();
                _intentTree.NodeAdded += IntentNodesChanged;
                _intentTree.NodeRemoved += IntentNodesChanged;
            }
            // Fades, reused icons and scripted changes to NextMove do not
            // necessarily enter or leave the tree. Check them at most 5 Hz.
            var now = Time.GetTicksMsec();
            if (_intentsEnabled && !_intentsDirty && now < _intentCheckAt) return;
            _intentsEnabled = true;
            _intentsDirty = false;
            _intentCheckAt = now + 200;
            foreach (var binding in Bindings.Values) binding.Seen = false;
            // The room already enumerates its live nodes. Only callbacks holding
            // a node across frames need the additional lookup in Live().
            if (room.CreatureNodes is List<NCreature> nodes)
            {
                foreach (var body in nodes) SyncIntents(body);
            }
            else foreach (var body in room.CreatureNodes) SyncIntents(body);
            foreach (var binding in Bindings.Values)
            {
                if (binding.Seen) continue;
                Bindings.Remove(binding.Icon);
                binding.Detach();
            }
        }
        catch (Exception error)
        {
            if (!_warned) Plugin.Log.Warn("怪物意图交互暂不可用 " + error);
            _warned = true;
        }
    }

    private static void SyncIntents(NCreature body)
    {
        if (!VisibleAndAlive(body) || body.IsQueuedForDeletion() || !body.Entity.IsEnemy || body.Entity.Monster is not { } monster ||
            body.IntentContainer is not { } intents || !GodotObject.IsInstanceValid(intents) || intents.IsQueuedForDeletion() ||
            !intents.IsVisibleInTree() || intents.Modulate.A < .1f)
            return;
        for (int i = 0, n = intents.GetChildCount(); i < n; i++)
        {
            if (intents.GetChild(i) is not NIntent icon || icon.IsQueuedForDeletion() || !icon.IsVisibleInTree()) continue;
            if (!Bindings.TryGetValue(icon, out var binding) || !ReferenceEquals(binding.Body, body))
            {
                binding?.Detach();
                Bindings[icon] = binding = new IntentBinding(icon, body);
            }
            binding.Sync(i == 0 ? Current(monster)?.Mode ?? Mode.Automatic : Mode.Automatic);
        }
    }

    private static Panel Window(string title, int width, int height, string hint)
    {
        var shade = new ColorRect
        {
            Name = "TrainingActions", Color = new Color("03091199"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        };
        var panel = Place(shade, new Panel
        {
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        }, 0, 0, width, height);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(panel, title, 32, 17, width - 244, 58, 32, Gold);
        Text(panel, hint, 32, 76, width - 64, 39, 19, Muted);
        ActionButton(panel, Lang.Text("返回战斗"), width - 185, 23, 153, 48, ClosePanel);
        shade.GuiInput += e =>
        {
            if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right })
            {
                shade.AcceptEvent();
                ClosePanel();
            }
        };
        shade.Resized += () => Center(panel, shade.Size);
        OpenPanel(shade);
        Center(panel, shade.Size);
        return panel;
    }

    private static VBoxContainer Rows(Control panel, int x, int y, int w, int h)
    {
        var scroll = Place(panel, new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            MouseForcePassScrollEvents = false
        }, x, y, w, h);
        var rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(rows);
        return rows;
    }

    private static string TitleOf(MonsterModel monster, MoveState move)
    {
        var id = move.Id.EndsWith("_MOVE", StringComparison.Ordinal) ? move.Id[..^5] : move.Id;
        try
        {
            var key = MonsterModel.L10NMonsterLookup(monster.Id.Entry + ".moves." + id + ".title");
            if (key.Exists()) return key.GetFormattedText();
        }
        catch (Exception) { }
        return id.Replace('_', ' ');
    }

    private static string Description(MonsterModel monster, AbstractIntent intent)
    {
        if (intent is AttackIntent attack)
        {
            try
            {
                return Lang.Text("攻击 ") + attack.GetIntentLabel(monster.CombatState.PlayerCreatures, monster.Creature)
                    .GetFormattedText();
            }
            catch (Exception) { return Lang.Text("攻击"); }
        }
        return intent.IntentType switch
        {
            IntentType.Buff => Lang.Text("增益"), IntentType.Defend => Lang.Text("防御"), IntentType.Debuff => Lang.Text("减益"),
            IntentType.DebuffStrong => Lang.Text("强力减益"), IntentType.Heal => Lang.Text("治疗"),
            IntentType.StatusCard => Lang.Text("状态牌"), IntentType.CardDebuff => Lang.Text("削弱卡牌"), _ => Lang.Text("特殊")
        };
    }

    private static NCreature[] Targets() => NCombatRoom.Instance?.CreatureNodes
        .Where(body => Live(body) && body.Entity.IsEnemy && body.Entity.Monster != null)
        .OrderBy(body => body.GlobalPosition.X).ThenBy(body => body.GlobalPosition.Y).ToArray() ?? [];

    internal static void OpenTraining()
    {
        if (!Ready() || Targets().FirstOrDefault() is not { } body)
        {
            Arena.Notify(Lang.Text("请在出牌阶段选择存活的怪物"));
            return;
        }
        OpenMoves(body);
    }

    private static void OpenMoves(NCreature body)
    {
        if (!Live(body) || body.Entity.Monster is not { } monster) return;
        var current = monster.NextMove;
        var order = Current(monster);
        var choices = Choices(monster, order?.Original ?? current);
        var targets = Targets();
        int index = Array.IndexOf(targets, body);
        string name = SelectionUi.NameOf(monster);
        string count = targets.Length > 1 ? $"　{index + 1} / {targets.Length}" : "";
        int height = 397 + Math.Clamp(choices.Count, 1, 5) * 78;
        var panel = Window(Lang.Text("怪物行动  ·  ") + name + count, 948, height,
            Lang.Text("当前意图　") + (current.Intents.Count == 0 ? Lang.Text("暂无") : TitleOf(monster, current)) + (order?.Mode switch
            {
                Mode.Once => Lang.Text("（指定一次）"), Mode.Repeat => Lang.Text("（重复）"), Mode.Pause => Lang.Text("（暂停）"),
                Mode.Cycle => Lang.Fmt($"（循环第 {order.Index + 1} / {order.Sequence!.Length} 步）"), _ => ""
            }));
        if (targets.Length > 1)
            ActionButton(panel, Lang.Text("下一只"), 762, 78, 154, 42, () =>
            {
                var live = Targets();
                if (!Ready() || live.Length == 0) { ClosePanel(); return; }
                OpenMoves(live[(Array.IndexOf(live, body) + 1) % live.Length]);
            });

        var steps = order?.Sequence?.ToList() ?? new List<MoveState>();
        var addButtons = new List<Button>();
        var progress = Text(panel, "", 32, height - 192, 233, 40, 21, Gold);
        var hint = Text(panel, "", 268, height - 192, 648, 40, 18, Muted);
        var scroll = Place(panel, new ScrollContainer
        {
            VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto, MouseForcePassScrollEvents = false
        }, 32, height - 148, 884, 64);
        var sequence = new HBoxContainer();
        scroll.AddChild(sequence);
        sequence.Resized += () => scroll.SetDeferred(ScrollContainer.PropertyName.ScrollHorizontal, (int)sequence.Size.X);
        var start = ActionButton(panel, Lang.Text("开始循环"), 196, height - 77, 152, 51, () => Apply(Mode.Cycle), true);
        Button clear = null!;
        clear = ActionButton(panel, Lang.Text("清空草稿"), 32, height - 77, 152, 51, () => { steps.Clear(); Redraw(); });

        var creature = monster.Creature;
        var phase = PhaseAction(monster);
        bool infinite = creature.HpDisplay == HpDisplay.InfiniteWithoutNumbers;
        Text(panel, Lang.Text("当前生命"), 32, 132, 99, 48, 21, Cream);
        var hp = Field(132, creature.CurrentHp);
        Text(panel, Lang.Text("生命上限"), 295, 132, 99, 48, 21, Cream);
        var maximum = Field(395, creature.MaxHp);
        var save = ActionButton(panel, Lang.Text("应用生命"), 557, 131, 144, 50, SaveHp);
        save.Disabled = infinite;
        hp.TextSubmitted += _ => SaveHp();
        maximum.TextSubmitted += _ => SaveHp();
        save.TooltipText = infinite ? Lang.Text("当前为无限生命阶段") : Lang.Text("生命和上限至少为 1。超过上限的生命将调整至满血。");
        var change = ActionButton(panel, phase ?? Lang.Text("无可切换阶段"), 714, 131, 202, 50, AdvancePhase, phase != null);
        change.Visible = phase != null;
        change.TooltipText = (phase == null ? null : Lang.Source(phase)) switch
        {
            "进入双头阶段" or "进入三头阶段" => Lang.Text("播放复生并按新形态恢复生命，重置本体状态和指定行动"),
            "半血开眼" => Lang.Text("将当前生命降至不超过一半，触发甲壳睁眼动画"),
            null => Lang.Text("当前没有可手动进入的下一阶段"),
            _ => Lang.Text("立刻进入下个阶段，清除已指定的行动")
        };

        var rows = Rows(panel, 32, 195, 884, height - 390);
        foreach (var move in choices)
        {
            var row = new Control { CustomMinimumSize = new Vector2(0, 72) };
            rows.AddChild(row);
            Text(row, TitleOf(monster, move), 4, 1, 375, 38, 24, move == current ? Gold : Cream);
            Text(row, string.Join("  ·  ", move.Intents.Select(i => Description(monster, i))), 4, 39, 375, 31, 18, Muted);
            ActionButton(row, Lang.Text("指定一次"), 393, 10, 145, 52, () => Apply(Mode.Once, move));
            ActionButton(row, Lang.Text("锁定重复"), 550, 10, 145, 52, () => Apply(Mode.Repeat, move),
                order?.Mode == Mode.Repeat && order.Selected == move);
            addButtons.Add(ActionButton(row, Lang.Text("加入循环"), 707, 10, 145, 52, () =>
            {
                if (steps.Count >= CycleLimit) return;
                steps.Add(move);
                Redraw();
            }));
        }
        if (choices.Count == 0)
            Text(panel, current.CanTransitionAway ? Lang.Text("当前阶段没有可安全切换的招式") : Lang.Text("当前招式必须先执行一次"),
                36, 203, 845, 49, 22, Cream);

        ActionButton(panel, Lang.Text("编队站位"), 360, height - 77, 228, 51, () =>
        {
            if (Ready() && Live(body)) FormationEditor.Open(body);
        }).TooltipText = Lang.Text("在战场上拖动怪物，右键切换外观。重新挑战会保留站位。");
        ActionButton(panel, Lang.Text("暂停行动"), 600, height - 77, 152, 51,
            () => Apply(Mode.Pause)).Disabled = !current.CanTransitionAway || order?.Mode == Mode.Pause;
        ActionButton(panel, Lang.Text("恢复自主"), 764, height - 77, 152, 51,
            () => Apply(Mode.Automatic)).Disabled = order == null;
        Redraw();

        void Redraw()
        {
            progress.Text = Lang.Fmt($"循环草稿　{steps.Count} / {CycleLimit}");
            hint.Text = steps.Count == 0 ? Lang.Text("依次加入两步或更多招式，可以重复选择。") : Lang.Text("点击步骤移除。开始循环后按顺序出招，强制转场时解除。");
            clear.Disabled = steps.Count == 0;
            start.Disabled = steps.Count < 2;
            foreach (var add in addButtons) add.Disabled = steps.Count == CycleLimit;
            foreach (var child in sequence.GetChildren())
            {
                sequence.RemoveChild(child);
                child.QueueFree();
            }
            for (int i = 0; i < steps.Count; i++)
            {
                int at = i;
                string label = $"{i + 1}  {TitleOf(monster, steps[i])}";
                var item = ActionButton(sequence, label, 0, 0, 174, 42, () => { steps.RemoveAt(at); Redraw(); });
                item.CustomMinimumSize = new Vector2(174, 42);
                item.TooltipText = label + Lang.Text("　点击移除此步");
            }
            if (steps.Count == 0)
            {
                var empty = Text(sequence, Lang.Text("尚未加入招式"), 0, 0, 275, 41, 19, Muted);
                empty.CustomMinimumSize = new Vector2(275, 41);
            }
        }

        bool Valid() => Ready() && Live(body) && monster.NextMove == current;

        LineEdit Field(int x, int value)
        {
            var field = Place(panel, new LineEdit
            {
                Text = infinite ? "∞" : value.ToString(CultureInfo.InvariantCulture), Editable = !infinite,
                Alignment = HorizontalAlignment.Center, SelectAllOnFocus = true
            }, x, 132, 149, 48);
            field.AddThemeFontSizeOverride("font_size", 21);
            field.AddThemeColorOverride("font_color", Aqua);
            field.AddThemeStyleboxOverride("normal", Box("081420", "365365"));
            field.AddThemeStyleboxOverride("focus", Box("081420", "d3b574", 10, 2));
            return field;
        }

        void SaveHp()
        {
            if (!int.TryParse(hp.Text, out int value) || value is < 1 or > HpLimit ||
                !int.TryParse(maximum.Text, out int max) || max is < 1 or > HpLimit)
            {
                hint.Text = Lang.Text("生命和上限均需填写 1 至 999999999 之间的整数");
                return;
            }
            if (!Valid() || !SetHealth(monster, value, max))
            {
                ClosePanel();
                Arena.Notify(Lang.Text("目标状态已变化，请重新选择"));
                return;
            }
            hp.Text = creature.CurrentHp.ToString(CultureInfo.InvariantCulture);
            maximum.Text = creature.MaxHp.ToString(CultureInfo.InvariantCulture);
            hint.Text = Lang.Fmt($"已应用生命　{hp.Text} / {maximum.Text}");
            if (phase != PhaseAction(monster)) OpenMoves(body);
        }

        async void AdvancePhase()
        {
            Control? shield = null;
            try
            {
                ClosePanel();
                if (!Valid() || phase == null || phase != PhaseAction(monster)) return;
                // Block clicks and hotkeys during the boss's own asynchronous animation.
                shield = new Control { MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false };
                OpenPanel(shield);
                bool success = await NextPhase(monster);
                if (IsPanel(shield)) Arena.Notify(success ? name + "　" + phase : Lang.Text("阶段已变化，请重新选择"));
            }
            catch (Exception error)
            {
                Plugin.Log.Error("怪物转阶段中断 " + error);
                if (IsPanel(shield)) Arena.Notify(Lang.Text("转阶段中断，请重开本场战斗"));
            }
            finally
            {
                if (IsPanel(shield)) ClosePanel();
            }
        }

        void Apply(Mode mode, MoveState? move = null)
        {
            ClosePanel();
            if (!Valid() || !(mode == Mode.Cycle ? SetCycle(monster, steps.ToArray()) : SetOrder(monster, mode, move)))
            {
                Arena.Notify(Lang.Text("意图已变化，请重新选择"));
                return;
            }
            _intentsDirty = true;
            Arena.Notify(name + (mode switch
            {
                Mode.Pause => Lang.Text("已暂停行动"), Mode.Automatic => Lang.Text("已恢复自主行动"),
                Mode.Cycle => Lang.Fmt($"已开始 {steps.Count} 步循环"), Mode.Once => Lang.Text("下一招　") + TitleOf(monster, move!),
                _ => Lang.Text("重复使用　") + TitleOf(monster, move!)
            }));
        }
    }
}
