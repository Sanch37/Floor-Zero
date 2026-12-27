// Compiled separately by verify.ps1. Never execute a game or mod method.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            AssemblyLoadContext.Default.LoadFromAssemblyPath(args[0]);
            string? Optional(int index) => args.ElementAtOrDefault(index) is { } arg && arg != "-" ? arg : null;
            return Verify.Run(args[1], args[2], args[3], Optional(4), Optional(5), Optional(6));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex.Message);
            return 1;
        }
    }
}

static class Verify
{
    const string Patch = "HarmonyLib.HarmonyPatch";
    const string Prefix = "HarmonyLib.HarmonyPrefix";
    const string Postfix = "HarmonyLib.HarmonyPostfix";
    const string Init = "MegaCrit.Sts2.Core.Modding.ModInitializerAttribute";
    static int errors;

    static void Check(bool ok, string message)
    {
        if (ok) return;
        errors++;
        Console.Error.WriteLine("FAIL " + message);
    }

    static bool Has(ICustomAttributeProvider item, string name) =>
        item.CustomAttributes.Any(a => a.AttributeType.FullName == name);

    static IEnumerable<MethodReference> Calls(MethodDefinition method) =>
        method.Body.Instructions.Where(i => i.OpCode.Code is Code.Call or Code.Callvirt)
            .Select(i => (MethodReference)i.Operand);

    static string Key(MethodReference method) => method.DeclaringType.Name + "." + method.Name;

    static void Manifest(ModuleDefinition mod, string path, string gameDir)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var m = json.RootElement;
        string id = mod.Assembly.Name.Name;
        Check(id == "TrainingGround" && id == m.GetProperty("id").GetString() &&
            id == Path.GetFileNameWithoutExtension(path) && mod.Name == id + ".dll",
            "DLL, assembly and manifest IDs must match TrainingGround");
        Check(!string.IsNullOrWhiteSpace(m.GetProperty("name").GetString()), "Missing mod name");
        Check(m.GetProperty("has_dll").GetBoolean() && !m.GetProperty("has_pck").GetBoolean() &&
            m.GetProperty("dependencies").GetArrayLength() == 0, "Expected a standalone DLL-only mod");
        var version = Version.Parse(m.GetProperty("version").GetString()!);
        var dllVersion = mod.Assembly.Name.Version;
        Check(version.Build >= 0 && dllVersion.ToString(3) == version.ToString(3),
            "Invalid or mismatched mod version");
        string infoPath = Path.Combine(gameDir, "release_info.json");
        if (File.Exists(infoPath))
        {
            using var info = JsonDocument.Parse(File.ReadAllBytes(infoPath));
            var installed = Version.Parse(info.RootElement.GetProperty("version").GetString()!.TrimStart('v'));
            var minimum = Version.Parse(m.GetProperty("min_game_version").GetString()!.TrimStart('v'));
            Check(installed >= minimum, $"Game {installed} is older than {minimum}");
        }
        var entry = mod.GetTypes().Single(t => Has(t, Init));
        var name = (string)entry.CustomAttributes.Single(a => a.AttributeType.FullName == Init).ConstructorArguments[0].Value;
        var init = entry.Methods.Single(p => p.Name == name);
        Check(init.IsStatic && !init.HasParameters && init.ReturnType.FullName == "System.Void",
            "Initializer must be a parameterless static void method");
        var setup = mod.GetType("TrainingGround.PatchSetup");
        Check(Calls(init).Any(c => Key(c) == "PatchSetup.EnsureMenu") &&
            !Calls(init).Any(c => c.Name is "PatchAll" or "EnsureInput" or "EnsureTraining"),
            "Initializer should only install the menu entry");
        Check(Calls(setup.Methods.Single(m => m.Name == "Install")).Any(c => Key(c) == "Harmony.UnpatchAll"),
            "Missing rollback on patch failure");
        foreach (var dialog in new[] { "StartMenu", "SettingsWindow" })
            Check(Calls(mod.GetType("TrainingGround." + dialog).Methods.Single(m => m.Name == "Open"))
                .Any(c => Key(c) == "PatchSetup.EnsureInput"), dialog + " must enable input isolation before opening");
        Console.WriteLine($"{id} {version}, initializer {Key(init)}");
    }

    // Harmony merges class-level target attributes with method-level overrides.
    // Reject unfamiliar selectors instead of silently treating them as ordinary calls.
    static MethodDefinition Target(ModuleDefinition game, MethodDefinition hook)
    {
        string? type = null, name = null;
        string[]? arguments = null;
        int kind = 0;
        foreach (var attr in hook.DeclaringType.CustomAttributes.Concat(hook.CustomAttributes)
                     .Where(a => a.AttributeType.FullName == Patch))
        foreach (var a in attr.ConstructorArguments)
        {
            switch (a.Type.FullName)
            {
                case "System.Type": type = ((TypeReference)a.Value).FullName; break;
                case "System.String": name = (string)a.Value; break;
                case "HarmonyLib.MethodType": kind = Convert.ToInt32(a.Value); break;
                case "System.Type[]":
                    arguments = ((CustomAttributeArgument[])a.Value)
                        .Select(x => ((TypeReference)x.Value).FullName).ToArray();
                    break;
                default: throw new Exception($"Unsupported selector {a.Type.FullName}");
            }
        }
        name = kind switch
        {
            0 => name, 1 => "get_" + name, 2 => "set_" + name,
            3 => ".ctor", 4 => ".cctor", _ => throw new Exception($"Unsupported MethodType {kind}")
        };
        var cls = type == null ? null : game.GetType(type);
        if (cls == null) throw new Exception($"Missing target type {type}");
        var matches = cls.Methods.Where(m => m.Name == name && (arguments == null ||
            m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(arguments))).ToArray();
        if (matches.Length != 1) throw new Exception($"{type}.{name} matched {matches.Length} methods");
        return matches[0];
    }

    static string ValueTypeOf(TypeReference t) =>
        t is ByReferenceType r ? r.ElementType.FullName : t.FullName;

    static void Signature(MethodDefinition hook, MethodDefinition original, bool prefix)
    {
        string where = Key(hook) + " -> " + original.FullName;
        Check(hook.IsStatic && !hook.HasGenericParameters, where + " must be static and non-generic");
        Check(hook.ReturnType.FullName == "System.Void" ||
            prefix && hook.ReturnType.FullName == "System.Boolean", where + " unexpected return type");
        foreach (var p in hook.Parameters)
        {
            if (p.Name == "__state") continue; // checked across both hooks below
            string? expected = p.Name switch
            {
                "__instance" when !original.IsStatic => original.DeclaringType.FullName,
                "__result" when original.ReturnType.FullName != "System.Void" => original.ReturnType.FullName,
                "__originalMethod" => "System.Reflection.MethodBase",
                "__args" => "System.Object[]",
                "__runOriginal" => "System.Boolean",
                // Harmony's ___ prefix injects a field on the declaring type.
                _ when p.Name.StartsWith("___", StringComparison.Ordinal) =>
                    original.DeclaringType.Fields.Where(f => f.Name == p.Name.Substring(3) &&
                        (!original.IsStatic || f.IsStatic)).Select(f => ValueTypeOf(f.FieldType)).SingleOrDefault(),
                _ => original.Parameters.Where(x => x.Name == p.Name)
                        .Select(x => ValueTypeOf(x.ParameterType)).SingleOrDefault()
            };
            Check(expected == ValueTypeOf(p.ParameterType),
                $"{where}: {p.Name} expected {expected ?? "<missing>"}, got {p.ParameterType.FullName}");
        }
    }

    // Walk the argument expressions backwards to find the producer of shouldSave.
    // This accepts straight-line argument lists only. A changed/unknown pattern
    // needs review, since a zero among unrelated optional arguments proves nothing.
    static bool StartsWithoutSaving(Instruction call)
    {
        var method = ((MethodReference)call.Operand).Resolve();
        var flag = method.Parameters.Single(p => p.Name == "shouldSave");
        int depth = method.Parameters.Count - 1 - flag.Index;
        for (var i = call.Previous; i != null; i = i.Previous)
        {
            if (i.OpCode.Code is Code.Call or Code.Callvirt)
            {
                var callee = (MethodReference)i.Operand;
                if (callee.ReturnType.FullName != "System.Void" && depth-- == 0) return false;
                depth += callee.Parameters.Count + (callee.HasThis ? 1 : 0);
            }
            else if (i.OpCode.Code == Code.Initobj) depth++;
            else if (i.OpCode.Code == Code.Nop) continue;
            else if (i.OpCode.StackBehaviourPop == StackBehaviour.Pop0 &&
                i.OpCode.StackBehaviourPush is StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushref)
            {
                if (depth-- == 0) return i.OpCode.Code == Code.Ldc_I4_0;
            }
            else return false;
        }
        return false;
    }

    static void Isolation(ModuleDefinition mod, List<(MethodDefinition Hook, MethodDefinition Target)> hooks)
    {
        // Each overload must be guarded at the storage boundary, even for manual saves.
        var guards = new Dictionary<string, int>
        {
            ["SaveManager.SaveRun"] = 1, ["RunSaveManager.SaveRun"] = 2,
            ["RunSaveManager.DeleteCurrentRun"] = 1, ["RunSaveManager.DeleteCurrentMultiplayerRun"] = 1,
            ["ProgressSaveManager.SaveProgress"] = 1, ["RunHistorySaveManager.SaveHistory"] = 1,
            ["RunManager.WriteReplay"] = 1, ["AchievementsUtil.Unlock"] = 1
        };
        foreach (var (key, count) in guards)
        {
            var found = hooks.Where(p => Key(p.Target) == key && Has(p.Hook, Prefix)).ToArray();
            Check(found.Select(p => p.Target.FullName).Distinct().Count() == count, $"Missing guard for {key}");
            foreach (var (hook, target) in found)
            {
                Check(hook.ReturnType.FullName == "System.Boolean" &&
                    Calls(hook).Any(c => Key(c) == "Arena.get_Active"), $"Missing training check in {Key(hook)}");
                if (target.ReturnType.FullName == "System.Threading.Tasks.Task")
                    Check(hook.Parameters.Any(p => p.Name == "__result" && p.ParameterType.IsByReference),
                        $"Missing replacement Task in {Key(hook)}");
            }
        }
        var arena = mod.GetType("TrainingGround.Arena");
        foreach (string target in new[] { "NCombatUi.OnCombatWon", "SaveManager.UpdateProgressAfterCombatWon" })
            Check(hooks.Any(p => Key(p.Target) == target && Has(p.Hook, Prefix) &&
                p.Hook.Parameters.Any(a => a.ParameterType.Name == "CombatRoom") &&
                Calls(p.Hook).Any(c => Key(c) == "Arena.IsCurrentRoom") &&
                Calls(p.Hook).Any(c => Key(c) == "Arena.IsTrainingRoom")),
                $"Check the source room for delayed combat events in {target}");
        var finish = arena.Methods.Single(m => m.Name == "FinishTransition");
        Check(Calls(finish).Any(c => Key(c) == "ArenaUi.FinishLoading"), "Always remove the loading curtain on recovery");
        foreach (string method in new[] { "Start", "Change", "Exit" })
        {
            var move = arena.NestedTypes.Single(t => t.Name.StartsWith("<" + method + ">d__"))
                .Methods.Single(m => m.Name == "MoveNext");
            Check(Calls(move).Any(c => Key(c) == Key(finish)), $"Restore input after {method}");
            if (method == "Start")
            {
                var steps = Calls(move).Select(Key).ToList();
                int install = steps.IndexOf("PatchSetup.EnsureTraining");
                Check(install >= 0 && install < steps.IndexOf("SaveManager.set_Progress")
                    && install < steps.IndexOf("SkinBridge.EnableCompatibility"),
                    "Install the training guards before replacing player progress or activating skin integration");
            }
        }
        var arenaCalls = arena.NestedTypes.SelectMany(t => t.Methods)
            .Concat(arena.Methods).Where(m => m.HasBody).SelectMany(Calls).Select(Key).ToHashSet();
        foreach (string key in new[] { "JsonSerializationUtility.ToJson", "JsonSerializationUtility.FromJson",
                     "ProgressState.FromSerializable", "SaveManager.set_Progress", "NGame.StartNewSingleplayerRun" })
            Check(arenaCalls.Contains(key), $"Missing session isolation step {key}");
        var release = arena.Methods.Single(m => m.Name == "Release");
        Check(Calls(release).Any(c => Key(c) == "SaveManager.set_Progress"), "Missing progress restore");
        var change = arena.NestedTypes.Single(t=>t.Name.StartsWith("<Change>d__")).Methods.Single(m=>m.Name=="MoveNext");
        var swap = Calls(change).Select(Key).ToList();
        int prepare = swap.IndexOf("BattleRules.CreateFormation");
        int validate = swap.IndexOf("BattleRules.ValidatePicks");
        Check(swap.IndexOf("TrainingSeed.get_Selected") >= 0 && swap.IndexOf("TrainingSeed.get_Selected") < validate &&
            validate < prepare, "Fixed-seed swaps validate slots before generating on the fresh run");
        Check(prepare >= 0 && prepare < swap.IndexOf("ArenaUi.Loading") &&
            prepare < swap.IndexOf("Creature.SetCurrentHpInternal") && prepare < swap.IndexOf("Arena.Fight"),
            "Prepare replacement opponents before changing health or resetting the current fight");
        Check(swap.IndexOf("Arena.set_Lineup") > prepare && swap.LastIndexOf("Arena.set_Lineup") > swap.IndexOf("Arena.Fight"),
            "Commit lineup after preflight and restore it on failure");
        Check(Calls(release).Any(c => Key(c) == "MonsterShelf.ClearDraft"), "Discard the draft on leaving training");
        var fight = arena.NestedTypes.Single(t => t.Name.StartsWith("<Fight>d__")).Methods.Single(m => m.Name == "MoveNext");
        var setup = Calls(fight).Select(Key).ToList();
        Check(setup.IndexOf("MonsterAppearance.Clear") >= 0 &&
            setup.IndexOf("MonsterAppearance.Clear") < setup.IndexOf("BattleRules.Enter") &&
            setup.IndexOf("MonsterAppearance.BeginFight") > setup.IndexOf("BattleRules.Enter") &&
            Calls(release).Any(c => Key(c) == "MonsterAppearance.Clear"),
            "Activate individual appearance editing after each room loads, and clear it on exit");
        Check(mod.GetType("TrainingGround.Capture") == null, "No screenshot probe in the release");
        var effects = mod.GetType("TrainingGround.Behaviors").NestedTypes.Single(t => t.Name == "PreviewEffects");
        var effectCalls = effects.Methods.Where(m => m.HasBody).SelectMany(Calls).Select(Key).ToList();
        Check(effectCalls.Contains("PreviewWindow.Crossed") && effectCalls.Contains("SfxCmd.Play") &&
            effectCalls.Contains("NHitSparkVfx.Create") && effectCalls.Contains("VfxCmd.PlayNonCombatVfx"),
            "Preview visuals and sound use timed presentation APIs");
        Check(!effectCalls.Any(k => k.StartsWith("CreatureCmd.") || k.StartsWith("DamageCmd.") ||
            k.StartsWith("PowerCmd.") || k == "MonsterModel.PerformMove" || k == "AttackCommand.Execute"),
            "Action preview must not run combat commands");
        var player = mod.GetType("TrainingGround.Behaviors").NestedTypes.Single(t => t.Name == "PreviewPlayer");
        var choose = Calls(player.Methods.Single(m => m.Name == "SelectTarget")).Select(Key).ToList();
        Check(choose.Contains("PreviewEffects.Retarget") && !choose.Contains("PreviewPlayer.Start") &&
            !choose.Contains("PreviewClock.Replay"), "Switching opponents must keep the animation position");
        Check(Calls(player.Methods.Single(m => m.Name == "Progress")).Select(Key).First() == "Presentation.get_Hidden",
            "Hidden transport skips all caption and slider updates");
        var shelf = mod.GetType("TrainingGround.MonsterShelf");
        var bind = Calls(shelf.Methods.Single(m => m.Name == "BindNativeRows")).Select(Key).ToList();
        Check(bind.Contains("MonsterShelf.AddSection") && bind.Contains("MonsterShelf.AddRow") &&
            !bind.Contains("Control.AddThemeFontSizeOverride") && !bind.Contains("Control.set_Scale"),
            "Attach to the book's native groups and rows without rescaling or overriding fonts");
        var arrangement = Calls(shelf.Methods.Single(m => m.Name == "Layout")).Select(Key).ToList();
        Check(arrangement.Contains("MonsterShelf.FilterPosition") && arrangement.Contains("MonsterShelf.LayoutTray") &&
            !arrangement.Any(k => k.StartsWith("Control.set_Offset", StringComparison.Ordinal)),
            "Keep the toolbar and tray independent of the stock sidebar's offsets");
        Check(!mod.GetTypes().Any(t => t.Name is "Favorites" or "ItemFavorites"), "Item favorites removed");
        foreach (var method in mod.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
        foreach (var i in method.Body.Instructions)
        {
            if (i.OpCode.Code is not (Code.Call or Code.Callvirt) || i.Operand is not MethodReference call) continue;
            Check(!guards.ContainsKey(Key(call)), $"Direct persistence call {Key(method)} -> {Key(call)}");
            if (Key(call) == "NGame.StartNewSingleplayerRun")
                Check(StartsWithoutSaving(i), $"Expected shouldSave: false in {Key(method)}");
        }
    }

    static void CheckItemCompendium(ModuleDefinition mod, ModuleDefinition game,
        List<(MethodDefinition Hook, MethodDefinition Target)> hooks)
    {
        var ui = mod.GetType("TrainingGround.ItemsUi");
        var picker = mod.GetType("TrainingGround.ItemCompendium");
        var visit = picker.NestedTypes.Single(t => t.Name == "Visit");
        MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        var entry = Calls(Method(ui, "Open")).Select(Key).ToList();
        Check(entry.Contains("Arena.get_Active") && entry.Contains("Arena.get_Ready") &&
            entry.Contains("ItemCompendium.Open"), "Only active training combat may open the item picker");
        var close = Calls(Method(ui, "Close")).Select(Key).ToHashSet();
        var busy = Calls(Method(ui, "get_Busy")).Select(Key).ToHashSet();
        foreach (string module in new[] { "ItemCompendium", "DeckEditing", "RelicMenu" })
        {
            Check(close.Contains(module + ".Close"), "Missing item cleanup for " + module);
            Check(busy.Contains(module + ".get_Busy"), "Missing shared edit lock for " + module);
        }
        Check(!ui.Methods.Any(m => m.Name == "Manage"), "Old item management screen still reachable");
        var input = mod.GetType("TrainingGround.InputHooks");
        var rightClick = Calls(Method(input, "HandleTrainingInput")).Select(Key).ToList();
        Check(rightClick.Contains("RelicMenu.RightClick") && rightClick.IndexOf("Arena.get_Active") >= 0 &&
            rightClick.IndexOf("Arena.get_Active") < rightClick.IndexOf("RelicMenu.RightClick") &&
            rightClick.IndexOf("RelicMenu.RightClick") < rightClick.IndexOf("ArenaInput.RightClick"),
            "Training relic interaction must be scoped and precede skin selection");
        var relic = mod.GetType("TrainingGround.RelicMenu");
        var allowed = Calls(Method(relic,"CanDiscard")).Select(Key).ToHashSet();
        Check(allowed.Contains("TrainingItems.get_CanEdit") && allowed.Contains("NRelicInventoryHolder.get_Inventory")
            && allowed.Contains("Player.get_Relics"), "Discard must validate the live player's inventory");
        var deck = mod.GetType("TrainingGround.DeckEditing");
        var deckVisit = deck.NestedTypes.Single(t=>t.Name=="Visit");
        Check(hooks.Any(h=>h.Hook.DeclaringType==deck && Key(h.Target)=="NDeckViewScreen.ShowScreen" && Has(h.Hook,Postfix)),
            "Native deck must mount its training controls on open");
        Check(hooks.Any(h=>h.Hook.DeclaringType==deck && Key(h.Target)=="NCardGrid.OnHolderPressed" && Has(h.Hook,Prefix))
            && !hooks.Any(h=>h.Hook.DeclaringType==deck && h.Target.Name=="OnHolderAltPressed"),
            "Deck editing must preserve alternate card inspection");
        var mount = Calls(Method(deck, "Opened")).Select(Key).ToHashSet();
        var gate = Calls(Method(deck, "Card")).Select(Key).ToHashSet();
        var topDeck = Calls(Method(deckVisit, "get_Top")).Select(Key).ToHashSet();
        Check(mount.Contains("Arena.get_Active") && mount.Contains("Arena.get_Player") &&
            gate.Contains("Arena.get_Active") && gate.Contains("Visit.get_Top") &&
            topDeck.Contains("TrainingItems.get_Current") && topDeck.Contains("NCapstoneContainer.get_CurrentCapstoneScreen"),
            "The deck screen must belong to this training player and combat");
        var captions = Method(deckVisit,"Mount").Body.Instructions.Select(i=>i.Operand as string).ToList();
        string[] actions = ["升级卡牌", "我已神话", "降级卡牌", "卡牌附魔", "复制卡牌", "删除卡牌", "重置卡组"];
        Check(captions.Where(c => actions.Contains(c)).SequenceEqual(actions), "Deck action order and labels");
        Check(Calls(Method(mod.GetType("TrainingGround.ArenaUi"), "HandleEscape")).Any(m => Key(m) == "DeckEditing.ClosePicker"),
            "Esc closes the enchantment picker before leaving deck edit mode");
        var edit = deckVisit.NestedTypes.Single(t => t.Name.StartsWith("<Edit>d__"));
        var editCalls = Calls(Method(edit, "MoveNext")).Select(Key).ToHashSet();
        foreach (var target in new[] { "TrainingItems.get_CanEdit", "TrainingItems.ChangeCard",
            "TrainingItems.UpgradeAll", "TrainingItems.CopyCard", "TrainingItems.ResetDeck",
            "DeckEnchantUi.Open", "TrainingItems.SetEnchantment" })
            Check(editCalls.Contains(target), "Missing guarded deck action " + target);

        var screens = Calls(Method(picker, "Open")).OfType<GenericInstanceMethod>()
            .Where(m => m.Name == "GetSubmenuType").Select(m => m.GenericArguments.Single().Name).ToHashSet();
        foreach (var name in new[] { "NCompendiumSubmenu", "NCardLibrary", "NRelicCollection", "NPotionLab" })
            Check(screens.Contains(name), "Missing native catalog screen " + name);
        var library = game.GetType("MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary.NCardLibrary");
        Check(library.Fields.Any(f => f.Name == "_cardPoolFilters" && !f.IsStatic &&
            f.FieldType is GenericInstanceType map && map.GenericArguments.Select(a => a.Name)
                .SequenceEqual(new[] { "CharacterModel", "NCardPoolFilter" })), "Card library character filter map");

        var guarded = hooks.Where(p => p.Hook.DeclaringType == picker).ToArray();
        foreach (var target in new[] { "NCardGrid.OnHolderPressed", "NCardLibraryGrid.GetCardVisibility",
                     "NRelicCollectionCategory.LoadRelics", "NRelicCollectionCategory.OnRelicEntryPressed",
                     "NPotionLabCategory.LoadPotions" })
            Check(guarded.Any(p => Key(p.Target) == target && Has(p.Hook, Prefix)), "Missing item hook " + target);
        foreach (var (hook, target) in guarded)
            Check(Calls(hook).Any(c => Key(c) == "Visit.Owns") && target.Name != "OnHolderAltPressed",
                "Catalog hook must check its own page and preserve alternate inspection " + Key(target));
        var scope = Calls(Method(visit, "Owns")).Select(Key).ToHashSet();
        var top = Calls(Method(visit, "get_Top")).Select(m => m.Name).ToHashSet();
        Check(scope.Contains("TrainingItems.get_Current") && scope.Contains("Visit.get_Top") &&
            scope.Contains("Node.IsAncestorOf") && top.Contains("get_CurrentCapstoneScreen") && top.Contains("Peek"),
            "Catalog edits must check the current combat, menu stack and control ancestry");
        Check(visit.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m =>
            Calls(m).Any(c => Key(c) == "Visit.Take") && Calls(m).Any(c => Key(c) == "Visit.Owns")),
            "Potion clicks must belong to the active training visit");
        var detach = Calls(Method(visit, "Detach")).Select(m => m.Name).ToHashSet();
        Check(detach.Contains("ExceptWith") && detach.Contains("remove_SubmenuClosed") &&
            detach.Contains("remove_Changed"), "Catalog must restore discovery and release callbacks");

        var items = mod.GetType("TrainingGround.TrainingItems");
        List<string> ItemCalls(string name) => Calls(Method(items.NestedTypes.Single(t =>
            t.Name.StartsWith("<" + name + ">d__")), "MoveNext")).Select(m => m.Name).ToList();
        var giveCalls = ItemCalls("AddCard");
        Check(ItemCalls("GiveCard").Contains("AddCard") && ItemCalls("CopyCard").Contains("AddCard")
            && ItemCalls("CopyCard").Contains("CloneCard"), "Copies and library grants use the same linked grant path");
        Check(!Method(items, "GiveCard").Parameters.Any(p => p.Name == "permanent") &&
            giveCalls.Contains("Add") && giveCalls.Contains("CloneCard") && giveCalls.Contains("set_DeckVersion") &&
            giveCalls.IndexOf("AddGeneratedCardToCombat") > giveCalls.IndexOf("set_DeckVersion"),
            "Cards must enter the deck and the current combat with a linked deck version");
        Console.WriteLine("Checked native item screens, training-only input and linked card grants");
    }

    static void CheckHudLayers(ModuleDefinition mod)
    {
        var ui = mod.GetType("TrainingGround.ArenaUi");
        var attach = Calls(ui.Methods.Single(m => m.Name == "Attach")).Select(Key).ToList();
        Check(attach.Contains("NGame.get_RootSceneContainer") && attach.Contains("Node.AddSibling"),
            "Persistent HUD must share the native game canvas below hover tips");
        var drawer = ui.Methods.Single(m => m.Name == "BuildDrawer");
        Check(Calls(drawer).Any(m => Key(m) == "ArenaUi.get_Hud") &&
            !Calls(drawer).Any(m => Key(m) == "ArenaUi.get_Root"),
            "Toolbar and bestiary must not be attached to the modal layer");
        Check(drawer.Body.Instructions.Count(i => i.Operand is string s && s == "工具栏") == 2,
            "Toolbar tab and panel title");
        Check(!drawer.Body.Instructions.Any(i => i.Operand is string s && s == "物品管理"),
            "Item management should be on the native deck screen and relic bar");
        foreach (var title in new[]{"怪物调整", "镜头特效", "训练预设"})
            Check(drawer.Body.Instructions.Any(i => i.Operand is string s && s == title), "Missing tool " + title);
        var stage = mod.GetType("TrainingGround.StageView");
        var release = Calls(stage.Methods.Single(m => m.Name == "ReleaseRoom")).Select(Key).ToList();
        Check(release.Contains("SceneTree.remove_NodeAdded") && release.Contains("SceneTree.remove_NodeRemoved") &&
            release.Contains("StageView.Recenter") && release.Contains("StageView.Restore"),
            "Camera and view filters must be reversible and detach their node listeners");
        Check(Calls(ui.Methods.Single(m => m.Name == "ActionButton")).Any(m => Key(m) == "TrainingTips.Attach") &&
            mod.GetType("TrainingGround.TrainingTips").Methods.Single(m => m.Name == "Tick").Body.Instructions
                .Any(i => i.Operand is string s && s == "res://scenes/ui/hover_tip.tscn"),
            "Training buttons use the native hover tip scene");
        var keys = mod.GetType("TrainingGround.CombatShortcuts").NestedTypes.Single(t => t.Name == "Controls");
        var mount = Calls(keys.Methods.Single(m => m.Name == ".ctor")).Select(Key).ToList();
        Check(mount.Contains("NCombatUi.get_CardPreviewContainer") && mount.Contains("Node.MoveChild") &&
            !mount.Contains("ArenaUi.get_Root"), "Resource and draw controls must draw below hand previews");
        Check(!keys.Methods.Where(m => m.HasBody).SelectMany(Calls).Any(m =>
            m.Name is "get_CardHolderContainer" or "get_HoverTipsContainer"),
            "Cards and hover tips must not reposition shortcuts");
        var render = Calls(keys.Methods.Single(m => m.Name == "Update")).Select(Key).ToHashSet();
        var input = Calls(keys.Methods.Single(m => m.Name == "CanClick")).Select(Key).ToHashSet();
        foreach (string guard in new[] { "Arena.get_Editing", "CombatManager.get_PlayerActionsDisabled",
                     "CombatManager.IsExecutingCardOrPotionEffect" })
            Check(input.Contains(guard) && !render.Contains(guard), "Transient action locks must gate input only: " + guard);
        Check(!Calls(ui.Methods.Single(m => m.Name == "Tick")).Any(m => Key(m) == "Arena.get_Editing"),
            "Transient actions should not dim the drawer");
        var arrows = mod.GetType("TrainingGround.ArenaInput").Methods.Single(m => m.Name == "Tick");
        Check(Calls(arrows).Count(m => Key(m) == "Arena.get_Editing") <= 1,
            "Keep the portrait and boss markers visible during HP changes");
        Console.WriteLine("Checked toolbar, shortcut stability and combat UI layers");
    }

    static void CheckMenuMusic(ModuleDefinition mod)
    {
        var arena = mod.GetType("TrainingGround.Arena");
        List<string> AsyncCalls(string name) => Calls(arena.NestedTypes
            .Single(t => t.Name.StartsWith("<" + name + ">d__"))
            .Methods.Single(m => m.Name == "MoveNext")).Select(Key).ToList();
        var start = AsyncCalls("Start");
        Check(start.IndexOf("Presets.ResolveMap") >= 0 &&
            start.IndexOf("Arena.set_LineupMap") > start.IndexOf("Presets.ResolveMap") &&
            start.IndexOf("Arena.set_LineupMap") < start.IndexOf("Arena.Fight"),
            "The default opening restores the selected opponent's source map before room creation");
        int stop = start.IndexOf("NAudioManager.StopMusic");
        Check(start.IndexOf("ArenaUi.Loading") >= 0 && stop > start.IndexOf("ArenaUi.Loading") &&
            stop < start.IndexOf("Arena.NewSession"), "stop the menu track only after entry succeeds and before the run starts");
        var audio = mod.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(Calls).Where(m => m.DeclaringType.Name is "NAudioManager" or "NRunMusicController")
            .Select(m => m.Name).Where(n => n != "get_Instance");
        Check(audio.SequenceEqual(new[] { "StopMusic" }), "do not stop combat tracks, restart music or change volume");
        Check(AsyncCalls("Exit").Contains("NGame.ReturnToMainMenu") &&
            AsyncCalls("LeaveAfterError").Contains("NGame.ReturnToMainMenu"), "restore music via native menu on exit or failure");
    }

    static void CheckAppearanceBridge(ModuleDefinition mod, string? path)
    {
        Check(!mod.AssemblyReferences.Any(a => a.Name == "Gurio.SkinChanger"),
            "TrainingGround must load independently of Skin Changer");
        var type = mod.GetType("TrainingGround.SkinBridge");
        var close = type.Methods.Single(m => m.Name == "CloseToBattle");
        var clear = type.Methods.Single(m => m.Name == "ClearBackdropIfIdle");
        var session = type.NestedTypes.Single(t => t.Name == "Session");
        var closeCalls = Calls(close).Select(Key).ToList();
        var clearCalls = Calls(clear).Select(Key).ToList();
        // The editor can restore an opaque backdrop during the game's Close().
        // Fail if any shortcut path bypasses the cleanup or clears it too early.
        Check(closeCalls.Contains("NCapstoneContainer.Close") &&
            closeCalls.IndexOf(Key(clear)) > closeCalls.IndexOf("NCapstoneContainer.Close") &&
            close.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Finally),
            "appearance back must clear the backdrop after the native close");
        Check(clearCalls.Contains("Arena.get_Active") && clearCalls.Contains("NCapstoneContainer.get_InUse") &&
            clearCalls.IndexOf("NCapstoneContainer.DisableBackstopInstantly") > clearCalls.IndexOf("NCapstoneContainer.get_InUse"),
            "backdrop cleanup must check whether another screen is open");
        Check(Calls(session.Methods.Single(m => m.Name == "EditorClosed")).Any(m => Key(m) == Key(clear)),
            "native close must handle the editor's backdrop");
        Check(!mod.GetTypes().Where(t => t == type || t.FullName.StartsWith(type.FullName + "/"))
            .SelectMany(t => t.Methods).Where(m => m != close && m.HasBody)
            .SelectMany(Calls).Any(m => Key(m) == "NCapstoneContainer.Close"),
            "shortcut bypasses backdrop cleanup");
        if (path == null) return;
        using var skin = ModuleDefinition.ReadModule(path);
        Check(skin.Assembly.Name.Name == "Gurio.SkinChanger", "Skin Changer assembly name");
        var appearance = mod.GetType("TrainingGround.MonsterAppearance");
        Check(Calls(type.Methods.Single(m => m.Name == "EnableCompatibility")).Any(c => Key(c) == "MonsterAppearance.Prepare") &&
            !Calls(type.Methods.Single(m => m.Name == "Open")).Any(c => Key(c) == "MonsterAppearance.Prepare"),
            "The native pause menu must work before the first training shortcut");
        var strings = type.Methods.Where(m => m.Name is "Open" or "EnableCompatibility")
            .Concat(appearance.Methods.Where(m => m.IsPrivate || m.Name is "Prepare" or "EnableChoices"))
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Where(i => i.OpCode.Code == Code.Ldstr)
            .Select(i => (string)i.Operand).ToHashSet();
        void Match(string target, string name, bool isStatic, string result, params string[] args)
        {
            target = "STS2SkinChanger." + target;
            Check(strings.Contains(target) && strings.Contains(name), "Unknown reflected target " + name);
            Check(skin.GetType(target)?.Methods.Any(m => m.Name == name && m.IsStatic == isStatic &&
                  m.ReturnType.FullName == result && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(args)) == true,
                  "Skin Changer entry no longer matches " + name);
        }
        const string creatureNode = "MegaCrit.Sts2.Core.Nodes.Combat.NCreature";
        const string creature = "MegaCrit.Sts2.Core.Entities.Creatures.Creature";
        const string binding = "STS2SkinChanger.Ui.CreatureAppearanceBinding";
        const string group = "STS2SkinChanger.Catalog.SkinGroup";
        const string transform = "STS2SkinChanger.Core.CharacterCombatTransform";
        Match("Ui.CharacterAppearancePauseMenu", "Open", true, "System.Void",
            "MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu");
        Match("Ui.CharacterAppearanceScreen", "SelectCreatureTarget", false, "System.Boolean",
            creatureNode, "Godot.Vector2");
        Match("Ui.CharacterAppearanceScreen", "PopulateSkinDropdown", false, "System.Void");
        Match("Ui.CharacterAppearanceScreen", "RequestSkinSelection", false, "System.Void", "System.String");
        Match("Ui.CharacterAppearanceScreen", "SyncTransformControls", false, "System.Void");
        Match("Ui.CharacterAppearanceScreen", "UpdateDragSurfaceCreature", false, "System.Void");
        Match("Ui.CharacterAppearanceScreen", "EndComparison", false, "System.Void");
        Match("Ui.CharacterAppearanceScreen", "SetStatus", false, "System.Void", "System.String", "System.Boolean");
        Match("Ui.SkinWorkshopEntry", "RefreshSelectionColor", true, "System.Void", "Godot.OptionButton");
        Match("Core.ModLocalization", "Get", true, "System.String", "STS2SkinChanger.Core.ModText");
        var editor = skin.GetType("STS2SkinChanger.Ui.CharacterAppearanceScreen");
        Check(editor.Fields.Any(f => f.Name == "_skinDropdown" && f.FieldType.FullName == "Godot.OptionButton") &&
              editor.Fields.Any(f => f.Name == "_targetCreature" && f.FieldType.FullName == creatureNode) &&
              editor.Fields.Any(f => f.Name == "_transformKey" && f.FieldType.FullName == "System.String") &&
              editor.Fields.Any(f => f.Name == "_group" && f.FieldType.FullName == group),
              "Skin Changer dropdown field bindings");
        Property("Ui.CreatureAppearanceBinding", "Group", group);
        Property("Catalog.SkinGroup", "Id", "System.String");
        Match("Ui.CharacterAppearanceRuntime", "TryGetCreatureAppearance", true, "System.Boolean", creatureNode, binding + "&");
        Check(!strings.Overlaps(new[] { "SetSelectedMonsterScale", "SetCharacterCombatTransform",
              "ApplySelection", "RequestSelection", "RefreshRunMonsterSelection" }),
              "Training appearance must not write shared monster settings or request a group refresh");
        Check(Calls(appearance.Methods.Single(m => m.Name == "Bind")).Any(c => c.Name == "GetInstanceId") &&
              Calls(appearance.Methods.Single(m => m.Name == "Current")).Any(c => Key(c) == "Arena.get_Active"),
              "Monster appearance needs per-body keys scoped to training");
        Match("Core.MultiplayerSkinSync", "ResolveCreatureVisualOwnership", true, "STS2SkinChanger.Core.CreatureVisualOwnership", creature);
        Match("Core.MultiplayerSkinSync", "ResolveRuntimeProvider", true, "System.String", "System.String", "System.String");
        Match("Core.ManagedSkinModLoader", "ResolveBehaviorProviderId", true, "System.String", "System.String");
        Match("Ui.CharacterAppearanceRuntime", "GetCreatureCombatTransform", true, transform, creatureNode, binding);
        Match("Ui.CharacterAppearanceRuntime", "SetCreatureCombatTransform", true, transform, creatureNode, transform, "System.Boolean");
        Match("Ui.CharacterAppearanceRuntime", "TryRebuildCreatureVisuals", true, "System.Boolean",
            creatureNode, "System.String&", "System.Boolean");
        Match("Core.MultiplayerSkinSync", "BeginCreatureSelectionScope", true, "System.IDisposable", creature);
        Match("Core.MultiplayerSkinSync", "BeginCompanionGroupSelectionOverride", true, "System.IDisposable",
            "System.String", "System.String");
        Match("Core.MultiplayerSkinSync", "GetSelectionForCreature", true, "System.String", creature, "System.String");
        Match("Core.SkinService", "NormalizeCharacterCombatTransform", true, transform, transform);
        Match("Core.BackgroundSkinService", "GetSelection", true, "System.String", "System.String");
        Match("Core.BackgroundSkinService", "SetSelection", true, "System.Boolean", "System.String", "System.String");
        Match("Core.BackgroundSkinService", "RefreshCurrentActIfNeeded", true, "System.Void", "System.String");
        Match("Core.BackgroundSkinService", "ApplyToResult", true, "System.Void",
            "MegaCrit.Sts2.Core.Models.EncounterModel", "MegaCrit.Sts2.Core.Models.ActModel",
            "MegaCrit.Sts2.Core.Random.Rng", "MegaCrit.Sts2.Core.Nodes.Rooms.NCombatBackground&");
        Match("Core.BackgroundSkinService", "ApplyToRoom", true, "System.Void",
            "MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom", "MegaCrit.Sts2.Core.Runs.IRunState");
        foreach (var method in type.Methods.Where(m => m.Name is "AllowEncounterSkin" or "AllowRoomSkin"))
        {
            var calls = Calls(method).Select(Key).ToList();
            Check(calls.Contains("Arena.get_Busy") && calls.Contains("BattleRules.UsesTrainingBackground"),
                "Skin background preference only deferred during automatic training room entry");
        }
        var skinReader = mod.GetType("TrainingGround.MonsterSkins");
        strings.UnionWith(skinReader.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Where(i => i.OpCode.Code == Code.Ldstr)
            .Select(i => (string)i.Operand));
        Match("Ui.ContextualSkinControls", "FindGroup", true, "STS2SkinChanger.Catalog.SkinGroup",
            "System.String", "System.String");
        void Property(string owner, string name, string result, bool isStatic = false)
        {
            var target = "STS2SkinChanger." + owner;
            Check(strings.Contains(target) && strings.Contains(name) && skin.GetType(target)?.Properties.Any(p =>
                p.Name == name && p.GetMethod?.IsStatic == isStatic && p.PropertyType.FullName == result) == true,
                "Appearance property no longer matches " + target + "." + name);
        }
        Property("Core.SkinService", "Catalog", "STS2SkinChanger.Catalog.SkinCatalog", true);
        Property("Catalog.SkinGroup", "Options", "System.Collections.Generic.List`1<STS2SkinChanger.Catalog.SkinOption>");
        Property("Catalog.SkinOption", "Id", "System.String");
        Property("Catalog.SkinOption", "Assets",
            "System.Collections.Generic.IReadOnlyDictionary`2<System.String,STS2SkinChanger.Catalog.ResourceAsset>");
        foreach (var flag in new[] { "IsRuntimeProvider", "IsBaselinePartOverride", "IsTextOnly",
            "IsCharacterIconOnly", "IsMerchantVariantFallback" })
            Property("Catalog.SkinOption", flag, "System.Boolean");
        Console.WriteLine("Checked optional appearance and background integration against " + skin.Assembly.Name.FullName);
    }

    static void CheckCounters(ModuleDefinition mod, string? baseLib, string? ritsuLib)
    {
        Check(!mod.AssemblyReferences.Any(a => a.Name == "BaseLib" || a.Name.StartsWith("STS2-RitsuLib")),
            "Optional resource libraries must not become load-time dependencies");
        var bridge = mod.GetType("TrainingGround.ExtraResource");
        var strings = bridge.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Where(i => i.OpCode.Code == Code.Ldstr).Select(i => (string)i.Operand).ToHashSet();
        void Counter(ModuleDefinition lib, string name, string owner, string data)
        {
            var node = lib.GetType(name);
            Check(strings.Contains(name) && node != null, "missing counter " + name);
            foreach (var key in new[] {owner, data})
                Check(strings.Contains(key) && node?.Fields.Any(f => !f.IsStatic && !f.IsPublic && f.Name == key) == true,
                    "counter binding " + key);
        }
        const string card = "MegaCrit.Sts2.Core.Models.CardModel";
        void Getter(ModuleDefinition lib, string type, string name, string result)
        {
            Check(lib.GetType(type)?.Properties.Any(p => p.Name == name && p.PropertyType.FullName == result &&
                p.GetMethod is { IsPublic: true, IsStatic: false, HasParameters: false }) == true,
                $"Missing public getter {type}.{name} returning {result}");
        }
        void Method(ModuleDefinition lib, string type, string name, bool isStatic, string result, params string[] parameters)
        {
            // The bridge looks these up by name. Added overloads can make reflection ambiguous.
            var matches = lib.GetType(type)?.Methods.Where(m => m.IsPublic && m.Name == name && m.IsStatic == isStatic).ToArray();
            Check(matches is [var method] && !method.HasGenericParameters && method.ReturnType.FullName == result &&
                method.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters) &&
                method.Parameters.All(p => !p.ParameterType.IsByReference || p.IsOut),
                $"Expected {result} {type}.{name}({string.Join(", ", parameters)})");
        }
        if (baseLib != null)
        {
            using var lib = ModuleDefinition.ReadModule(baseLib);
            Counter(lib, "BaseLib.BaseLibScenes.NAdditionalResourceDisplay", "_player", "_resource");
            var model = lib.GetType("BaseLib.Abstracts.CustomResource");
            Check(model.Properties.Any(p => p.Name == "Amount" && p.PropertyType.FullName == "System.Int32" &&
                p.GetMethod.IsPublic && p.SetMethod.IsPublic), "BaseLib amount");
            Check(model.Properties.Any(p => p.Name == "Owner") && model.Properties.Any(p => p.Name == "Id"),
                "BaseLib resource owner and ID");
            const string ns = "BaseLib.Abstracts.";
            Check(lib.GetType(ns + "CustomResourcePatches")?.Fields.Any(f => f.Name == "RegisteredResources" &&
                f.IsStatic && !f.IsPublic &&
                f.FieldType.FullName == "System.Collections.Generic.List`1<BaseLib.Abstracts.ResourceHandler>") == true,
                "BaseLib registered resource handlers");
            Getter(lib, ns + "ResourceHandler", "GetResource",
                "System.Func`2<MegaCrit.Sts2.Core.Entities.Players.PlayerCombatState,BaseLib.Abstracts.CustomResource>");
            Method(lib, ns + "CustomResources`1", "CanonicalCost", true, "System.Int32", card);
            Console.WriteLine("Checked optional BaseLib resource interface");
        }
        if (ritsuLib != null)
        {
            using var lib = ModuleDefinition.ReadModule(ritsuLib);
            const string ns = "STS2RitsuLib.Combat.SecondaryResources.";
            Counter(lib, ns + "NSecondaryResourceCounter", "_boundPlayer", "_definition");
            var definition = lib.GetType(ns + "SecondaryResourceDefinition");
            foreach (var name in new[] {"Id", "MinAmount", "HardMaxAmount", "ClampToMaxAmount"})
                Check(definition.Properties.Any(p => p.Name == name && p.GetMethod.IsPublic), "RitsuLib " + name);
            Getter(lib, ns + "SecondaryResourceDefinition", "Id", "System.String");
            Method(lib, ns + "ModSecondaryResourceRegistry", "GetDefinitionsSnapshot", true,
                ns + "SecondaryResourceDefinition[]");
            Method(lib, ns + "SecondaryResourceCardExtensions", "TryGetSecondaryCosts", true,
                "System.Boolean", card, ns + "SecondaryResourceCostSet&");
            Method(lib, ns + "SecondaryResourceCardExtensions", "TryGetSecondaryResourceUses", true,
                "System.Boolean", card, ns + "SecondaryResourcePlayUseSet&");
            Getter(lib, ns + "SecondaryResourceCostSet", "ResourceIds",
                "System.Collections.Generic.IReadOnlyList`1<System.String>");
            Method(lib, ns + "SecondaryResourcePlayUseSet", "Snapshot", false,
                $"System.Collections.Generic.IReadOnlyList`1<{ns}SecondaryResourcePlayUse>");
            Getter(lib, ns + "SecondaryResourcePlayUse", "ResourceId", "System.String");
            var cmd = lib.GetType(ns + "SecondaryResourceCmd");
            foreach (var name in new[] {"Get", "GetMax", "Set"})
            {
                var m = cmd.Methods.Single(i => i.Name == name && i.IsPublic && i.IsStatic);
                string[] expected = name == "Set" ? ["Player", "String", "Int32", "AbstractModel"] : ["Player", "String"];
                Check(m.Parameters.Select(i => i.ParameterType.Name).SequenceEqual(expected), "RitsuLib " + name);
                Check(m.ReturnType.FullName == (name == "Get" ? "System.Int32" : name == "GetMax" ?
                    "System.Nullable`1<System.Int32>" : "System.Threading.Tasks.Task`1<System.Int32>"), "RitsuLib result " + name);
            }
            Console.WriteLine("Checked optional RitsuLib resource interface");
        }
    }

    public static int Run(string dll, string manifest, string gameDll, string? skin, string? baseLib, string? ritsuLib)
    {
        using var resolver = new DefaultAssemblyResolver();
        var data = Path.GetDirectoryName(gameDll)!;
        resolver.AddSearchDirectory(data);
        var options = new ReaderParameters { AssemblyResolver = resolver };
        using var game = ModuleDefinition.ReadModule(gameDll, options);
        using var mod = ModuleDefinition.ReadModule(dll, options);
        Manifest(mod, manifest, Path.GetDirectoryName(data)!);
        CheckHudLayers(mod);
        CheckMenuMusic(mod);
        CheckAppearanceBridge(mod, skin);
        CheckCounters(mod, baseLib, ritsuLib);
        var hooks = new List<(MethodDefinition Hook, MethodDefinition Target)>();
        foreach (var type in mod.GetTypes())
        foreach (var hook in type.Methods)
        {
            bool prefix = Has(hook, Prefix), postfix = Has(hook, Postfix);
            if (!prefix && !postfix && !Has(hook, Patch)) continue;
            Check(Has(type, Patch), $"Missing class-level HarmonyPatch on {type.Name}");
            Check(prefix != postfix, $"Missing or ambiguous hook kind on {Key(hook)}");
            try
            {
                var original = Target(game, hook);
                hooks.Add((hook, original));
                Signature(hook, original, prefix);
                Console.WriteLine($"{Key(hook)} -> {original.FullName}");
            }
            catch (Exception e) { Check(false, $"{Key(hook)}: {e.Message}"); }
        }
        foreach (var (hook, target) in hooks.Where(p => Has(p.Hook, Postfix)))
        foreach (var state in hook.Parameters.Where(p => p.Name == "__state"))
            Check(hooks.Any(p => p.Target == target && p.Hook.DeclaringType == hook.DeclaringType &&
                Has(p.Hook, Prefix) && p.Hook.Parameters.Any(x => x.Name == "__state" &&
                    x.ParameterType.IsByReference && ValueTypeOf(x.ParameterType) == ValueTypeOf(state.ParameterType))),
                $"Unpaired __state in {Key(hook)}");
        Check(hooks.Any(p => p.Hook.DeclaringType.Name == "MainMenuEntry" &&
            Key(p.Target) == "NMainMenu._Ready"), "Missing main menu hook");
        var insert = mod.GetType("TrainingGround.MainMenuEntry").Methods.Single(m => m.Name == "AddEntry");
        var translate = insert.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .FirstOrDefault(m => m.Name.Contains("<AddEntry>g__Translate"))?.Resolve();
        Check(translate != null && translate.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "第零层") &&
            Calls(translate).Any(c => Key(c) == "Lang.Text") &&
            insert.Body.Instructions.Any(i => i.Operand is MethodReference call && Key(call) == "Node.MoveChild" &&
                i.Previous?.OpCode.Code == Code.Ldc_I4_0), "Floor Zero is first in the main menu");
        Isolation(mod, hooks);
        CheckItemCompendium(mod, game, hooks);
        Console.WriteLine($"Metadata only: {hooks.Count} hooks, {errors} errors.");
        return errors == 0 ? 0 : 1;
    }
}
