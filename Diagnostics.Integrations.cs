using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace TrainingGround;

internal static partial class Diagnostics
{
    internal sealed record Integration(string Name, bool Loaded, string? Version, string[] Unavailable)
    {
        internal bool Compatible => Loaded && Unavailable.Length == 0;
        internal string Summary => Name + "　" + (!Loaded ? Lang.Text("未加载（可选）") : Compatible ? Lang.Text("接口正常") :
            Lang.Text("不可用：") + string.Join(Lang.Code == "eng" ? ", " : "、", Unavailable));
    }

    internal static string Report() => string.Join("\n", Check().Select(m => m.Summary));

    // Only inspect known types in already loaded assemblies. A mod can load
    // after us, so resolve afresh when asked, never on startup or on a timer.
    internal static Integration[] Check()
    {
        var modules = AppDomain.CurrentDomain.GetAssemblies();
        Assembly? Find(string name) => modules.FirstOrDefault(a => !a.IsDynamic && a.GetName().Name == name);
        return [
            Probe(Lang.Text("皮肤管理器"), Find("Gurio.SkinChanger"),
                (Lang.Text("右键换肤"), Shortcut), (Lang.Text("临时换景"), Background), (Lang.Text("事件背景"), EventBackground),
                (Lang.Text("怪物调整"), Transform), (Lang.Text("怪物选项"), Choices), (Lang.Text("外观筛选"), MonsterSkins.Supports)),
            Probe("BaseLib " + Lang.Text("资源接口"), Find("BaseLib"),
                (Lang.Text("资源调整"), BaseValues), (Lang.Text("自动识别"), BaseCards), (Lang.Text("计数器"), BaseCounter)),
            Probe("RitsuLib " + Lang.Text("资源接口"), Find("STS2-RitsuLib.Runtime"),
                (Lang.Text("资源调整"), RitsuValues), (Lang.Text("费用识别"), RitsuCosts), (Lang.Text("用量识别"), RitsuUses), (Lang.Text("计数器"), RitsuCounter))
        ];
    }

    private static Integration Probe(string name, Assembly? assembly, params (string Label, Func<Assembly, bool> Verify)[] tests)
    {
        var failed = new List<string>();
        foreach (var (label, verify) in tests)
        {
            try { if (assembly != null && verify(assembly)) continue; }
            catch (Exception) { /* A missing type or ambiguous overload only affects this feature. */ }
            failed.Add(label);
        }
        return new(name, assembly != null, assembly?.GetName().Version?.ToString(), failed.ToArray());
    }

    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags Instance = Hidden | BindingFlags.Public;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const string Skin = "STS2SkinChanger.", Ui = Skin + "Ui.", Core = Skin + "Core.";
    private const string Base = "BaseLib.Abstracts.", Ritsu = ExtraResource.Ritsu;

    private static bool Method(Type? type, string name, BindingFlags flags, Type result, params Type[] args)
    {
        var method = type?.GetMethod(name, flags, null, args, null);
        return method != null && method.ReturnType == result &&
            method.GetParameters().Select(p => p.ParameterType).SequenceEqual(args);
    }

    // The live resource adapters look up public methods by name. A new,
    // ambiguous overload breaks that contract even if the old signature remains.
    private static bool Public(Type? type, string name, Type result, params Type[] args) =>
        type?.GetMethod(name) is { IsStatic: true } && Method(type, name, BindingFlags.Public | BindingFlags.Static, result, args);

    private static bool Property(Type? type, string name, Type expected) =>
        type?.GetProperty(name) is { GetMethod: { IsPublic: true, IsStatic: false } } prop &&
        prop.PropertyType == expected && prop.GetIndexParameters().Length == 0;

    private static bool Shortcut(Assembly a) =>
        Method(a.GetType(Ui + "CharacterAppearancePauseMenu"), "Open", Static, typeof(void), typeof(NPauseMenu)) &&
        Method(a.GetType(Ui + "CharacterAppearanceScreen"), "SelectCreatureTarget", Instance, typeof(bool),
            typeof(NCreature), typeof(Vector2));

    private static bool Background(Assembly a)
    {
        var service = a.GetType(Core + "BackgroundSkinService");
        return SkinBridge.BackgroundReady(a, render: false) &&
            Method(service, "GetSelection", Static, typeof(string), typeof(string)) &&
            Method(service, "SetSelection", Static, typeof(bool), typeof(string), typeof(string)) &&
            Method(service, "RefreshCurrentActIfNeeded", Static, typeof(void), typeof(string));
    }

    private static bool EventBackground(Assembly a)
    {
        var service = a.GetType(Core + "BackgroundSkinService");
        return SkinBridge.BackgroundReady(a, render: true) &&
            Method(service, "ApplyToResult", Static, typeof(void), typeof(EncounterModel), typeof(ActModel),
                typeof(Rng), typeof(NCombatBackground).MakeByRefType()) &&
            Method(service, "ApplyToRoom", Static, typeof(void), typeof(NCombatRoom), typeof(IRunState));
    }

    private static bool Transform(Assembly a)
    {
        var service = a.GetType(Core + "SkinService");
        var runtime = a.GetType(Ui + "CharacterAppearanceRuntime");
        return a.GetType(Skin + "Catalog.SkinGroup") is { } group &&
            a.GetType(Ui + "CreatureAppearanceBinding") is { } binding &&
            a.GetType(Core + "CharacterCombatTransform") is { } transform &&
            Property(binding, "Group", group) && Property(group, "Id", typeof(string)) &&
            group.GetConstructor(Instance, null, [typeof(string), typeof(string)], null) != null &&
            binding.GetConstructor(Instance, null, [group, typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool)], null) != null &&
            Method(runtime, "TryGetCreatureAppearance", Static, typeof(bool), typeof(NCreature), binding.MakeByRefType()) &&
            Method(runtime, "GetCreatureCombatTransform", Static, transform, typeof(NCreature), binding) &&
            Method(runtime, "SetCreatureCombatTransform", Static, transform, typeof(NCreature), transform, typeof(bool)) &&
            Method(service, "NormalizeCharacterCombatTransform", Static, transform, transform);
    }

    private static bool Choices(Assembly a)
    {
        var screen = a.GetType(Ui + "CharacterAppearanceScreen");
        var sync = a.GetType(Core + "MultiplayerSkinSync");
        return a.GetType(Core + "ModText") is { IsEnum: true } text && text.GetField("FollowCategory")?.IsLiteral == true &&
            Method(a.GetType(Core + "ModLocalization"), "Get", Static, typeof(string), text) &&
            Method(a.GetType(Ui + "SkinWorkshopEntry"), "RefreshSelectionColor", Static, typeof(void), typeof(OptionButton)) &&
            Method(a.GetType(Ui + "CharacterAppearanceRuntime"), "TryRebuildCreatureVisuals", Static,
                typeof(bool), typeof(NCreature), typeof(string).MakeByRefType(), typeof(bool)) &&
            Method(sync, "BeginCreatureSelectionScope", Static, typeof(IDisposable), typeof(Creature)) &&
            Method(sync, "BeginCompanionGroupSelectionOverride", Static, typeof(IDisposable), typeof(string), typeof(string)) &&
            Method(sync, "GetSelectionForCreature", Static, typeof(string), typeof(Creature), typeof(string)) &&
            Method(screen, "PopulateSkinDropdown", Instance, typeof(void)) &&
            Method(screen, "RequestSkinSelection", Instance, typeof(void), typeof(string)) &&
            Method(screen, "SyncTransformControls", Instance, typeof(void)) &&
            Method(screen, "UpdateDragSurfaceCreature", Instance, typeof(void)) &&
            Method(screen, "EndComparison", Instance, typeof(void)) &&
            Method(screen, "SetStatus", Instance, typeof(void), typeof(string), typeof(bool)) &&
            screen?.GetField("_skinDropdown", Instance)?.FieldType == typeof(OptionButton) &&
            screen.GetField("_targetCreature", Instance)?.FieldType == typeof(NCreature) &&
            screen.GetField("_transformKey", Instance)?.FieldType == typeof(string) &&
            screen.GetField("_group", Instance)?.FieldType.FullName == Skin + "Catalog.SkinGroup";
    }

    private static bool BaseValues(Assembly a)
    {
        var model = a.GetType(Base + "CustomResource");
        return Property(model, "Id", typeof(string)) && Property(model, "Owner", typeof(Player)) &&
            Property(model, "Amount", typeof(int)) && model!.GetProperty("Amount")?.SetMethod?.IsPublic == true;
    }

    private static bool BaseCards(Assembly a) =>
        a.GetType(Base + "ResourceHandler") is { } handler &&
        a.GetType(Base + "CustomResource") is { } model &&
        a.GetType(Base + "CustomResourcePatches")?.GetField("RegisteredResources",
            BindingFlags.Static | BindingFlags.NonPublic)?.FieldType == typeof(List<>).MakeGenericType(handler) &&
        Property(handler, "GetResource", typeof(Func<,>).MakeGenericType(typeof(PlayerCombatState), model)) &&
        Public(a.GetType(Base + "CustomResources`1"), "CanonicalCost", typeof(int), typeof(CardModel));

    private static bool BaseCounter(Assembly a) => a.GetType(ExtraResource.BaseCounter) is { } type &&
        typeof(Control).IsAssignableFrom(type) && type.GetField("_player", Hidden)?.FieldType == typeof(Player) &&
        type.GetField("_resource", Hidden)?.FieldType.FullName == Base + "CustomResource";

    private static bool RitsuValues(Assembly a)
    {
        var model = a.GetType(Ritsu + "SecondaryResourceDefinition");
        var commands = a.GetType(Ritsu + "SecondaryResourceCmd");
        return Property(model, "Id", typeof(string)) && Property(model, "MinAmount", typeof(int)) &&
            Property(model, "HardMaxAmount", typeof(int)) && Property(model, "ClampToMaxAmount", typeof(bool)) &&
            Public(commands, "Get", typeof(int), typeof(Player), typeof(string)) &&
            Public(commands, "GetMax", typeof(int?), typeof(Player), typeof(string)) &&
            Public(commands, "Set", typeof(Task<int>), typeof(Player), typeof(string), typeof(int), typeof(AbstractModel));
    }

    private static bool RitsuSet(Assembly a, string name, Type set) =>
        a.GetType(Ritsu + "SecondaryResourceDefinition") is { } model &&
        Public(a.GetType(Ritsu + "ModSecondaryResourceRegistry"), "GetDefinitionsSnapshot", model.MakeArrayType()) &&
        Public(a.GetType(Ritsu + "SecondaryResourceCardExtensions"), name, typeof(bool), typeof(CardModel), set.MakeByRefType());

    private static bool RitsuCosts(Assembly a) => a.GetType(Ritsu + "SecondaryResourceCostSet") is { } set &&
        RitsuSet(a, "TryGetSecondaryCosts", set) && set.GetProperty("ResourceIds") is { CanRead: true } ids &&
        typeof(IEnumerable<string>).IsAssignableFrom(ids.PropertyType);

    private static bool RitsuUses(Assembly a) => a.GetType(Ritsu + "SecondaryResourcePlayUseSet") is { } set &&
        RitsuSet(a, "TryGetSecondaryResourceUses", set) && a.GetType(Ritsu + "SecondaryResourcePlayUse") is { } use &&
        Property(use, "ResourceId", typeof(string)) && set.GetMethod("Snapshot") is { IsStatic: false } read &&
        read.GetParameters().Length == 0 && typeof(IEnumerable<>).MakeGenericType(use).IsAssignableFrom(read.ReturnType);

    private static bool RitsuCounter(Assembly a) => a.GetType(ExtraResource.RitsuCounter) is { } type &&
        typeof(Control).IsAssignableFrom(type) && type.GetField("_boundPlayer", Hidden)?.FieldType == typeof(Player) &&
        type.GetField("_definition", Hidden)?.FieldType.FullName == Ritsu + "SecondaryResourceDefinition";
}
