using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace TrainingGround;

internal static class SkinBridge
{
    private static Session? _session;
    private static Assembly? _provider;
    private static readonly Dictionary<string, string> TrainingBackgrounds = new(StringComparer.OrdinalIgnoreCase);
    private static Action<string>? _refreshBackground;
    private static bool _renderReady;
    private const string SelectionId = "local.TrainingGround.BackgroundSelection";
    private const string RenderingId = "local.TrainingGround.SkinBackground";

    internal static void ResetBackgrounds() => TrainingBackgrounds.Clear();

    internal static string? BackgroundWarning => _provider == null ? null :
        _refreshBackground == null ? Lang.Text("临时换景不可用，请勿在训练中更改背景") :
        !_renderReady ? Lang.Text("事件背景适配不可用，部分场景可能沿用原背景") : null;

    // Before the first training visit the diagnostics screen can only inspect
    // signatures. Afterwards also report failures to install the actual hooks.
    internal static bool BackgroundReady(Assembly mod, bool render) =>
        mod != _provider || (render ? _renderReady : _refreshBackground != null);

    private static void EnsurePrefix(string id, MethodInfo method, string name)
    {
        // A previous visit may already have installed just the writer guard.
        if (Harmony.GetPatchInfo(method)?.Prefixes.Any(p => p.owner == id && p.PatchMethod.Name == name) == true)
            return;
        new Harmony(id).Patch(method, prefix: new HarmonyMethod(typeof(SkinBridge), name));
    }

    // Skin Changer can load after us. It applies the run's act preference twice,
    // once to the generated background and once to the assembled combat room.
    // Keep background edits in memory. The provider saves the entire shared
    // configuration on each change, even if the combat run is unsaved.
    internal static void EnableCompatibility()
    {
        var mod = _provider ?? AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "Gurio.SkinChanger");
        if (mod == null) return;
        _provider = mod;
        MonsterAppearance.Prepare(mod);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const string serviceName = "STS2SkinChanger.Core.BackgroundSkinService";
        // Protect the persistent writer first. If reading or refreshing breaks,
        // the writer still returns false in training and passes through elsewhere.
        try
        {
            var service = mod.GetType(serviceName, throwOnError: true)!;
            var write = service.GetMethod("SetSelection", flags, null, [typeof(string), typeof(string)], null);
            if (write?.ReturnType != typeof(bool)) throw new MissingMethodException(serviceName, "SetSelection");
            EnsurePrefix(SelectionId, write, nameof(SetTrainingBackground));
            var read = service.GetMethod("GetSelection", flags, null, [typeof(string)], null);
            var refresh = service.GetMethod("RefreshCurrentActIfNeeded", flags, null, [typeof(string)], null);
            if (read?.ReturnType != typeof(string) || refresh?.ReturnType != typeof(void))
                throw new MissingMethodException(serviceName, "GetSelection / RefreshCurrentActIfNeeded");
            EnsurePrefix(SelectionId, read, nameof(ReadTrainingBackground));
            _refreshBackground = refresh.CreateDelegate<Action<string>>();
        }
        catch (Exception e)
        {
            _refreshBackground = null;
            Plugin.Log.Warn("无法隔离训练场背景选择 " + e.GetBaseException().Message);
            // If even the writer changed, also block the provider's known
            // background editor entry. The character editor stays available.
            try
            {
                var open = mod.GetType("STS2SkinChanger.Ui.BackgroundAppearancePauseMenu", true)!
                    .GetMethod("Open", flags, null, [typeof(NPauseMenu)], null);
                if (open?.ReturnType != typeof(void)) throw new MissingMethodException("BackgroundAppearancePauseMenu.Open");
                EnsurePrefix(SelectionId, open, nameof(AllowBackgroundEditor));
            }
            catch (Exception unavailable)
            {
                Plugin.Log.Warn("无法停用训练场换景入口 " + unavailable.GetBaseException().Message);
            }
        }

        // Rendering may fail independently. A partial installation stays inert
        // and can be completed on a later visit without touching the writer.
        _renderReady = false;
        try
        {
            var service = mod.GetType(serviceName, throwOnError: true)!;
            var create = service.GetMethod("ApplyToResult", flags, null,
                [typeof(EncounterModel), typeof(ActModel), typeof(Rng), typeof(NCombatBackground).MakeByRefType()], null);
            var room = service.GetMethod("ApplyToRoom", flags, null, [typeof(NCombatRoom), typeof(IRunState)], null);
            if (create?.ReturnType != typeof(void) || room?.ReturnType != typeof(void))
                throw new MissingMethodException(serviceName, "ApplyToResult / ApplyToRoom");
            EnsurePrefix(RenderingId, create, nameof(AllowEncounterSkin));
            EnsurePrefix(RenderingId, room, nameof(AllowRoomSkin));
            _renderReady = true;
        }
        catch (Exception e)
        {
            Plugin.Log.Warn("无法适配皮肤切换器的事件背景 " + e.GetBaseException().Message);
        }
    }

    private static bool AllowBackgroundEditor()
    {
        if (!Arena.Active || _refreshBackground != null) return true;
        Arena.Notify(Lang.Text("临时换景不可用，请勿在训练中更改背景"));
        return false;
    }

    // Inherit the normal preference until the player makes a temporary
    // selection. An explicit reset to follow is also a session-only choice.
    private static bool ReadTrainingBackground(string __0, ref string __result)
    {
        if (!Arena.Active || string.IsNullOrWhiteSpace(__0) ||
            !TrainingBackgrounds.TryGetValue(__0.Trim(), out var selection)) return true;
        __result = selection;
        return false;
    }

    private static bool SetTrainingBackground(string __0, string? __1, ref bool __result)
    {
        if (!Arena.Active) return true;
        __result = false;
        if (string.IsNullOrWhiteSpace(__0) || _refreshBackground == null) return false;
        string key = __0.Trim().ToLowerInvariant();
        var previous = TrainingBackgrounds.GetValueOrDefault(key);
        TrainingBackgrounds[key] = string.IsNullOrWhiteSpace(__1) ? "__follow__" : __1.Trim();
        try
        {
            _refreshBackground(key);
            BattleRules.ManualBackground(key);
            __result = true;
        }
        catch (Exception error)
        {
            if (previous == null) TrainingBackgrounds.Remove(key);
            else TrainingBackgrounds[key] = previous;
            Plugin.Log.Warn("临时换景失败 " + error.GetBaseException().Message);
            Arena.Notify(Lang.Text("换景失败，原有背景设置已保留"));
        }
        return false;
    }

    // A manual switch after room entry still uses the regular skin controls.
    private static bool AllowEncounterSkin(EncounterModel __0) =>
        !_renderReady || !Arena.Busy || !BattleRules.UsesTrainingBackground(__0);

    private static bool AllowRoomSkin(IRunState __1) =>
        !_renderReady || !Arena.Busy || !Arena.Active || !ReferenceEquals(__1, Arena.Player?.RunState) ||
        __1.CurrentRoom is not CombatRoom room || !BattleRules.UsesTrainingBackground(room.Encounter);

    internal static void Open(NCreature creature)
    {
        if (!Arena.Ready || Arena.Editing || ArenaUi.Modal || Arena.Player is not { } player ||
            !GodotObject.IsInstanceValid(creature) || !creature.IsVisibleInTree() ||
            NCombatRoom.Instance?.GetCreatureNode(creature.Entity) != creature ||
            NRun.Instance?.GlobalUi?.SubmenuStack is not { } menus ||
            NCapstoneContainer.Instance is not { InUse: false } container) return;

        try
        {
            // Check the actual signatures before entering the pause stack.
            var mod = _provider;
            if (mod == null)
            {
                Arena.Notify(Lang.Text("请先启用「皮肤切换器」再右键调整外观"));
                return;
            }
            const BindingFlags access = BindingFlags.NonPublic | BindingFlags.Public;
            var open = mod.GetType("STS2SkinChanger.Ui.CharacterAppearancePauseMenu")?.GetMethod(
                "Open", access | BindingFlags.Static, null, [typeof(NPauseMenu)], null);
            var editor = mod.GetType("STS2SkinChanger.Ui.CharacterAppearanceScreen");
            var select = editor?.GetMethod("SelectCreatureTarget", access | BindingFlags.Instance,
                null, [typeof(NCreature), typeof(Vector2)], null);
            if (open == null || editor == null || select == null || select.ReturnType != typeof(bool))
            {
                Arena.Notify(Lang.Text("当前皮肤切换器不支持快捷打开，请从暂停菜单进入外观"));
                return;
            }

            if (creature.Entity.IsEnemy && !MonsterAppearance.Available)
            {
                Arena.Notify(Lang.Text("皮肤切换器的目标或调整接口已变化"));
                return;
            }
            Detach();
            var center = creature.Hitbox.GetGlobalRect().GetCenter();
            var pause = (NPauseMenu)menus.ShowScreen(CapstoneSubmenuType.PauseMenu);
            pause.Initialize(player.RunState);
            open.Invoke(null, [pause]);
            // SkinChanger catches its own Open errors. Confirm the screen was pushed.
            if (menus.Stack.Peek() is not { } screen || !editor.IsInstanceOfType(screen))
                throw new InvalidOperationException(Lang.Text("皮肤切换器未打开外观页"));

            // OnSubmenuOpened clears the selection, so select only after Push.
            if (select.Invoke(screen, [creature, center]) is not true && !creature.Entity.IsEnemy)
            {
                CloseToBattle(container, menus);
                Arena.Notify(Lang.Text("这个目标暂无可调整的外观"));
                return;
            }

            _session = new Session(container, menus, pause, screen);
            _session.Attach();
        }
        catch (Exception e)
        {
            Detach();
            Plugin.Log.Error("打开训练场外观失败 " + e.GetBaseException());
            CloseToBattle(container, menus);
            Arena.Notify(Lang.Text("无法直接打开外观，请从暂停菜单进入"));
        }
    }

    // CloseInternal starts a fade, clears CurrentCapstoneScreen and then pops
    // the menus. Skin Changer cancels that fade in OnSubmenuClosed and restores
    // the opaque pause backdrop. Clear it after the pop, before the next frame.
    private static void CloseToBattle(NCapstoneContainer container, NCapstoneSubmenuStack menus)
    {
        if (!GodotObject.IsInstanceValid(container) || container.CurrentCapstoneScreen != menus) return;
        try { container.Close(); }
        finally { ClearBackdropIfIdle(container); }
    }

    private static void ClearBackdropIfIdle(NCapstoneContainer container)
    {
        if (Arena.Active && GodotObject.IsInstanceValid(container) && !container.InUse)
            container.DisableBackstopInstantly();
    }

    internal static void Detach()
    {
        _session?.Disconnect();
        _session = null;
    }

    // The game caches both menus. Subscribe only for this visit, leaving the
    // ordinary pause menu and SkinChanger's own navigation untouched.
    private sealed class Session(NCapstoneContainer container, NCapstoneSubmenuStack menus,
        NPauseMenu pause, NSubmenu screen)
    {
        private readonly NClickableControl? _back =
            screen.FindChild("BackButton", recursive: true, owned: false) as NClickableControl;
        private bool _pending;

        internal void Attach()
        {
            if (_back != null) _back.Released += Back;
            screen.SubmenuClosed += EditorClosed;
            pause.SubmenuClosed += Detach;
        }

        internal void Disconnect()
        {
            if (_back != null && GodotObject.IsInstanceValid(_back)) _back.Released -= Back;
            if (GodotObject.IsInstanceValid(screen)) screen.SubmenuClosed -= EditorClosed;
            if (GodotObject.IsInstanceValid(pause)) pause.SubmenuClosed -= Detach;
        }

        private void Back(NClickableControl button) => CloseAfterInput();

        private void EditorClosed()
        {
            // Escape and the native pause hotkey may close the entire stack
            // independently of Back. SubmenuClosed runs after the editor cleanup.
            if (_session != this || !GodotObject.IsInstanceValid(container)) return;
            if (!container.InUse) ClearBackdropIfIdle(container);
            else CloseAfterInput();
        }

        // Allow SkinChanger to finish dragging and the native Pop to finish
        // restoring focus before closing the pause screen beneath the editor.
        private void CloseAfterInput()
        {
            if (_pending) return;
            _pending = true;
            Callable.From(() =>
            {
                if (_session != this) return;
                _pending = false;
                if (!Arena.Active || !GodotObject.IsInstanceValid(container) ||
                    container.CurrentCapstoneScreen != menus || !GodotObject.IsInstanceValid(menus))
                {
                    Detach();
                    return;
                }
                var top = menus.Stack.Peek();
                if (top != screen && top != pause) return;
                Detach();
                CloseToBattle(container, menus);
            }).CallDeferred();
        }
    }
}
