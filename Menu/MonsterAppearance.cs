using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace TrainingGround;

// Keep Skin Changer's actual group for the catalog and workshop, but never
// use the monster species as the identity of a combatant being edited.
internal static class MonsterAppearance
{
    private const BindingFlags Access = BindingFlags.Public | BindingFlags.NonPublic;
    private const string Follow = "__monster_category__", Default = "__base__";
    private sealed record Target(NCreature Body, string Key, string GroupId, object Group, object Binding, object? Original)
    {
        internal object? Transform;
        internal string? Choice;
        internal string? Override;
    }
    private static readonly Dictionary<Creature, Target> Bindings = new(ReferenceEqualityComparer.Instance);
    private static ConstructorInfo? _group, _binding;
    private static PropertyInfo? _bindingGroup, _groupId;
    private static MethodInfo? _normalize;
    private static Action<OptionButton>? _refreshColor;
    private static Func<string>? _followLabel;
    private static bool _ready, _editingEnabled;
    private delegate bool Rebuild(NCreature body, out string? error, bool ignoreOwnership);
    private static Rebuild? _rebuild;
    private static Func<string, string, IDisposable?>? _override;
    private static MethodInfo? _sync, _drag, _status, _endComparison;
    private static MethodInfo? _priority;
    private static Func<string, string, string?>? _provider;
    private static Func<string, string?>? _behavior;
    private static ConstructorInfo? _ownership;

    internal static void Clear()
    {
        _editingEnabled = false;
        Bindings.Clear();
    }

    // Activate only after the room has initialized its original visuals. Both
    // Skin Changer's pause menu and the training shortcut can now edit first.
    internal static void BeginFight() => _editingEnabled = _ready && Arena.Active;
    internal static bool Available => _editingEnabled;

    internal static void Prepare(Assembly mod)
    {
        if (_ready) return;
        var patches = new Harmony("local.TrainingGround.MonsterAppearance");
        try
        {
            var group = mod.GetType("STS2SkinChanger.Catalog.SkinGroup", true)!;
            var binding = mod.GetType("STS2SkinChanger.Ui.CreatureAppearanceBinding", true)!;
            var runtime = mod.GetType("STS2SkinChanger.Ui.CharacterAppearanceRuntime", true)!;
            var service = mod.GetType("STS2SkinChanger.Core.SkinService", true)!;
            var transform = mod.GetType("STS2SkinChanger.Core.CharacterCombatTransform", true)!;
            _group = group.GetConstructor(Access | BindingFlags.Instance, null, [typeof(string), typeof(string)], null);
            _binding = binding.GetConstructor(Access | BindingFlags.Instance, null,
                [group, typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool)], null);
            var lookup = runtime.GetMethod("TryGetCreatureAppearance", Access | BindingFlags.Static, null,
                [typeof(NCreature), binding.MakeByRefType()], null);
            _bindingGroup = binding.GetProperty("Group", Access | BindingFlags.Instance);
            _groupId = group.GetProperty("Id", Access | BindingFlags.Instance);
            var read = runtime.GetMethod("GetCreatureCombatTransform", Access | BindingFlags.Static, null,
                [typeof(NCreature), binding], null);
            var write = runtime.GetMethod("SetCreatureCombatTransform", Access | BindingFlags.Static, null,
                [typeof(NCreature), transform, typeof(bool)], null);
            _normalize = service.GetMethod("NormalizeCharacterCombatTransform", Access | BindingFlags.Static, null,
                [transform], null);
            if (_group == null || _binding == null || _bindingGroup?.PropertyType != group ||
                _groupId?.PropertyType != typeof(string) || lookup?.ReturnType != typeof(bool) ||
                read?.ReturnType != transform || write?.ReturnType != transform || _normalize?.ReturnType != transform)
                throw new MissingMethodException(Lang.Text("皮肤切换器的目标或调整接口已变化"));

            // Match the provider's internal return / out types without a DLL dependency.
            static HarmonyMethod Hook(string name, params Type[] types) =>
                new(typeof(MonsterAppearance).GetMethod(name, Access | BindingFlags.Static)!.MakeGenericMethod(types));
            patches.Patch(read, prefix: Hook(nameof(ReadTransform), transform, binding));
            patches.Patch(write, prefix: Hook(nameof(WriteTransform), transform));
            patches.Patch(lookup, postfix: Hook(nameof(Bind), binding));
            EnableChoices(mod);
            _ready = true;
        }
        catch (Exception error)
        {
            patches.UnpatchAll(patches.Id);
            Plugin.Log.Warn("怪物独立调整接口不可用 " + error.GetBaseException().Message);
        }
    }

    private static void EnableChoices(Assembly mod)
    {
        var patches = new Harmony("local.TrainingGround.MonsterChoices");
        try
        {
            var screen = mod.GetType("STS2SkinChanger.Ui.CharacterAppearanceScreen", true)!;
            var labels = mod.GetType("STS2SkinChanger.Core.ModLocalization", true)!;
            var text = mod.GetType("STS2SkinChanger.Core.ModText", true)!;
            var workshop = mod.GetType("STS2SkinChanger.Ui.SkinWorkshopEntry", true)!;
            var runtime = mod.GetType("STS2SkinChanger.Ui.CharacterAppearanceRuntime", true)!;
            var selections = mod.GetType("STS2SkinChanger.Core.MultiplayerSkinSync", true)!;
            _rebuild = runtime.GetMethod("TryRebuildCreatureVisuals", Access | BindingFlags.Static, null,
                [typeof(NCreature), typeof(string).MakeByRefType(), typeof(bool)], null)!.CreateDelegate<Rebuild>();
            _override = selections.GetMethod("BeginCompanionGroupSelectionOverride", Access | BindingFlags.Static, null,
                [typeof(string), typeof(string)], null)!.CreateDelegate<Func<string, string, IDisposable?>>();
            var scope = selections.GetMethod("BeginCreatureSelectionScope", Access | BindingFlags.Static, null,
                [typeof(Creature)], null);
            var selection = selections.GetMethod("GetSelectionForCreature", Access | BindingFlags.Static, null,
                [typeof(Creature), typeof(string)], null);
            MethodInfo Editor(string name, params Type[] args) =>
                screen.GetMethod(name, Access | BindingFlags.Instance, null, args, null)
                    ?? throw new MissingMethodException(screen.Name, name);
            _sync = Editor("SyncTransformControls");
            _drag = Editor("UpdateDragSurfaceCreature");
            _status = Editor("SetStatus", typeof(string), typeof(bool));
            _endComparison = Editor("EndComparison");
            var follow = Enum.Parse(text, "FollowCategory");
            var get = labels.GetMethod("Get", Access | BindingFlags.Static, null, [text], null);
            var populate = screen.GetMethod("PopulateSkinDropdown", Access | BindingFlags.Instance, null, Type.EmptyTypes, null);
            var request = screen.GetMethod("RequestSkinSelection", Access | BindingFlags.Instance, null, [typeof(string)], null);
            if (get?.ReturnType != typeof(string) || populate?.ReturnType != typeof(void) || request?.ReturnType != typeof(void) ||
                scope?.ReturnType != typeof(IDisposable) || selection?.ReturnType != typeof(string))
                throw new MissingMethodException(Lang.Text("皮肤选择接口已变化"));
            _refreshColor = workshop.GetMethod("RefreshSelectionColor", Access | BindingFlags.Static, null,
                [typeof(OptionButton)], null)!.CreateDelegate<Action<OptionButton>>();
            patches.Patch(scope, prefix: new HarmonyMethod(typeof(MonsterAppearance), nameof(BeginSelection)));
            patches.Patch(selection, prefix: new HarmonyMethod(typeof(MonsterAppearance), nameof(ReadSelection)));
            patches.Patch(request, prefix: new HarmonyMethod(typeof(MonsterAppearance), nameof(Choose)));
            patches.Patch(populate, postfix: new HarmonyMethod(typeof(MonsterAppearance), nameof(Populate)));
            _followLabel = () => (string)get.Invoke(null, [follow])!;
            _priority = mod.GetType("STS2SkinChanger.Core.SkinService")?.GetMethod("GetVisualPriorityStates",
                Access | BindingFlags.Static, null, [typeof(string)], null);
            EnableProviderSelection(mod, selections);
        }
        catch (Exception error)
        {
            _followLabel = null;
            patches.UnpatchAll(patches.Id);
            Plugin.Log.Warn("怪物独立外观选择不可用 " + error.GetBaseException().Message);
        }
    }

    // Some DLL-backed appearances check ownership separately from the PCK
    // selection scope. Never enable a provider's global behavior patches here.
    private static void EnableProviderSelection(Assembly mod, Type selections)
    {
        try
        {
            var resolve = selections.GetMethod("ResolveCreatureVisualOwnership", Access | BindingFlags.Static, null,
                [typeof(Creature)], null)!;
            var ownership = resolve.ReturnType;
            _ownership = ownership.GetConstructor(Access | BindingFlags.Instance, null,
                [typeof(MegaCrit.Sts2.Core.Entities.Players.Player), typeof(string), typeof(string),
                    typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(bool)], null);
            if (_ownership == null) return;
            _provider = selections.GetMethod("ResolveRuntimeProvider", Access | BindingFlags.Static, null,
                [typeof(string), typeof(string)], null)!.CreateDelegate<Func<string, string, string?>>();
            _behavior = mod.GetType("STS2SkinChanger.Core.ManagedSkinModLoader", true)!
                .GetMethod("ResolveBehaviorProviderId", Access | BindingFlags.Static, null, [typeof(string)], null)!
                .CreateDelegate<Func<string, string?>>();
            var hook = typeof(MonsterAppearance).GetMethod(nameof(Ownership), Access | BindingFlags.Static)!;
            new Harmony("local.TrainingGround.MonsterProvider").Patch(resolve,
                postfix: new HarmonyMethod(hook.MakeGenericMethod(ownership)));
        }
        catch (Exception e) { Plugin.Log.Warn("怪物动态外观接口不可用 " + e.GetBaseException().Message); }
    }

    private static void Ownership<T>(Creature? __0, ref T __result)
    {
        if (!Current(__0) || !Bindings.TryGetValue(__0!, out var target) || target.Override is not { } choice) return;
        var provider = _provider!(target.GroupId, choice);
        var behavior = provider == null ? null : _behavior!(provider);
        __result = (T)_ownership!.Invoke([null, target.GroupId, choice, provider, behavior, false, false, false]);
    }

    private static bool Current(Creature? entity) =>
        _editingEnabled && Arena.Active && entity is { IsEnemy: true, IsAlive: true, Monster: not null, CombatState: { } combat } &&
        ReferenceEquals(combat, Arena.Player?.Creature.CombatState);

    private static Target? Find(NCreature? body) =>
        _editingEnabled && GodotObject.IsInstanceValid(body) && Current(body!.Entity) &&
        Bindings.TryGetValue(body.Entity, out var target) && target.Body == body ? target : null;

    private static Target? Selected(NCreature? body, string? key, object? group) =>
        Find(body) is { } target && target.Key == key && ReferenceEquals(target.Group, group) ? target : null;

    private static void Populate(OptionButton? ____skinDropdown, NCreature? ____targetCreature, string? ____transformKey, object? ____group)
    {
        if (Selected(____targetCreature, ____transformKey, ____group) is not { } target ||
            ____skinDropdown is not { Visible: true } dropdown) return;
        if (target.Original == null && dropdown.ItemCount == 2 && dropdown.GetItemMetadata(0).AsString() == Default &&
            dropdown.GetItemMetadata(1).AsString() == "__workshop__")
        {
            dropdown.AddItem(dropdown.GetItemText(1));
            dropdown.SetItemMetadata(2, dropdown.GetItemMetadata(1));
            dropdown.SetItemText(1, dropdown.GetItemText(0));
            dropdown.SetItemMetadata(1, Default);
            dropdown.SetItemText(0, _followLabel!());
            dropdown.SetItemMetadata(0, Follow);
        }
        if (target.Choice != null) SelectChoice(dropdown, target.Choice);
        else if (dropdown.Selected >= 0) target.Choice = dropdown.GetItemMetadata(dropdown.Selected).AsString();
    }

    // Follow the first enabled option that actually exists for this monster.
    // The global group may itself have a manual override, so reading that
    // override would not necessarily reproduce the category's choice.
    private static string? CategoryChoice(Target target, OptionButton dropdown)
    {
        if (_priority?.Invoke(null, [target.GroupId]) is not IEnumerable states) return null;
        foreach (var state in states)
        {
            var type = state.GetType();
            if (type.GetProperty("Enabled")?.GetValue(state) is not true ||
                type.GetProperty("OptionId")?.GetValue(state) is not string id) continue;
            for (int i = 0; i < dropdown.ItemCount; i++)
                if (dropdown.GetItemMetadata(i).AsString() == id) return id;
        }
        return Default;
    }

    // The provider opens and disposes a scope around each visual factory.
    // Supply an in-memory resource choice only for that factory's creature.
    private static bool BeginSelection(Creature? __0, ref IDisposable? __result)
    {
        if (!Current(__0) || !Bindings.TryGetValue(__0!, out var target) ||
            target.Override is not { } skin || target.Original == null) return true;
        __result = _override!(target.GroupId, skin);
        return false;
    }

    private static bool ReadSelection(Creature? __0, string __1, ref string __result)
    {
        if (!Current(__0) || !Bindings.TryGetValue(__0!, out var target) ||
            target.Override is not { } skin || !StringComparer.OrdinalIgnoreCase.Equals(__1, target.GroupId)) return true;
        __result = skin;
        return false;
    }

    private static bool Choose(object __instance, string __0, OptionButton ____skinDropdown,
        NCreature? ____targetCreature, string? ____transformKey, object? ____group)
    {
        var target = Selected(____targetCreature, ____transformKey, ____group);
        if (target == null) return !Current(____targetCreature?.Entity);
        // Never fall back to the global selection writer after a failed change.
        var before = target.Choice;
        var previous = target.Override;
        bool applied = false;
        try
        {
            _endComparison!.Invoke(__instance, null);
            target.Choice = __0;
            if (target.Original != null && before != __0)
            {
                target.Override = __0 == Follow ? CategoryChoice(target, ____skinDropdown) : __0;
                if (!_rebuild!(target.Body, out var error, false))
                    throw new InvalidOperationException(error);
                applied = true;
                _sync!.Invoke(__instance, null);
                _drag!.Invoke(__instance, null);
            }
            SelectChoice(____skinDropdown, __0);
            _status!.Invoke(__instance, ["", false]);
        }
        catch (Exception error)
        {
            if (!applied)
            {
                target.Choice = before;
                target.Override = previous;
            }
            Plugin.Log.Warn("怪物独立换肤失败 " + error.GetBaseException().Message);
            if (target.Choice is { } original) SelectChoice(____skinDropdown, original);
            _status!.Invoke(__instance, [Lang.Text("这只怪物无法单独使用该外观"), true]);
        }
        return false;
    }

    private static void SelectChoice(OptionButton dropdown, string id)
    {
        for (int i = 0; i < dropdown.ItemCount; i++)
            if (dropdown.GetItemMetadata(i).AsString() == id)
            {
                dropdown.Select(i);
                _refreshColor!(dropdown);
                return;
            }
    }

    private static void Bind<T>(NCreature __0, ref T __1, ref bool __result) where T : class
    {
        if (!_editingEnabled || !GodotObject.IsInstanceValid(__0) || !Current(__0.Entity)) return;
        var entity = __0.Entity;
        var real = __result ? _bindingGroup!.GetValue(__1) : null;
        if (!Bindings.TryGetValue(entity, out var entry) || entry.Body != __0 ||
            (real != null && !ReferenceEquals(real, entry.Group)))
        {
            var monster = entity.Monster!;
            string key = "FloorZero::" + __0.GetInstanceId();
            var group = real ?? _group!.Invoke([monster.Id.Entry.ToLowerInvariant(), SelectionUi.NameOf(monster)]);
            var binding = _binding!.Invoke([group, key, real != null, _followLabel != null, true, true]);
            entry = new Target(__0, key, (string)_groupId!.GetValue(group)!, group, binding, real == null ? null : __1)
            {
                Transform = entry?.Transform,
                Override = entry?.Override,
                Choice = real == null ? Follow : entry?.Original == null ? null : entry.Choice
            };
            Bindings[entity] = entry;
        }
        __1 = (T)entry.Binding;
        __result = true;
    }

    // Until this monster is moved, preserve the actual provider's saved scale
    // and offsets. Once edited, retain the normalized value for this body.
    private static bool ReadTransform<T, TBinding>(NCreature __0, ref TBinding __1, ref T __result)
    {
        if (Find(__0) is not { } target) return true;
        if (target.Transform is T value)
        {
            __result = value;
            return false;
        }
        if (target.Original is TBinding original) __1 = original;
        return true;
    }

    private static bool WriteTransform<T>(NCreature __0, T __1, ref T __result)
    {
        if (Find(__0) is not { } target)
        {
            // A stale editor target must not fall through to a species-wide save.
            if (!_editingEnabled || !GodotObject.IsInstanceValid(__0) || !Current(__0.Entity)) return true;
            __result = __1;
            return false;
        }
        target.Transform = _normalize!.Invoke(null, [__1])!;
        __result = (T)target.Transform;
        return false;
    }
}
