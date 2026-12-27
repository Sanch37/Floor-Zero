// Runs in a separate dotnet process. Does not start Godot, initialize the
// game, read any profiles or open a Steam session. Use only an in-memory fake
// ProgressSaveManager with no filesystem backend for initial equipment tests.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Dread;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Screens.Bestiary;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Validation;
using MegaCrit.Sts2.Core.Unlocks;
using Cards = MegaCrit.Sts2.Core.Models.Cards;
using Monsters = MegaCrit.Sts2.Core.Models.Monsters;
using BaseLib.Abstracts;
using STS2RitsuLib.Combat.SecondaryResources;
using UnplayableReason = MegaCrit.Sts2.Core.Entities.Cards.UnplayableReason;
using MoveState = MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState;

internal static partial class Program
{
    static int _checks;

    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string file = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
        try
        {
            var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(args[1]);
            if (args.Length > 2) ThingsChecks(mod, args[2]);
            else
            {
                Run(mod);
                BehaviorChecks(mod);
                FormationChecks(mod);
                MonsterToolsChecks(mod);
            }
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        Console.WriteLine($"Passed {_checks} isolated checks.");
        return 0;
    }

    static void Check(bool value, string description)
    {
        if (!value) throw new Exception(description);
        _checks++;
    }

    static T Blank<T>() where T: class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThingsChecks(Assembly mod, string path)
    {
        // Read the matching implementation from the optional local mod in
        // memory. No workshop files or extracted assets enter the package.
        var wrapper = Assembly.Load(File.ReadAllBytes(path));
        using var stream = wrapper.GetManifestResourceStream("STS2_Things.Implementations.v115.0.dll")
            ?? throw new InvalidDataException("Expected the STS2_Things 0.115 implementation");
        var things = AssemblyLoadContext.Default.LoadFromStream(stream);
        var arena = mod.GetType("TrainingGround.Arena", true)!;
        var rules = mod.GetType("TrainingGround.BattleRules", true)!;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        arena.GetField("_originalProgress",flags)!.SetValue(null,Blank<ProgressState>());
        new Harmony("local.TrainingGround.ThingsCheck").CreateClassProcessor(rules).Patch();
        var native = typeof(ModelDb).Assembly;
        var models = native.GetTypes().Concat(things.GetTypes()).Where(t => !t.IsAbstract &&
            !t.ContainsGenericParameters && (t.IsSubclassOf(typeof(MonsterModel)) ||
            t.IsSubclassOf(typeof(EncounterModel)) || t.IsSubclassOf(typeof(ActModel)) ||
            t.IsSubclassOf(typeof(RunModel)) || t.IsSubclassOf(typeof(DominionModel)))).ToArray();
        ModelDb.Init(models);
        var monsters = ((System.Collections.Generic.IEnumerable<MonsterModel>)rules.GetProperty("Monsters")!
            .GetValue(null)!).ToArray();
        var create = rules.GetMethod("CreateEncounter",flags)!;
        var group = rules.GetMethod("IsGroup")!;
        var thingsCount = monsters.Count(m => m.GetType().Assembly == things);
        Check(thingsCount >= 91 && monsters.Count(m=>m.GetType().Assembly==native) >= 108,
            "mixed catalog must include the expected native and THINGS monsters");
        foreach (string id in new[] { "THINGS_SUN_CELESTIAL", "THINGS_ABYSSAL_GLAND_TENTACLE" })
            Check(monsters.Any(m => m.Id.Entry == id), "logged missing opponent " + id);
        foreach (var m in monsters)
        {
            var fight = (EncounterModel)create.Invoke(null,[m,NullRunState.Instance])!;
            var lineup = fight.MonstersWithSlots;
            Check(lineup.Any(e => e.Item1.Id == m.Id) && lineup.All(e => e.Item1.IsMutable), $"opening includes {m.Id}");
            Check((bool)group.Invoke(null,[m])! == (lineup.Count>1), $"correct group label for {m.Id}");
            var slots = lineup.Select(e=>e.Item2).Where(s=>s!=null).ToArray();
            Check(slots.Length == slots.Distinct().Count() && (!fight.HasScene || fight.Slots.Count == 0 ||
                lineup.All(e => e.Item2 != null && fight.Slots.Contains(e.Item2))), $"valid formation slots for {m.Id}");
            if (m.Id.Entry == "THINGS_SUN_CELESTIAL")
                Check(lineup.Count==1 && lineup[0].Item2=="sun_boss", "sun starts in its own phase");
            if (m.Id.Entry == "THINGS_ABYSSAL_GLAND_TENTACLE")
                Check(lineup.Any(e=>e.Item1.Id.Entry=="THINGS_ABYSSAL_INKMAW"), "gland tentacle keeps its boss");
        }
        int grouped = monsters.Count(m => (bool)group.Invoke(null,[m])!);
        MonsterCatalogChecks(mod);
        FormationChecks(mod, true);
        Console.WriteLine($"Mixed catalog: {monsters.Length} successful openings, including {thingsCount} THINGS, {monsters.Length-grouped} solo, {grouped} grouped");
    }
    static void Set(object instance, string field, object value) =>
        instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static void TranslationChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var lang = mod.GetType("TrainingGround.Lang", true)!;
        var resolve = lang.GetMethod("Resolve", flags)!;
        foreach (var pair in new[] { ("zhs", "zhs"), ("zh-CN", "zhs"), ("zht", "zht"), ("zh-Hant", "zht"),
                                    ("eng", "eng"), ("jpn", "eng") })
            Check((string)resolve.Invoke(null, [pair.Item1])! == pair.Item2, "Locale " + pair.Item1);
        var texts = (System.Collections.Generic.Dictionary<string, (string Traditional, string English)>)
            lang.GetField("Catalog", flags)!.GetValue(null)!;
        Check(texts["第零层"] == ("第零層", "Floor Zero") && texts["外观"] == ("外觀", "Skins"),
            "Menu and bestiary captions");
        // Compare every argument, including its format specifier and repeated occurrences.
        static string[] Fields(string value) => value.Split('{').Skip(1)
            .Select(s => s.Split('}')[0]).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        foreach (var (source, row) in texts)
        {
            var fields = Fields(source);
            foreach (var translation in new[] { row.Traditional, row.English })
                Check(!string.IsNullOrWhiteSpace(translation) && fields.SequenceEqual(Fields(translation)),
                    "Translation placeholders in " + source);
        }
    }

    // Reuse one call site compiled before the first visit to Floor Zero.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool PreviewLethal(Creature hero) => hero.LoseHpInternal(60, dryRun: true).killed;

    static void CheckPatchStages(Assembly mod, Type rules)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var setup = mod.GetType("TrainingGround.PatchSetup", true)!;
        void Install(string method)
        {
            var install = setup.GetMethod(method, flags)!;
            install.Invoke(null, null);
            install.Invoke(null, null); // Reopening a dialog or training must be idempotent.
        }
        MethodInfo[] Installed() => Harmony.GetAllPatchedMethods().SelectMany(target =>
        {
            var patches = Harmony.GetPatchInfo(target)!;
            return patches.Prefixes.Concat(patches.Postfixes).Select(p => p.PatchMethod);
        }).Where(m => m.Module.Assembly == mod).ToArray();

        Install("EnsureMenu");
        Check(Installed() is [{ DeclaringType.Name: "MainMenuEntry" }], "only the menu entry runs at startup");
        Check(PreviewLethal(new Creature(Blank<Player>(), 50, 50)), "pre-training ordinary combat permits lethal hits");
        Install("EnsureInput");
        var ui = Installed();
        Check(ui.Length == 5 && ui.Distinct().Count() == 5 &&
            ui.All(m => m.DeclaringType!.Name is "MainMenuEntry" or "InputHooks"),
            "opening settings must not patch combat or saves");
        var menu = mod.GetType("TrainingGround.StartMenu", true)!;
        var editing = menu.GetField("_active", flags)!;
        var input = mod.GetType("TrainingGround.InputHooks", true)!;
        foreach (bool open in new[] { false, true, false })
        {
            editing.SetValue(null, open ? RuntimeHelpers.GetUninitializedObject(menu) : null);
            foreach (var key in new[] { "Keyboard", "Hotkeys", "Controller" })
                Check((bool)input.GetMethod(key, flags)!.Invoke(null, key == "Controller" ? [null] : null)! == !open,
                    key + " must be isolated only while editing");
        }
        // Simulate an incompatible game update after some guards have bound.
        // Rolling back a partial training install must preserve both UI stages.
        const string failedId = "TrainingGround.Tests.FailedInstall";
        Action<Harmony> fail = h =>
        {
            h.CreateClassProcessor(mod.GetType("TrainingGround.TrainingHooks", true)!).Patch();
            throw new InvalidOperationException(failedId);
        };
        try
        {
            setup.GetMethod("Install", flags)!.Invoke(null, [false, failedId, fail]);
            throw new Exception("failed installation was silently ignored");
        }
        catch (TargetInvocationException e) when (e.InnerException?.Message == failedId) { }
        Check(Installed().Length == ui.Length && ui.ToHashSet().SetEquals(Installed()),
            "rollback only removes patches belonging to the failed stage");
        Install("EnsureTraining");
        var expected = mod.GetTypes().SelectMany(t => t.GetMethods(flags | BindingFlags.Public))
            .Where(m => m.IsDefined(typeof(HarmonyPrefix)) || m.IsDefined(typeof(HarmonyPostfix))).ToHashSet();
        var loaded = Installed();
        Check(loaded.Length == expected.Count && expected.SetEquals(loaded), "each training and menu hook installed exactly once");
        Console.WriteLine($"Patch stages: 1 menu, {ui.Length} with input, {loaded.Length} with training");
        // A null room, creature or list would fail immediately if a normal
        // battle touched any of the scene or layout inputs before the guard.
        foreach (string name in new[] { "EnsureMarker", "MixedSlots", "MixedAutomatic", "FitSummon" })
        {
            var method = rules.GetMethod(name, flags)!;
            Check(method.Invoke(null, new object?[method.GetParameters().Length]) is null or true,
                name + " must bypass scene queries outside training");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(Assembly mod)
    {
        TranslationChecks(mod);
        PreviewClockChecks(mod);
        var arena = mod.GetType("TrainingGround.Arena", true)!;
        var hooks = mod.GetType("TrainingGround.TrainingHooks", true)!;
        var rules = mod.GetType("TrainingGround.BattleRules", true)!;
        var active = arena.GetField("_originalProgress", BindingFlags.NonPublic | BindingFlags.Static)!;
        var owner = arena.GetField("_owner", BindingFlags.NonPublic | BindingFlags.Static)!;
        CheckPatchStages(mod, rules);

        var player = Blank<Player>();
        var fight = Blank<CombatState>();
        var hero = new Creature(player, 50, 50) { CombatState = fight };
        Set(player, "<Creature>k__BackingField", hero);
        owner.SetValue(null, player);
        var enemy = Blank<Creature>();
        Set(enemy, "<Side>k__BackingField", CombatSide.Enemy);
        Set(enemy, "_currentHp", 50);
        Set(enemy, "_maxHp", 50);
        enemy.CombatState = fight;
        var other = new Creature(player, 50, 50) { CombatState = Blank<CombatState>() };
        var ally = new Creature(player, 50, 50) { CombatState = fight };

        void Guards(bool inArena)
        {
            foreach (var name in new[] { "Delete", "DeleteMulti", "Progress", "History", "Replay" })
                Check((bool)hooks.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)! == !inArena, name);
            Check((bool)hooks.GetMethod("Achievement", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [null])! == !inArena,
                "Achievement guard without a local player");
            foreach (var name in new[] { "RequestSave", "RoomSave", "RunSave" })
            {
                object?[] parameters = name == "RunSave" ? [null] : [null, null];
                var allow = (bool)hooks.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, parameters)!;
                Check(allow == !inArena && (inArena ? parameters[0] is Task { IsCompletedSuccessfully: true } : parameters[0] == null), name);
            }
        }
        Guards(false);
        PlaybackChecks(mod, false);
        active.SetValue(null, Blank<ProgressState>());
        Guards(true);
        Check(!PreviewLethal(hero), "training lock works after ordinary combat has already run");
        PlaybackChecks(mod, true);
        Exercise(hero, enemy, other, ally, rules);
        Catalog(rules);
        MonsterCatalogChecks(rules.Assembly);
        MonsterShelfChecks(rules.Assembly);
        DifficultyChecks(arena);
        ToolInput(mod);
        HudLayout(mod);
        StartingEquipment(arena);
        var original = active.GetValue(null);
        var mock = SaveManager.Instance;
        // If any storage prefix were missing, these would run into the fake's
        // deliberately absent storage backend instead of touching any files.
        Check(mock.SaveRun(null).IsCompletedSuccessfully, "save request intercepted");
        mock.SaveProgressFile();
        var runSaves = Blank<RunSaveManager>();
        runSaves.DeleteCurrentRun();
        runSaves.DeleteCurrentMultiplayerRun();
        Check(runSaves.SaveRun(null).IsCompletedSuccessfully, "room save intercepted");
        Check(runSaves.SaveRun(null!, false).IsCompletedSuccessfully, "serialized save intercepted");
        arena.GetMethod("Release", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        Check(active.GetValue(null) == null && ReferenceEquals(original, mock.Progress), "normal progress restored");
        Check(owner.GetValue(null) == null, "training owner cleared");
        Guards(false);
        Ordinary(hero, enemy);
        TrainingResultChecks(mod);
    }

    static void PreviewClockChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = mod.GetType("TrainingGround.PreviewClock", true)!;
        var clock = type.GetConstructor(flags, null, [typeof(double)], null)!.Invoke([2d]);
        T Get<T>(string name) => (T)type.GetProperty(name, flags)!.GetValue(clock)!;
        void SetOption(string name, object value) => type.GetProperty(name, flags)!.SetValue(clock, value);
        void Call(string name, params object[] args) => type.GetMethod(name, flags)!.Invoke(clock, args);
        void Expect(double seconds, bool playing, string scenario) =>
            Check(Math.Abs(Get<double>("Position") - seconds) < 1e-9 && Get<bool>("Playing") == playing,
                "preview clock " + scenario);

        Check(Get<double>("Duration") == 2d && Get<double>("Rate") == 0.5 && !Get<bool>("Loop"),
            "preview clock defaults");
        Expect(0, true, "starts playing");
        Call("Advance", 0.5);
        Expect(0.25, true, "half speed");
        Call("Advance", -1d);
        Expect(0.25, true, "ignores negative elapsed time");
        foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Call("Advance", invalid);
            Expect(0.25, true, $"ignores invalid elapsed time {invalid}");
            Call("Seek", invalid);
            Expect(0.25, true, $"ignores invalid seek {invalid} without pausing");
        }

        Call("Toggle");
        Call("Advance", 1d);
        Expect(0.25, false, "paused time stays fixed");
        SetOption("Rate", 2d);
        Call("Toggle");
        Call("Advance", 0.25);
        Expect(0.75, true, "resumes at selected speed");
        Call("Seek", 1.25);
        Expect(1.25, false, "absolute seek pauses");
        Call("Toggle");
        Call("Step", 1);
        Expect(1.25 + 1d / 60, false, "forward frame ignores speed and pauses");
        Call("Toggle");
        Call("Step", -1);
        Expect(1.25, false, "backward frame pauses");
        Call("Seek", -1d);
        Expect(0, false, "seek clamps to start");
        Call("Toggle");
        Call("Seek", 5d);
        Expect(2, false, "seek clamps to end");
        Check(!Get<bool>("FinishedNaturally"), "manual end pose stays visible for inspection");
        Call("Toggle");
        Expect(0, true, "toggle at end restarts");
        Call("Advance", 1d);
        Expect(2, false, "pauses at exact end");
        Check(Get<bool>("FinishedNaturally"), "natural completion can return a death preview to idle");
        Call("Replay");
        Check(!Get<bool>("FinishedNaturally"), "replay cancels a pending return to idle");
        Call("Advance", 1.5);
        Expect(2, false, "clamps elapsed time past end");
        Check(Get<bool>("FinishedNaturally"), "skipping past the last frame still completes a death preview");
        Call("Step", -1);
        Check(!Get<bool>("FinishedNaturally"), "frame stepping cancels a pending return to idle");
        Call("Seek", 0.5);
        Call("Replay");
        Expect(0, true, "replay starts from zero");
        SetOption("Loop", true);
        SetOption("Rate", 2d);
        Call("Advance", 3.125);
        Expect(0.25, true, "loop preserves remainder across multiple cycles");
        Call("Advance", 0.875);
        Expect(0, true, "loop wraps at exact end");
        Check(!Get<bool>("FinishedNaturally"), "loop boundary is not a natural completion");
        Call("Seek", 2d);
        Call("Advance", .5);
        Expect(2, false, "loop stays paused at a manually selected end pose");
        Call("Step", -1);
        Expect(2d-1d/60, false, "step out of final pose");
        Call("Step", 1);
        Call("Step", 1);
        Expect(2, false, "step right cannot wrap while paused");
        Call("Seek", 0d);
        Call("Step", -1);
        Expect(0, false, "step left cannot wrap while paused");

        // Only elapsed playback is audible. Crossing an exact boundary
        // belongs to one window, including frame zero of the next loop.
        Func<double, bool> Advance(double seconds)
        {
            var window = type.GetMethod("Advance", flags)!.Invoke(clock, [seconds])!;
            var crossed = window.GetType().GetMethod("Crossed", flags)!;
            return cue => (bool)crossed.Invoke(window, [cue])!;
        }
        SetOption("Rate", 1d);
        Call("Replay");
        var opening = Advance(.15);
        Check(opening(0) && opening(.15) && !opening(.30) && !opening(-1), "preview first frame and hit cues");
        var follow = Advance(.15);
        Check(!follow(0) && !follow(.15) && follow(.30), "no repeated cue on an exact frame");
        Call("Toggle");
        Check(!Advance(1)(.30), "no sound while paused");
        Call("Seek", .8);
        Check(!Advance(.8)(.15), "scrubbing does not play impact");
        Call("Toggle");
        Check(!Advance(.2)(.15), "resume does not emit skipped cues");
        var wrap = Advance(1);
        Check(wrap(0) && wrap(1.95) && !wrap(.15), "loop fires late hit and next start");
        var nextHit = Advance(.2);
        Check(!nextHit(0) && nextHit(.15), "no duplicate after exact loop wrap");
        Call("Seek", 1.9);
        Call("Toggle");
        var overshoot = Advance(.4);
        Check(overshoot(0) && overshoot(.15) && !overshoot(.6), "loop overshoot preserves impact timing");
        SetOption("Loop", false);
        Call("Seek", 1.9);
        Call("Toggle");
        var end = Advance(.4);
        Check(!end(0) && end(2) && !end(2.1) && !Advance(.5)(2), "finite playback ends once");

        foreach (var rate in new[] { .1, .25, .5, 1d, 2d })
        {
            SetOption("Rate", rate);
            Call("Replay");
            Check(!Advance(.49 / rate)(.5), $"windup silent at {rate}x");
            Check(Advance(.02 / rate)(.5), $"start marker at {rate}x");
            Call("Toggle");
            Check(!Advance(2 / rate)(1.18), $"pause before impact at {rate}x");
            Call("Toggle");
            Check(!Advance(.66 / rate)(1.18) && Advance(.02 / rate)(1.18), $"impact marker at {rate}x");
            Call("Seek", 1.3);
            Call("Toggle");
            Check(!Advance(.02 / rate)(1.18), $"no retroactive impact at {rate}x");
            Call("Replay");
            int firstHit = 0, secondHit = 0;
            for (int tick = 0; tick < 1300 && Get<bool>("Playing"); tick++)
            {
                var frame = Advance(1d / 60);
                if (frame(1.7663038969)) firstHit++;
                if (frame(1.8663039207)) secondHit++;
            }
            Check(firstHit == 1 && secondHit == 1, $"two distinct Rayleigh attack cues at {rate}x");
        }
        const BindingFlags nonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;
        var timing = mod.GetType("TrainingGround.PreviewTiming", true)!;

        // Exercise the same two intervals consumed by PreviewEffects, including
        // a frame that crosses both hits of a double strike and a loop boundary.
        object Window(double seconds) => type.GetMethod("Advance", flags)!.Invoke(clock, [seconds])!;
        object Slice(object window, string name) => window.GetType().GetProperty(name, flags)!.GetValue(window)!;
        int Hits(object segment, double hit, double second = -1)
        {
            var cues = Activator.CreateInstance(timing, 0d, hit, second, true)!;
            return (int)segment.GetType().GetMethod("Impacts", flags)!.Invoke(segment, [cues])!;
        }
        SetOption("Loop", true);
        SetOption("Rate", 2d);
        Call("Seek", 1.94);
        Call("Toggle");
        var crossing = Window(.04);
        var tail = Slice(crossing, "Tail");
        var head = Slice(crossing, "Head");
        Check(Hits(tail, 1.95) == 1 && Hits(head, 1.95) == 0 && Hits(head, 0) == 1,
            "an impact just before wrap and the next opening both play at 2x");
        Check(Hits(tail, 1.94, 1.99) == 1 && Hits(head, .005, .015) == 2,
            "exclusive start and two distinct impacts in one rendered frame");
        Check(Hits(Slice(Window(.01), "Head"), 0, .015) == 0, "no repeated impacts after wrap");
        Call("Seek", 1.5);
        Call("Toggle");
        var boundary = Window(.25);
        Check(Hits(Slice(boundary, "Tail"), 2) == 1 && Hits(Slice(boundary, "Head"), 0) == 1,
            "exact loop end includes the terminal hit and next frame zero");
        Call("Seek", .8);
        var scrub = Window(.2);
        Check(Hits(Slice(scrub, "Tail"), 0) == 0 && Hits(Slice(scrub, "Head"), .8) == 0,
            "scrubbing cannot trigger a previous or current impact");

        double Factor(double combat) => (double)type.GetMethod("EffectFactor", flags)!.Invoke(clock, [combat])!;
        Check(Get<bool>("Paused") && Factor(.25) == 0, "manual seek freezes particles");
        Call("Toggle");
        foreach (var combat in new[] { .25, .5, 1d, 2d })
            foreach (var rate in new[] { .1, .25, .5, 1d, 2d })
            {
                SetOption("Rate", rate);
                Check(Math.Abs(1.5 * Factor(combat) * combat - 1.5 * rate) < 1e-9,
                    $"authored particle speed follows preview {rate}x regardless of combat {combat}x");
            }
        Check(Factor(0) == 0 && Factor(double.NaN) == 0 && Factor(double.PositiveInfinity) == 0,
            "no invalid speed during hit stop or teardown");
        Call("Toggle");
        Check(Factor(2d) == 0, "paused particles stay frozen when combat speed changes");
        SetOption("Loop", false);
        Call("Toggle");
        Call("Advance", 2d);
        Check(Get<bool>("FinishedNaturally") && !Get<bool>("Paused") && Factor(.5) == 4,
            "natural completion lets the last sound and particles decay at the preview rate");
        Check(!Advance(.125)(2) && Get<double>("EffectPosition") == 2.25 && Get<double>("Position") == 2,
            "late flash finishes over the final pose without replaying a cue");
        Call("Seek", 2d);
        Call("Advance", .1);
        Check(Get<double>("EffectPosition") == 2, "manual end pose freezes the effect at the selected frame");
        Call("Replay");
        Check(Get<double>("EffectPosition") == 0, "replay clears the previous effect tail");

        var sparks = mod.GetType("TrainingGround.PreviewSparkTime", true)!;
        bool SparkAt(double seconds, double cue, double lifetime = 1) =>
            (bool)sparks.GetMethod("Active", nonPublicStatic)!.Invoke(null, [seconds, cue, lifetime])!;
        (bool Restart, float ProcessTime) Scrub(double previous, double next, int fps = 30) =>
            ((bool, float))sparks.GetMethod("Seek", nonPublicStatic)!.Invoke(null, [previous, next, fps])!;
        Check(!SparkAt(.29, .30) && SparkAt(.30, .30) && SparkAt(1.29, .30) && !SparkAt(1.30, .30),
            "seek reconstructs a spark only from the impact through its lifetime");
        Check(!SparkAt(.1, -1) && SparkAt(.6, .3) && SparkAt(.6, .55)
            && !SparkAt(1.35, .3) && SparkAt(1.35, .55),
            "double strike sparks have separate lifetimes and absent markers stay silent");
        var original = Scrub(double.NaN, .2);
        var forward = Scrub(.2, .25);
        var rewind = Scrub(.25, .2);
        Check(original.Restart && original.ProcessTime > 0 && original == rewind,
            "a backwards seek restarts the same particle simulation at its absolute age");
        Check(!forward.Restart && forward.ProcessTime > 0 && forward.ProcessTime < original.ProcessTime,
            "a forward step advances only the missing particle ticks");
        Check(Scrub(.2, .2) == (false, 0f) && Scrub(.2, .6 - .4) == (false, 0f) && Scrub(.19, .20) == (false, 0f),
            "stationary, rounding-equivalent and same-frame seeks require no simulation");
        Check(Scrub(double.NaN, 0).ProcessTime > 0 && Scrub(.2, .25, 0) == forward
            && Scrub(.2, .2 + 1d / 60, 60).ProcessTime > 0,
            "exact impact, native fallback FPS and frame-by-frame simulation");
        Call("Seek", .4);
        Check(!Advance(.2)(.3) && SparkAt(Get<double>("EffectPosition"), .3), "silent seek into a hit");
        Call("Step", -1);
        Check(!Advance(.2)(.3) && SparkAt(Get<double>("EffectPosition"), .3), "single step preserves the hit silently");
        Call("Toggle");
        Check(!Advance(.02)(.3), "resuming inside the spark does not fire the hit twice");

        // Work only on detached, memory-only settings. Never access user:// here.
        var prefs = mod.GetType("TrainingGround.TrainingPreferences", true)!;
        var optionsField = prefs.GetField("_options", nonPublicStatic)!;
        var originalOptions = optionsField.GetValue(null);
        var speed = prefs.GetProperty("PreviewRate", nonPublicStatic)!;
        var sound = prefs.GetProperty("PreviewSound", nonPublicStatic)!;
        var visuals = prefs.GetProperty("PreviewVisuals", nonPublicStatic)!;
        try
        {
            optionsField.SetValue(null, Activator.CreateInstance(optionsField.FieldType, nonPublic: true));
            Check(!(bool)prefs.GetProperty("Enabled", nonPublicStatic)!.GetValue(null)!, "preview test uses no disk persistence");
            speed.SetValue(null, 2d);
            sound.SetValue(null, false);
            visuals.SetValue(null, false);
            Check((double)speed.GetValue(null)! == 2 && !(bool)sound.GetValue(null)! && !(bool)visuals.GetValue(null)!,
                "preview choices survive closing the panel when settings memory is off");
            optionsField.SetValue(null, Activator.CreateInstance(optionsField.FieldType, nonPublic: true));
            Check((double)speed.GetValue(null)! == .5 && (bool)sound.GetValue(null)! && (bool)visuals.GetValue(null)!,
                "a fresh session restores the default preview choices");
        }
        finally { optionsField.SetValue(null, originalOptions); }

        object Delay(double delay, double duration, int count) =>
            timing.GetMethod("ForHits", nonPublicStatic)!.Invoke(null, [delay, duration, count])!;
        var late = Delay(1.0, 1.2, 2);
        Check((double)timing.GetProperty("Impact")!.GetValue(late)! == 1.0 &&
            (double)timing.GetProperty("Second")!.GetValue(late)! == -1, "late valid impact is not clipped or repeated earlier");
        var shortClip = Delay(.6, .2, 1);
        Check((bool)timing.GetMethod("Fits", flags)!.Invoke(shortClip, [.2])!, "shorter replacement clip gets a valid cue");
        var monsterTiming = mod.GetType("TrainingGround.MonsterPreviewTiming", true)!
            .GetMethod("Impact", nonPublicStatic)!;
        double? Hit(MonsterModel model, string clip) => (double?)monsterTiming.Invoke(null, [model, clip]);
        Check(Hit(Blank<Monsters.Nibbit>(), "attack") == .15 &&
            Hit(Blank<Monsters.BruteRubyRaider>(), "attack") == .60 &&
            Hit(Blank<Monsters.FuzzyWurmCrawler>(), "attack") == 1, "monster windups vary by model");
        Check(Hit(Blank<Monsters.InfestedPrism>(), "attack") == .1 &&
            Hit(Blank<Monsters.InfestedPrism>(), "attack_block") == .25, "same monster, different clip times");
        Check(Hit(Blank<Monsters.SoulNexus>(), "attack") == null &&
            Hit(Blank<Monsters.Nibbit>(), "1/attack2") == null, "ambiguous or renamed moves use fallback timing");

        var countMethod = monsterTiming.DeclaringType!.GetMethod("HitCount", nonPublicStatic)!;
        int Strikes(MonsterModel? model, string clip) => (int)countMethod.Invoke(null, [model, clip])!;
        Check(Strikes(Blank<Monsters.FakeMerchantMonster>(), "attack_multi") == 8 &&
              Strikes(Blank<Monsters.Seapunk>(), "attack_multi") == 4 &&
              Strikes(Blank<Monsters.InfestedPrism>(), "attack_double") == 3 &&
              Strikes(Blank<Monsters.HauntedShip>(), "attack_triple") == 3, "per-monster multi-hit overrides");
        Check(Strikes(null, "phase/Triple-Attack") == 3 && Strikes(null, "attack_double") == 2 &&
            Strikes(null, "attack_2") == 1 && Strikes(null, "idle") == 1, "clip counts exclude numbered variants");
        Check(Strikes(null, "attack_x5") == 5 && Strikes(null, "slash_6hits") == 6 &&
            Strikes(null, "hit_multi") == 1, "explicit clip counts do not turn hurt poses into strikes");
        var growing = Blank<Monsters.TestSubject>();
        typeof(Monsters.TestSubject).GetField("_extraMultiClawCount", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(growing, 2);
        Check(Strikes(growing, "attack_double2") == 5 && Strikes(growing, "attack_double3") == 3,
            "growing claw count is per combatant and final phase uses the fixed move");
        int WindowHits(object segment, object cues) =>
            (int)segment.GetType().GetMethod("Impacts", flags)!.Invoke(segment, [cues])!;
        foreach (int count in new[] { 3, 4, 8 })
        {
            var cues = Delay(.15, 2, count);
            foreach (double rate in new[] { .1, .25, .5, 1d, 2d })
            {
                SetOption("Loop", false);
                SetOption("Rate", rate);
                Call("Replay");
                int once = 0;
                for (int i = 0; i < 360 && Get<bool>("Playing"); i++)
                    once += WindowHits(Window(.077), cues);
                Check(once == count, $"{count} hits exactly once at {rate}x");
                Call("Seek", .45);
                Call("Step", 1);
                Check(WindowHits(Window(.9), cues) == 0, "scrubbing and single steps are silent");
                Call("Toggle");
                Check(WindowHits(Window(2 / rate), cues) == count - 2, "resume does not repeat previous hits");
                SetOption("Loop", true);
                Call("Replay");
                var wrapped = Window(2.21 / rate);
                Check(WindowHits(Slice(wrapped, "Tail"), cues) == count &&
                    WindowHits(Slice(wrapped, "Head"), cues) == 1, "loop tail and head account for every hit");
            }
            var compressed = Delay(.3, .22, count);
            Check((bool)timing.GetMethod("Fits", flags)!.Invoke(compressed, [.22])! &&
                (int)timing.GetProperty("Count", flags)!.GetValue(compressed)! == count, "short clip keeps its hits");
            double elapsed = (double)timing.GetMethod("Elapsed", flags)!.Invoke(cues, [.56])!;
            Check(Math.Abs(elapsed - .01) < 1e-6, "scrub before/after third strike samples its flash");
        }
        var cycle = mod.GetType("TrainingGround.Behaviors", true)!.GetMethod("NextTargetIndex", nonPublicStatic)!;
        int Pick(int current, int direction, Func<int,bool> live) =>
            (int)cycle.Invoke(null, [4, current, direction, live])!;
        Check(Pick(0, 1, _ => true) == 1 && Pick(0, -1, _ => true) == 3 &&
            Pick(3, 1, i => i == 2) == 2 && Pick(0, 1, _ => false) == -1,
            "cycle by instance, wrap both ways, and skip unavailable opponents");

        var scheduleType = mod.GetType("TrainingGround.FrameSchedule", true)!;
        var frames = scheduleType.GetConstructor(flags, null, [typeof(double[])], null)!
            .Invoke([new double[] { .125, .5, .25 }]);
        int Index(double time) => (int)scheduleType.GetMethod("Index",flags)!.Invoke(frames,[time])!;
        double Step(double time, int dir) => (double)scheduleType.GetMethod("Step",flags)!.Invoke(frames,[time,dir])!;
        float Progress(int i, double time) => (float)scheduleType.GetMethod("Progress",flags)!.Invoke(frames,[i,time])!;
        Check((double)scheduleType.GetProperty("Duration",flags)!.GetValue(frames)! == .875, "sum variable frame times");
        Check(Index(0)==0 && Index(.125)==1 && Index(.625)==2 && Index(.875)==2, "frame selection and final pose");
        Check(Progress(1,.375)==.5f && Progress(2,.875)==1f, "seek within variable duration frame");
        Check(Step(.33,1)==.625 && Step(.33,-1)==0 && Step(.875,-1)==.125, "step variable length frames");
        Check(Step(0,-1)==0 && Step(.875,1)==.875, "step clamps at both boundaries");
        var preview = mod.GetType("TrainingGround.Behaviors", true)!;
        var statics = BindingFlags.NonPublic|BindingFlags.Static;
        Check(!(bool)preview.GetProperty("Previewing",statics)!.GetValue(null)!, "no preview before launch");
        preview.GetMethod("TickPreview",statics)!.Invoke(null,null);
        preview.GetMethod("EndPreview",statics)!.Invoke(null,null);
        Check(!(bool)preview.GetProperty("Previewing",statics)!.GetValue(null)!, "cleanup is safe without a live model");
    }

    static void PlaybackChecks(Assembly mod, bool active)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var presentation = mod.GetType("TrainingGround.Presentation")!;
        void Field(string name, object value) => presentation.GetField(name, flags)!.SetValue(null, value);
        float Hit(float input)
        {
            object[] args = {input};
            presentation.GetMethod("HitStop", flags)!.Invoke(null, args);
            return (float)args[0];
        }
        try
        {
            Field("_scaled", true);
            foreach (var rate in new float[]{.25f,.5f,1f,2f})
            {
                Field("_rate", rate);
                Check(Hit(.25f)==(active ? .25f*rate : .25f), "native hit stop combines with training speed only");
                Check(Hit(1f)==(active ? rate : 1f), "restoring hit stop respects speed");
            }
            Field("_paused", true);
            Check(Hit(1f)==(active ? 0f : 1f), "native time reset cannot end training pause");
        }
        finally { Field("_paused", false); Field("_rate", 1f); Field("_scaled", false); Field("_nativeHit", 1f); }
    }

    static void HudLayout(Assembly mod)
    {
        var hud = mod.GetType("TrainingGround.CombatShortcuts", true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var hp = hud.GetMethod("HealthColumn", flags)!;
        var column = hud.GetMethod("Column", flags)!;
        Godot.Rect2 Health(Godot.Rect2 life, Godot.Rect2 money) =>
            (Godot.Rect2)hp.Invoke(null, new object[] {life, money})!;
        Godot.Rect2 Keys(Godot.Rect2 counter, float s, bool right) =>
            (Godot.Rect2)column.Invoke(null, new object[] {counter, s, right, 0f})!;
        foreach (float zoom in new[] { .8f, 1f, 1.25f })
        {
            var life = new Godot.Rect2(170 * zoom, 0, 155 * zoom, 80 * zoom);
            var money = new Godot.Rect2(349 * zoom, 0, 90 * zoom, 80 * zoom);
            var keys = Health(life, money);
            Check(keys.HasArea() && !keys.Intersects(life) && !keys.Intersects(money) &&
                keys.Position.Y > 0 && keys.End.Y < life.End.Y, "top bar health controls fit at " + zoom);
        }
        Check(!Health(default, default).HasArea(), "do not float controls over a missing bar");
        var orb = new Godot.Rect2(100, 806, 128, 128);
        var star = new Godot.Rect2(64, 868, 102, 102);
        var energy = Keys(orb, .93f, true);
        var stars = Keys(star, .8f, false);
        Check(energy.Position.X > orb.End.X && energy.Size.Y > energy.Size.X * 3, "three controls right of energy");
        Check(stars.Position.X > 0 && stars.End.X < star.Position.X && !stars.Intersects(energy),
            "stars have an independent column");
        var drawKeys = hud.GetMethod("DrawKeys", flags)!;
        var find = hud.GetMethod("FindDrawColumn", flags)!;
        var controls = hud.GetNestedType("Controls", BindingFlags.NonPublic)!;
        Godot.Vector2[] Stroke(string name) => (Godot.Vector2[])controls.GetField(name, flags)!.GetValue(null)!;
        var outline = Stroke("TopOutline");
        var lip = Stroke("TopRim");
        var spindle = Stroke("TopSpindle");
        Godot.Vector2 DesignPoint(float x, float y) =>
            new Godot.Vector2(x, y).Rotated(Godot.Mathf.DegToRad(-36)) * .5f;
        Check(spindle[0].DistanceTo(spindle[^1]) < .05f && spindle.Any(v => v.DistanceTo(DesignPoint(0, -38)) < .5f),
            "Top B has a closed spindle tilted toward the upper left");
        Check(outline[0].DistanceTo(DesignPoint(-15, -9.5f)) < .5f && outline[^1].DistanceTo(DesignPoint(15, -9.5f)) < .5f &&
            spindle.All(v => v.DistanceTo(outline[0]) > 2.2f && v.DistanceTo(outline[^1]) > 2.2f),
            "Top B leaves a visible gap on each side of the spindle");
        Check(lip[0].DistanceTo(DesignPoint(-34.3f, 3)) < .5f && lip[^1].DistanceTo(DesignPoint(34.3f, 3)) < .5f &&
            lip.Any(v => v.Rotated(Godot.Mathf.DegToRad(36)).Y > 4.5f), "Top B lower rim slopes up to the right");
        var ink = outline.Concat(lip).Concat(spindle).ToArray();
        Check(Math.Abs(ink.Max(v => v.X) - ink.Min(v => v.X) - 30) < 1 &&
            Math.Abs(ink.Max(v => v.Y) - ink.Min(v => v.Y) - 30) < 1 &&
            ink.All(v => Math.Abs(v.X) < 16.5f && Math.Abs(v.Y) < 16.5f), "Top B centered at 30 pixels");
        foreach (float scale in new[] { .75f, .93f, 1f, 1.4f })
        {
            var viewport = new Godot.Rect2(3, 3, 1914, 1074);
            Godot.Rect2 Pair(Godot.Rect2 pile, float offset) =>
                (Godot.Rect2)drawKeys.Invoke(null, new object[]{pile, scale, viewport, offset})!;
            var pile = new Godot.Rect2(25, 927, 100, 80);
            var pair = Pair(pile, 0);
            Check(pair.Size.X == 60 * scale && pair.Size.Y == 86 * scale && pair.Position.X > pile.End.X &&
                Math.Abs(pair.GetCenter().Y - pile.GetCenter().Y) < .01f, "vertical draw and Top column");
            var bottom = new Godot.Rect2(25, 1020, 100, 56);
            var edge = Pair(bottom, 0);
            Check(viewport.Encloses(edge) && edge.End.Y <= viewport.End.Y - 3 && !edge.Intersects(bottom),
                "keep Top and glow above the bottom edge");
            var shifted = Pair(pile, -20);
            Check(shifted.Position.X == pair.Position.X && shifted.Size == pair.Size &&
                shifted.Position.Y < pair.Position.Y, "obstacle shifts the whole stack upward");
            Check(Pair(bottom, 60).End.Y <= viewport.End.Y - 7 * scale, "downward shift keeps the glow inside");
            var blocks = new System.Collections.Generic.List<Godot.Rect2> { pile, star, energy, stars,
                new Godot.Rect2(240, 890, 140, 220) };
            var regent = (Godot.Rect2)find.Invoke(null, new object[]{pile, scale, viewport, blocks})!;
            Check(regent.HasArea() && regent.Size.Y > regent.Size.X && viewport.Encloses(regent) &&
                !blocks.Any(obstacle => obstacle.Grow(3).Intersects(regent)), "draw column clears fixed resource controls at " + scale);
        }
    }

    static void ToolInput(Assembly mod)
    {
        var read = mod.GetType("TrainingGround.PlayerTools", true)!
            .GetMethod("ReadAmount", BindingFlags.NonPublic | BindingFlags.Static)!;
        int? Parse(string text, int min)
        {
            object?[] args = { text, min, null };
            return (bool)read.Invoke(null, args)! ? (int)args[2]! : null;
        }
        Check(Parse("0", 0) == 0 && Parse("0", 1) == null, "resource amounts accept zero");
        Check(Parse("-2", -2) == -2 && Parse("-3", -2) == null, "custom resource lower bound");
        Check(Parse("  17 ", 1) == 17 && Parse("1", 1) == 1, "positive whole amounts");
        Check(Parse("999999999", 0) == 999999999 && Parse("1000000000", 0) == null, "native energy limit");
        foreach (var invalid in new[] { "", " ", "2.5", "-1", "1e9", "12345678901234567890" })
            Check(Parse(invalid, 0) == null, "reject invalid amount " + invalid);
        var tools = read.DeclaringType!;
        var shortcut = tools.GetMethod("ShortcutAmount", BindingFlags.Static | BindingFlags.NonPublic)!;
        var kind = tools.GetNestedType("Tool", BindingFlags.NonPublic)!;
        int Step(string name, int current = 3, bool minus = false, bool shift = false) =>
            (int)shortcut.Invoke(null, new object[]{ Enum.Parse(kind, name), current, minus, shift })!;
        Check(Step("Draw") == 1 && Step("Draw", shift:true) == 1, "draw shortcut always draws exactly one");
        foreach (var name in new[] { "Energy", "Stars" })
        {
            Check(Step(name) == 4 && Step(name, minus:true) == 2, name + " plus or minus one");
            Check(Step(name, shift:true) == 8 && Step(name, 8, true, true) == 3, name + " shift five");
            Check(Step(name, 0, true) == 0 && Step(name, 2, true, true) == 0, name + " floor");
            Check(Step(name, 999999997, shift:true) == 999999999, name + " cap");
        }
        Check(Step("Hurt", minus:true) == 1 && Step("Hurt", minus:true, shift:true) == 5, "self damage amounts");
        Check(Step("Heal") == 1 && Step("Heal", shift:true) == 5, "heal amounts");
    }


    private static bool SkipPresentation() => false;
    private static void WithoutHealVfx(ref bool playAnim) => playAnim = false;

    private static void PlayerActions(Type arena, Player p)
    {
        MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn = true;
        var owner = arena.GetField("_owner", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousOwner = owner.GetValue(null);
        owner.SetValue(null, p);
        var battle = new CombatState();
        battle.AddPlayer(p);
        p.ResetCombatState();
        var pcs = p.PlayerCombatState!;
        pcs.Phase = PlayerTurnPhase.Play;
        foreach (var card in p.Deck.Cards)
            pcs.DrawPile.AddInternal(battle.CreateCard(card.CanonicalInstance, p));
        var foe = battle.CreateCreature(ModelDb.Monster<MegaCrit.Sts2.Core.Models.Monsters.CorpseSlug>().ToMutable(),
            CombatSide.Enemy, null);
        battle.AddCreature(foe);
        foreach (var relic in p.Relics) if (relic.Owner == null) relic.Owner = p;
        var cm = CombatManager.Instance;
        var field = typeof(CombatManager).GetField("_turnState", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var turn = Activator.CreateInstance(field.FieldType, new object[]{battle})!;
        field.SetValue(cm, turn);
        field.FieldType.GetProperty("IsInProgress")!.SetValue(turn, true);
        var stubs = new Harmony("local.TrainingGround.OfflinePresentation");
        try
        {
            // The offline .NET process has no Godot audio, logger, screen or animation player.
            var skip = new HarmonyMethod(typeof(Program), nameof(SkipPresentation));
            stubs.Patch(AccessTools.PropertyGetter(typeof(MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager), "Instance"), prefix: skip);
            stubs.Patch(arena.GetMethod("Notify")!, prefix: skip);
            stubs.Patch(AccessTools.Method(typeof(CreatureCmd), "Heal"), prefix: new HarmonyMethod(typeof(Program), nameof(WithoutHealVfx)));
            var tools = arena.Assembly.GetType("TrainingGround.PlayerTools")!;
            var apply = tools.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)!;
            var kind = tools.GetNestedType("Tool", BindingFlags.NonPublic)!;
            void Use(string tool, int amount, bool quick = false)
            {
                var operation = (Task)apply.Invoke(null, new object[] { p, cm.CurrentCombatId!.Value, Enum.Parse(kind, tool), amount, quick })!;
                operation.GetAwaiter().GetResult();
                Check(!(bool)tools.GetProperty("Busy", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!, tool + " finished");
            }
            var step = tools.GetMethod("ShortcutAmount", BindingFlags.Static | BindingFlags.NonPublic)!;
            void Click(string tool, bool minus = false, bool shift = false)
            {
                var current = tool == "Stars" ? pcs.Stars : pcs.Energy;
                var amount = (int)step.Invoke(null, new object[]{Enum.Parse(kind, tool), current, minus, shift})!;
                Use(tool, amount, true);
            }
            TopChecks(arena.Assembly, p);
            Click("Draw", shift:true);
            Check(pcs.Hand.Cards.Count == 1 && pcs.DrawPile.Cards.Count == p.Deck.Cards.Count - 1, "draw one with Shift");
            Use("Draw", 3);
            Check(pcs.Hand.Cards.Count == 4 && pcs.DrawPile.Cards.Count == p.Deck.Cards.Count - 4, "draw three more");
            Use("Draw", 99);
            Check(pcs.Hand.Cards.Count == Math.Min(p.Deck.Cards.Count, MegaCrit.Sts2.Core.Entities.Cards.CardPile.MaxCardsInHand),
                "draw obeys hand and deck limits");
            Use("Energy", 17);
            Check(pcs.Energy == 17, "edit energy");
            Use("Energy", 0);
            Check(pcs.Energy == 0, "zero energy");
            Click("Energy", shift:true);
            Check(pcs.Energy == 5, "quick energy gain");
            Click("Energy", minus:true);
            Check(pcs.Energy == 4, "quick energy decrease");
            Click("Energy", minus:true, shift:true);
            Check(pcs.Energy == 0, "quick energy decrement clamps at zero");
            Click("Energy");
            Check(pcs.Energy == 1, "single quick energy gain");
            Use("Stars", 0);
            Click("Stars");
            Check(pcs.Stars == 1 && pcs.Energy == 1, "single quick star gain");
            Click("Stars", shift:true);
            Check(pcs.Stars == 6 && pcs.Energy == 1, "quick star gain");
            Click("Stars", minus:true);
            Check(pcs.Stars == 5 && pcs.Energy == 1, "quick star decrease");
            Click("Stars", minus:true, shift:true);
            Check(pcs.Stars == 0 && pcs.Energy == 1, "quick star shift decrease");
            Use("Energy", 0);
            ResourceChecks(arena.Assembly, kind, battle, p);
            ExtraChecks(arena.Assembly, p);
            DiscoveryChecks(arena.Assembly, p);
            ResourceSourceChecks(arena.Assembly, p);
            ArrowChecks(arena.Assembly, p);
            p.Creature.SetCurrentHpInternal(12);
            Use("Heal", 8);
            Check(p.Creature.CurrentHp == 20, "heal eight");
            p.Creature.GainBlockInternal(30);
            Click("Hurt", minus:true, shift:true);
            Check(p.Creature.CurrentHp == 15 && p.Creature.Block == 30, "quick self injury");
            Click("Heal");
            Check(p.Creature.CurrentHp == 16, "single quick heal");
            Use("Hurt", 99);
            Check(p.Creature.CurrentHp == 1 && p.Creature.Block == 30, "self-harm down to one through block");
            Use("Hurt", 25);
            Check(p.Creature.CurrentHp == 1 && p.Creature.Block == 30, "survive repeat damage");
            Use("Heal", 999);
            Check(p.Creature.CurrentHp == p.Creature.MaxHp, "cap at max HP");
            CreatureCmd.Kill(p.Creature, force: true).GetAwaiter().GetResult();
            Check(p.Creature.CurrentHp == 1 && !p.Creature.IsDead, "forced player kill stops at one");
            CreatureCmd.Kill(foe, force: true).GetAwaiter().GetResult();
            Check(foe.CurrentHp == 1 && !foe.IsDead, "forced enemy kill stops at one");
            CreatureCmd.SetCurrentHp(p.Creature, 18).GetAwaiter().GetResult();
            CreatureCmd.SetCurrentHp(p.Creature, 0).GetAwaiter().GetResult();
            Check(p.Creature.CurrentHp == 1 && !p.Creature.IsDead, "direct HP command respects floor");
            CopyChecks(arena.Assembly, p);
            EnchantChecks(arena.Assembly, p);
            ResetChecks(arena.Assembly, p);
            OpeningChecks(arena.Assembly);
            DeckUndoChecks(arena.Assembly, p);
            CounterToolsChecks(arena.Assembly, p);
            TrainingInventoryChecks(arena, battle, p);
        }
        finally
        {
            stubs.UnpatchAll(stubs.Id);
            field.SetValue(cm, null);
            owner.SetValue(null, previousOwner);
            MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn = false;
        }
    }

    private static void TrainingInventoryChecks(Type arena, CombatState battle, Player p)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public;
        var items = arena.Assembly.GetType("TrainingGround.TrainingItems", true)!;
        var edit = Activator.CreateInstance(items, flags, null, new object[]{p,battle}, null)!;
        string RunEdit(string method, params object[] args) =>
            ((Task<string>)items.GetMethod(method, flags)!.Invoke(edit,args)!).GetAwaiter().GetResult();
        var pair = p.Deck.Cards.Where(c => c.IsUpgradable).GroupBy(c => c.Id).First(g => g.Count() > 1).Take(2).ToArray();
        foreach (var card in p.Deck.Cards) if (card.Owner == null) card.Owner = p;
        var cards = pair.Select(c =>
        {
            var live = battle.CreateCard(c.CanonicalInstance,p);
            live.DeckVersion = c;
            p.PlayerCombatState!.DrawPile.AddInternal(live);
            return live;
        }).ToArray();
        RunEdit("ChangeCard", pair[1], 1);
        Check(pair[1].IsUpgraded && cards[1].IsUpgraded, "deck upgrade reaches its combat copy");
        Check(!pair[0].IsUpgraded && !cards[0].IsUpgraded, "same-name duplicates stay independent");
        RunEdit("ChangeCard", pair[1], -1);
        Check(!pair[1].IsUpgraded && !cards[1].IsUpgraded, "linked upgrade can be undone");
        CardCmd.Upgrade(cards[0], MegaCrit.Sts2.Core.Nodes.CommonUi.CardPreviewStyle.None);
        int combatOnly = cards[0].CurrentUpgradeLevel;
        int notifications = 0;
        void Changed() => notifications++;
        p.Deck.ContentsChanged += Changed;
        var before = p.Deck.Cards.Select(c => (Card:c, Level:c.CurrentUpgradeLevel, CanUpgrade:c.IsUpgradable)).ToArray();
        var full = items.GetMethod("UpgradeAll", flags)!;
        try { full.Invoke(edit,null); }
        finally { p.Deck.ContentsChanged -= Changed; }
        Check(notifications == 1, "deck-wide upgrade uses one grid refresh");
        Check(before.All(x => x.Card.CurrentUpgradeLevel == x.Level + (x.CanUpgrade ? 1 : 0)),
            "one-click upgrade changes every eligible deck card exactly once");
        Check(cards[1].IsUpgraded && cards[0].CurrentUpgradeLevel == combatOnly,
            "upgrade all syncs copies without double-upgrading temporary buffs");
        Check(p.PlayerCombatState!.AllCards.Any(c=>c.DeckVersion==null && !c.IsUpgraded),
            "upgrade all leaves unlinked combat cards alone");
        RunEdit("ChangeCard", pair[1], -1);
        RunEdit("ChangeCard", pair[1], 0);
        Check(!p.Deck.Cards.Contains(pair[1]) && !p.PlayerCombatState!.AllCards.Contains(cards[1]),
            "removing a deck card removes its combat copy");
        Check(p.Deck.Cards.Contains(pair[0]) && p.PlayerCombatState!.AllCards.Contains(cards[0]),
            "removing one copy cannot delete another");
        RunEdit("ChangeCard", pair[1], 1);
        Check(!pair[1].IsUpgraded && !cards[1].IsUpgraded, "deleted card is no longer editable");
        var relic = p.Relics.First();
        RunEdit("RemoveItem", relic.CanonicalInstance.ToMutable());
        Check(p.Relics.Contains(relic), "a different relic with the same ID cannot remove a held instance");
        RunEdit("RemoveItem", relic);
        Check(!p.Relics.Contains(relic), "relic discard removes held instance");
        var stale = Activator.CreateInstance(items, flags, null, new object[]{p,new CombatState()}, null)!;
        int old = pair[0].CurrentUpgradeLevel;
        ((Task<string>)items.GetMethod("ChangeCard",flags)!.Invoke(stale,[pair[0],-1])!).GetAwaiter().GetResult();
        Check(pair[0].CurrentUpgradeLevel == old, "an old deck screen cannot change a rematch");
        Check((string)full.Invoke(stale,null)! == "", "stale upgrade-all request ignored");
    }

    private static int _drawAttempts;
    private static bool _preventDraw;
    private static bool CheckDrawHook(ref bool __result)
    {
        _drawAttempts++;
        __result = false;
        return !_preventDraw;
    }

    private static void TopChecks(Assembly mod, Player p)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var top = mod.GetType("TrainingGround.TopMode", true)!;
        void Tick() => top.GetMethod("Tick", flags)!.Invoke(null, null);
        void Toggle() => top.GetMethod("Toggle", flags)!.Invoke(null, null);
        bool On() => (bool)top.GetProperty("Enabled", flags)!.GetValue(null)!;
        var pcs = p.PlayerCombatState!;
        var hand = pcs.Hand;
        var draw = pcs.DrawPile;
        void ReturnHand()
        {
            foreach (var card in hand.Cards.ToArray())
            {
                hand.RemoveInternal(card);
                draw.AddInternal(card);
            }
        }

        var run = RunManager.Instance;
        var cm = CombatManager.Instance;
        var oldQueues = run.ActionQueueSet;
        var oldExecutor = run.ActionExecutor;
        // Only the idle/paused flags are needed. Both native constructors start
        // Godot's logger, unavailable in this headless .NET test process.
        var queues = Blank<ActionQueueSet>();
        var executor = Blank<ActionExecutor>();
        var stubs = new Harmony("local.TrainingGround.OfflineTop");
        try
        {
            Set(run, "<ActionQueueSet>k__BackingField", queues);
            Set(run, "<ActionExecutor>k__BackingField", executor);
            stubs.Patch(AccessTools.PropertyGetter(mod.GetType("TrainingGround.ArenaUi", true)!, "Blocked"),
                prefix: new HarmonyMethod(typeof(Program), nameof(SkipPresentation)));
            stubs.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Hooks.Hook), "ShouldDraw"),
                prefix: new HarmonyMethod(typeof(Program), nameof(CheckDrawHook)));
            var picker = mod.GetType("TrainingGround.DrawPicker", true)!.GetMethod("DrawOne", flags)!;
            bool Pick(CardModel card) => ((Task<bool>)picker.Invoke(null, new object[]{p,card})!).GetAwaiter().GetResult();
            var order = draw.Cards.ToArray();
            _preventDraw = true;
            Check(!Pick(order[^1]) && draw.Cards.SequenceEqual(order) && hand.Cards.Count == 0, "blocked pick keeps order");
            _preventDraw = false;
            Check(Pick(order[^1]) && hand.Cards.Single() == order[^1] && draw.Cards.SequenceEqual(order.SkipLast(1)),
                "targeted draw selects the exact card and retains the other cards in order");
            Check(!Pick(order[^1]), "picked card cannot be drawn twice");
            ReturnHand();
            _drawAttempts = 0;
            Tick();
            Check(!On() && _drawAttempts == 0, "Top defaults to off");
            Toggle();
            pcs.Phase = PlayerTurnPhase.AutoPrePlay;
            Tick();
            pcs.Phase = PlayerTurnPhase.Play;
            Set(executor, "_isPaused", true);
            Tick();
            Set(executor, "_isPaused", false);
            var pending = new TaskCompletionSource();
            Set(queues, "_queuesEmptyCompletionSource", pending);
            Tick();
            pending.SetResult();
            var id = cm.BeginCardOrPotionEffect(p);
            try { Tick(); }
            finally { cm.EndCardOrPotionEffect(id, p).GetAwaiter().GetResult(); }
            Check(On() && _drawAttempts == 0, "Top waits for play phase, queue, executor and effect resolution");
            Tick();
            Tick();
            Check(_drawAttempts == 1 && hand.Cards.Count == 1, "Top draws once on enable at empty hand");
            ReturnHand();
            Tick();
            Check(_drawAttempts == 2 && hand.Cards.Count == 1, "Top draws again after the hand empties");

            var native = ModelDb.Relic<MegaCrit.Sts2.Core.Models.Relics.UnceasingTop>().ToMutable();
            p.AddRelicInternal(native, silent: true);
            ReturnHand();
            Tick();
            Check(_drawAttempts == 2, "equipped native Top owns the empty-hand event");
            p.RemoveRelicInternal(native, silent: true);
            _preventDraw = true;
            for (int i = 0; i < 12; i++) Tick();
            Check(_drawAttempts == 3 && hand.Cards.Count == 0, "prevented Top draw does not loop");
            _preventDraw = false;
            pcs.IncrementTurnNumber();
            Tick();
            Check(_drawAttempts == 4 && hand.Cards.Count == 1, "Top rearms on the next turn");
            ReturnHand();
            // Simulate a status leaving the hand during its own draw resolution.
            var status = draw.Cards[0];
            status.Drawn += ReturnHand;
            try { for (int i = 0; i < 12; i++) Tick(); }
            finally { status.Drawn -= ReturnHand; }
            Check(_drawAttempts == 5 && hand.Cards.Count == 0, "auto-removed card cannot loop Top");
            pcs.IncrementTurnNumber();
            var cards = draw.Cards.ToArray();
            foreach (var card in cards) draw.RemoveInternal(card);
            Tick();
            Tick();
            Check(_drawAttempts == 5, "Top skips empty draw and discard piles");
            foreach (var card in cards) draw.AddInternal(card);
            cm.OnEndedTurnLocally();
            try { Tick(); }
            finally { Set(cm, "_playerActionsDisabled", false); }
            Check(_drawAttempts == 5, "Top respects a local end turn before the queue catches up");
            Toggle();
            Tick();
            Check(!On() && _drawAttempts == 5, "Top can be switched off");
            Toggle();
            mod.GetType("TrainingGround.ResourceRules", true)!.GetMethod("Reset", flags)!.Invoke(null, null);
            Tick();
            Check(!On() && _drawAttempts == 5, "room reset disables Top");
        }
        finally
        {
            top.GetMethod("Reset", flags)!.Invoke(null, null);
            _preventDraw = false;
            stubs.UnpatchAll(stubs.Id);
            Set(run, "<ActionQueueSet>k__BackingField", oldQueues!);
            Set(run, "<ActionExecutor>k__BackingField", oldExecutor!);
        }
    }

    private static void ArrowChecks(Assembly mod, Player p)
    {
        var t = mod.GetType("TrainingGround.ArrowSupply", true)!;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        void Click(int direction, bool shift = false) =>
            t.GetMethod("Click", flags)!.Invoke(null, new object[] {p, direction, shift});
        var state = p.PlayerCombatState!;
        if (state.Arrows.Count == 0) state.GainArrow();
        int start = state.AvailableArrowCount;
        Click(1);
        Check(state.AvailableArrowCount == start + 1, "new arrow slot");
        Click(-1);
        Check(state.AvailableArrowCount == start, "reserve one arrow");
        Click(1);
        Check(state.AvailableArrowCount == start + 1 && state.Arrows.Count == start + 1, "reuse reserved slot");
        for (int i = 0; i < 3; i++) Click(-1, true);
        Check(!ArrowCmd.PlayerHasAnyArrows(p), "empty arrow bag");
        Click(0);
        Check(ArrowCmd.PlayerHasAnyArrows(p), "infinite arrows at zero");
        var next = typeof(ArrowCmd).GetMethod("TryGetNextArrowToShoot", flags)!;
        object? Shot() => next.Invoke(null, new object[] { p });
        var arrow = Shot();
        Check(arrow != null && Shot() != arrow && !state.Arrows.Cast<object>().Contains(arrow)
            && state.AvailableArrowCount == 0, "each shot gets a separate projectile");
        Click(0);
        Check(!ArrowCmd.PlayerHasAnyArrows(p) && Shot() == null, "toggle preserves original arrow count");
        Click(1, true);
        Check(state.AvailableArrowCount == 5, "shift adds five arrows");
        Click(0);
        mod.GetType("TrainingGround.ResourceRules", true)!.GetMethod("Reset", flags)!.Invoke(null, null);
        Check(state.Arrows.Cast<object>().Contains(Shot()!), "reset restores native shot source");
    }

    private static void ExtraChecks(Assembly mod, Player p)
    {
        var t = mod.GetType("TrainingGround.ExtraResource", true)!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        int value = 0, max = 6, writes = 0;
        var row = Activator.CreateInstance(t, flags, null, new object[] { p, "Test counter", 0,
            (Func<int>)(() => max), (Func<int>)(() => value),
            (Func<int, Task>)(n => { writes++; value = n; return Task.CompletedTask; }) }, null)!;
        void Click(int direction, bool shift = false) =>
            t.GetMethod("Click", flags)!.Invoke(row, new object[] {direction, shift});
        void Tick() => t.GetMethod("Refill", flags)!.Invoke(row, null);
        bool On() => (bool)t.GetProperty("Infinite", flags)!.GetValue(row)!;
        Click(1);
        Check(value == 1 && !On(), "extra counter increment");
        Click(1, true);
        Check(value == 6, "extra counter Shift increment");
        Click(1);
        Check(value == max, "extra counter honors cap");
        Click(-1, true);
        Check(value == 1, "extra counter Shift decrement");
        Click(-1);
        Click(0);
        Tick();
        Check(On() && value == 5, "extra counter zero balance toggle");
        Click(-1);
        value = 0;
        Tick();
        Check(value == 4, "extra counter restores the edited target");
        void SetAmount(int target) => ((Task)t.GetMethod("SetAmount", flags)!
            .Invoke(row, new object[]{target})!).GetAwaiter().GetResult();
        SetAmount(3);
        Check(On() && value == 3, "panel shares an active counter");
        value = 1;
        Tick();
        Check(value == 3, "panel changes the infinite refill target");
        SetAmount(100);
        Check(value == max, "panel obeys a custom cap");
        int count = writes;
        Tick();
        Tick();
        Check(count == writes, "no duplicate refill events");
        max = 2;
        value = 0;
        Tick();
        Check(value == 2, "extra counter respects a changed max");
        Click(0);
        value = 0;
        Tick();
        Check(!On() && value == 0, "extra counter can be switched off");
    }

    private static void DiscoveryChecks(Assembly mod, Player p)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var type = mod.GetType("TrainingGround.SpecialResources", true)!;
        var extra = mod.GetType("TrainingGround.ExtraResource", true)!;
        object ForPlayer() => type.GetMethod("For", flags)!.Invoke(null, new object[]{p})!;
        object[] Choices(object registry) => ((System.Collections.IEnumerable)type.GetProperty("Choices", flags)!
            .GetValue(registry)!).Cast<object>().ToArray();
        var resources = ForPlayer();
        Check(Choices(resources).Length == 0, "no custom costs leaves the native resource available");
        var one = p.PlayerCombatState!.AllCards.First();
        var sample = new Lazy<CardModel[]>(() => [one]);
        var lib = typeof(Program).Assembly;
        void Scan(string method) => type.GetMethod(method, flags)!.Invoke(resources, new object[]{lib, sample});
        var a = CustomResources<int>.Value;
        var b = CustomResources<long>.Value;
        a.Owner = b.Owner = p;
        CustomResources<int>.Card = CustomResources<long>.Card = one;
        CustomResources<int>.Cost = 0;
        CustomResources<long>.Cost = int.MinValue;
        CustomResources<float>.Value.Owner = p;
        Scan("ScanBase");
        var choices = Choices(resources);
        Check(choices.Length == 2 && CustomResources<float>.Reads == 0,
            "zero and X costs select only matching BaseLib resources, even at zero");
        var include = type.GetMethod("Include", flags)!;
        var same = include.Invoke(resources, new object[]{true, a});
        Check(ReferenceEquals(choices[0], same) && Choices(resources).Length == 2,
            "counter and panel share one resource per ID");
        Check(include.Invoke(resources, new object[]{true, new Counter("other")}) == null,
            "reject a counter that is not owned by the current player");
        SecondaryResourceCardExtensions.PayingCard = one;
        var scanners = (System.Collections.Generic.List<Action<Lazy<CardModel[]>>>)type.GetField("_scanners", flags)!
            .GetValue(resources)!;
        scanners.Add(cards => type.GetMethod("ScanRitsu", flags)!.Invoke(resources, new object[]{lib, cards}));
        type.GetMethod("Track", flags)!.Invoke(resources, new object[]{one});
        type.GetMethod("Track", flags)!.Invoke(resources, new object[]{one});
        choices = Choices(resources);
        Check(choices.Length == 4 && ReferenceEquals(choices[0], same),
            "costs and payment entries match by resource ID, not use ID, without duplicates");
        var set = mod.GetType("TrainingGround.PlayerTools")!.GetMethod("SetSpecial", flags)!;
        void Set(int index, int n) => ((Task)set.Invoke(null, new object[]
            {choices[index], CombatManager.Instance.CurrentCombatId!.Value, n})!).GetAwaiter().GetResult();
        int stars = p.PlayerCombatState.Stars;
        Set(0, 12);
        extra.GetMethod("Click", flags)!.Invoke(choices[0], new object[]{-1, true});
        Check(a.Amount == 7 && b.Amount == 0 && p.PlayerCombatState.Stars == stars,
            "editing the selected BaseLib cost does not change a separate cost or native stars");
        Set(2, 100);
        Set(3, 33);
        Check(SecondaryResourceCmd.Balances["coin"] == 50 && SecondaryResourceCmd.Balances["ink"] == 6 &&
            !SecondaryResourceCmd.Balances.ContainsKey("foreign"), "Ritsu hard and live caps are independent");
        extra.GetMethod("Click", flags)!.Invoke(choices[3], new object[]{0, false});
        SecondaryResourceCmd.Balances["ink"] = 1;
        extra.GetMethod("Refill", flags)!.Invoke(choices[3], null);
        Check(SecondaryResourceCmd.Balances["ink"] == 6 && a.Amount == 7, "Ritsu refill uses shared values");
        mod.GetType("TrainingGround.ResourceRules")!.GetMethod("Reset", flags)!.Invoke(null, null);
        Check(!ReferenceEquals(resources, ForPlayer()) && Choices(ForPlayer()).Length == 0,
            "switching fights discards the previous resource list");
        extra.GetMethod("Click", flags)!.Invoke(choices[0], new object[]{1, false});
        Check(a.Amount == 7 && !(bool)extra.GetProperty("Infinite", flags)!.GetValue(choices[3])!,
            "discarded controls cannot write to the old balance or keep refilling it");
    }

    // BaseLib checks secondary costs after vanilla accepts the card. It can use
    // the same failure flag as vanilla energy, so the order matters.
    private static void MockSecondaryCost(ref UnplayableReason reason, ref bool __result)
    {
        if (!__result) return;
        reason = UnplayableReason.EnergyCostTooHigh;
        __result = false;
    }

    private static void ResourceChecks(Assembly mod, Type kind, CombatState battle, Player p)
    {
        var pcs = p.PlayerCombatState!;
        var rules = mod.GetType("TrainingGround.ResourceRules", true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var toggle = rules.GetMethod("Toggle", flags)!;
        var infinite = rules.GetMethod("Infinite", flags)!;
        var energy = Enum.Parse(kind, "Energy");
        var stars = Enum.Parse(kind, "Stars");
        void Toggle(object tool) => toggle.Invoke(null, new object[]{ pcs, tool });
        bool On(PlayerCombatState state, object tool) =>
            (bool)infinite.Invoke(null, new object[]{ state, tool })!;

        // Use a card with both costs to catch a toggle clearing the other failure reason.
        var dual = battle.CreateCard<Cards.Bash>(p);
        // Native cost and spend hooks only see CombatState for cards in a combat pile.
        pcs.DrawPile.AddInternal(dual);
        dual.SetStarCostThisCombat(2);
        const UnplayableReason needEnergy = UnplayableReason.EnergyCostTooHigh;
        const UnplayableReason needStars = UnplayableReason.StarCostTooHigh;
        void Expect(UnplayableReason expected, string label)
        {
            var canPay = pcs.HasEnoughResourcesFor(dual, out var reason);
            Check(canPay == (expected == UnplayableReason.None) && reason == expected &&
                  pcs.Energy == 0 && pcs.Stars == 0, label);
        }
        try
        {
            Expect(needEnergy | needStars, "both resources insufficient");
            Toggle(stars);
            Check(On(pcs, stars) && !On(pcs, energy), "infinite stars only");
            Expect(needEnergy, "infinite stars keep the energy requirement");
            Toggle(stars);
            Toggle(energy);
            Check(On(pcs, energy) && !On(pcs, stars), "infinite energy only");
            Expect(needStars, "infinite energy keeps the star requirement");
            Toggle(stars);
            Expect(UnplayableReason.None, "both infinite at zero balances");
            var secondary = new Harmony("local.TrainingGround.MockSecondaryCost");
            try
            {
                secondary.Patch(AccessTools.Method(typeof(PlayerCombatState), "HasEnoughResourcesFor"),
                    postfix: new HarmonyMethod(typeof(Program), nameof(MockSecondaryCost)));
                Expect(needEnergy, "infinite energy must not waive the independent secondary cost");
            }
            finally { secondary.UnpatchAll(secondary.Id); }

            var otherPlayer = Player.CreateForNewRun(p.Character, new UnlockState(SaveManager.Instance.Progress), 2UL);
            var otherBattle = new CombatState();
            otherBattle.AddPlayer(otherPlayer);
            otherPlayer.ResetCombatState();
            var other = otherPlayer.PlayerCombatState!;
            other.Phase = PlayerTurnPhase.Play;
            var foreign = otherBattle.CreateCard<Cards.Bash>(otherPlayer);
            other.DrawPile.AddInternal(foreign);
            foreign.SetStarCostThisCombat(2);
            Check(!On(other, energy) && !On(other, stars) &&
                  !other.HasEnoughResourcesFor(foreign, out var reason) && reason == (needEnergy | needStars),
                  "other player still needs both resources");

            pcs.Energy = 3;
            pcs.Stars = 4;
            var wind = battle.CreateCard<Cards.Whirlwind>(p);
            var dust = battle.CreateCard<Cards.Stardust>(p);
            pcs.DrawPile.AddInternal(wind);
            pcs.DrawPile.AddInternal(dust);
            var spent = wind.SpendResources().GetAwaiter().GetResult();
            Check(spent.Item1 == 3 && wind.EnergyCost.CapturedXValue == 3 && pcs.Energy == 3,
                  "energy X captures the real balance without depleting it");
            spent = dust.SpendResources().GetAwaiter().GetResult();
            Check(spent.Item2 == 4 && dust.LastStarsSpent == 4 && pcs.Stars == 4,
                  "star X captures the real balance without depleting it");
            spent = dual.SpendResources().GetAwaiter().GetResult();
            Check(spent.Item1 > 0 && spent.Item2 == 2 && pcs.Energy == 3 && pcs.Stars == 4,
                  "ordinary payments retain native costs and preserve both balances");
        }
        finally
        {
            rules.GetMethod("Reset", flags)!.Invoke(null, null);
        }
        Check(!On(pcs, energy) && !On(pcs, stars), "reset clears both infinite flags");
        var normal = dual.SpendResources().GetAwaiter().GetResult();
        Check(normal.Item1 > 0 && normal.Item2 == 2 && pcs.Energy == 3 - normal.Item1 && pcs.Stars == 2,
              "normal spending resumes after reset");
    }

    static void Catalog(Type rules)
    {
        var types = typeof(ModelDb).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.ContainsGenericParameters &&
                (t.IsSubclassOf(typeof(EncounterModel)) || t.IsSubclassOf(typeof(MonsterModel)) ||
                 t.IsSubclassOf(typeof(ActModel)) || t.IsSubclassOf(typeof(DominionModel)) ||
                 t.IsSubclassOf(typeof(RunModel)) || t.IsSubclassOf(typeof(CharacterModel))))
            .ToArray();
        ModelDb.Init(types);
        StartPreviewChecks(rules.Assembly);
        var enemies = ((System.Collections.Generic.IEnumerable<MonsterModel>)rules.GetProperty("Monsters")!.GetValue(null)!).ToArray();
        Console.WriteLine($"Catalog: {enemies.Length} opponents");
        Check(enemies.Length > 50, "enemy catalog");
        Check(enemies.Select(m => m.Id).Distinct().Count() == enemies.Length, "distinct opponents");
        Check(enemies.Any(m => m.Id.Entry == "CORPSE_SLUG"), "default opponent");
        var picker = rules.Assembly.GetType("TrainingGround.BestiaryPicker", true)!;
        var withActs = picker.GetMethod("WithAllActs", BindingFlags.NonPublic | BindingFlags.Static)!;
        var progress = ProgressState.CreateDefault();
        ((System.Collections.Generic.HashSet<ModelId>)progress.DiscoveredActs).Add(ModelDb.Acts.First().Id);
        var before = progress.DiscoveredActs.ToArray();
        foreach (var fail in new[] { false, true })
        {
            Action populate = () =>
            {
                Check(ModelDb.Acts.All(a => progress.DiscoveredActs.Contains(a.Id)), "training preview shows every act");
                if (fail) throw new OperationCanceledException();
            };
            try { withActs.Invoke(null, new object[] { progress, populate }); }
            catch (TargetInvocationException ex) when (fail && ex.InnerException is OperationCanceledException) { }
            Check(progress.DiscoveredActs.SetEquals(before), "preview leaves act unlocks unchanged");
        }
        var resolve = picker.GetMethod("Resolve", BindingFlags.Static | BindingFlags.NonPublic)!;
        MonsterModel? FromBook(BestiaryEntry entry) =>
            (MonsterModel?)resolve.Invoke(null, new object[] { entry });
        var shown = new System.Collections.Generic.HashSet<ModelId>();
        foreach (var source in ModelDb.AllEncounters)
        foreach (var m in source.AllPossibleMonsters)
        {
            if (!m.ShouldShowInCompendium || !shown.Add(m.Id)) continue;
            var row = BestiaryEntry.FromMonster(m, source, source.RoomType);
            Check(FromBook(row)?.Id == m.Id, "bestiary match " + m.Id.Entry);
        }
        var groupedRow = ModelDb.Encounter<DecimillipedeElite>();
        var first = FromBook(BestiaryEntry.FromEncounter(groupedRow, groupedRow.RoomType));
        Check(first != null && groupedRow.AllPossibleMonsters.Any(m => m.Id == first.Id), "grouped bestiary row");
        Console.WriteLine($"Bestiary: {shown.Count} individual monsters and one grouped encounter");
        Check(shown.Count > 50, "bestiary coverage");
        var construct = rules.GetMethod("CreateEncounter", BindingFlags.NonPublic | BindingFlags.Static)!;
        var isGroup = rules.GetMethod("IsGroup", BindingFlags.Public | BindingFlags.Static)!;
        EncounterModel Create(MonsterModel m, IRunState run) =>
            (EncounterModel)construct.Invoke(null, new object[]{m, run})!;
        int grouped = 0, failed = 0;
        foreach (var m in enemies)
        {
            try
            {
                var encounter = Create(m, NullRunState.Instance);
                var formation = encounter.MonstersWithSlots;
                Check(formation.Any(pair => pair.Item1.Id == m.Id && pair.Item1.IsMutable), m.Id.Entry);
                Check(formation.All(pair => pair.Item1.IsMutable), "mutable group");
                Check(ReferenceEquals(formation, encounter.MonstersWithSlots), "stable preloaded formation");
                Check((bool)isGroup.Invoke(null, new object[]{m})! == (formation.Count > 1), "group label " + m.Id.Entry);
                var slots = formation.Select(pair => pair.Item2).OfType<string>().ToArray();
                Check(slots.Distinct().Count() == slots.Length &&
                    (encounter.Slots.Count == 0 || slots.Length == formation.Count && slots.All(encounter.Slots.Contains)),
                    "valid, unique encounter slots " + m.Id.Entry);
                if (m.Id == first!.Id) Check(formation.Count > 1, "bestiary group keeps companions");
                if (m.Id.Entry is "FAT_GREMLIN" or "SNEAKY_GREMLIN" or "THE_LOST" or "THE_FORGOTTEN" or
                    "TWO_TAILED_RAT" or "LIVING_SHIELD" or "TURRET_OPERATOR" or "KIN_PRIEST")
                    Check(formation.Count == 1, "independent enemy " + m.Id.Entry);
                if (m.Id.Entry == "KIN_FOLLOWER")
                    Check(formation.Count == 2 && formation.Any(pair => pair.Item1.Id.Entry == "KIN_PRIEST"),
                        "one follower accompanied by its leader");
                if (formation.Count > 1) grouped++;
            }
            catch (Exception e)
            {
                if (failed++ == 0) Console.Error.WriteLine(e);
                Console.Error.WriteLine(m.Id.Entry + " " + e.GetBaseException().Message);
            }
        }
        Console.WriteLine($"Formations: {grouped} groups, {failed} failed");
        Check(failed == 0, "formation selection");

        // Random encounters can miss a chosen variant. Exercise both the original and substituted openings.
        var run = Blank<RunState>();
        Set(run, "_mapPointHistory", new System.Collections.Generic.List<System.Collections.Generic.List<MegaCrit.Sts2.Core.Runs.History.MapPointHistoryEntry>>());
        foreach (var m in enemies.Where(m => m.Id.Entry is "BOWLBUG_EGG" or "BOWLBUG_NECTAR" or
                     "TRACKER_RUBY_RAIDER" or "AXE_RUBY_RAIDER" or "LEAF_SLIME_M" or "TWIG_SLIME_M"))
        {
            for (int seed = 0; seed < 8; seed++)
            {
                Set(run, "<Rng>k__BackingField", new RunRngSet("formation" + seed));
                var fight = Create(m, run);
                var (enemy, slot) = fight.MonstersWithSlots.Single();
                Check(enemy.Id == m.Id && enemy.IsMutable && (fight is not BowlbugsWeak || slot == "even"),
                    $"selected variant {m.Id.Entry} with seed {seed}");
            }
        }
    }

    private static void DifficultyChecks(Type arena)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var t = arena.Assembly.GetType("TrainingGround.Difficulty")!;
        var owner = arena.GetField("_owner", flags)!;
        var old = owner.GetValue(null);
        var p = Blank<Player>();
        var run = Blank<RunState>();
        var dread = (MegaCrit.Sts2.Core.Models.Dread.DreadRunModel)ModelDb.RunModel<MegaCrit.Sts2.Core.Models.Dread.DreadRunModel>().MutableClone();
        Set(run, "<GameMode>k__BackingField", GameMode.Dread);
        Set(run, "<RunModels>k__BackingField", new RunModel[]{dread});
        Set(run, "<Acts>k__BackingField", new ActModel[]{ModelDb.Acts.First().ToMutable()});
        Set(p, "_runState", run);
        owner.SetValue(null,p);
        T Prop<T>(string n) => (T)t.GetProperty(n, flags)!.GetValue(null)!;
        void Restore(int level, params string[] ids) => t.GetMethod("Restore", flags)!.Invoke(null,new object[]{level,ids});
        void Prepare() => t.GetMethod("Prepare", flags)!.Invoke(null,null);
        try
        {
            for (int level=0; level<=10; level++)
            {
                Restore(level);
                Check(Prop<int>("Level") == level && Prop<GameMode>("Mode")==GameMode.Standard &&
                    Prop<string[]>("Dominions").Length==0, "standard ascension " + level);
            }
            var choices = Prop<System.Collections.IEnumerable>("Choices").Cast<object>().ToArray();
            Console.WriteLine($"Dread: {choices.Length} dominions");
            Check(choices.Length >= 12, "all native dominions");
            foreach (var entry in choices)
            {
                var boss = (EncounterModel)entry.GetType().GetProperty("Boss")!.GetValue(entry)!;
                var power = (DominionModel)entry.GetType().GetProperty("Power")!.GetValue(entry)!;
                Restore(11, power.Id.Entry);
                Prepare();
                var first = run.Dominion;
                Check(Prop<int>("Level") == 10 && Prop<GameMode>("Mode")==GameMode.Dread &&
                    run.Act.BossEncounter.Id==boss.Id && first?.Id==power.Id && first.RunState==run, "Dread boss " + power.Id);
                var room = new MegaCrit.Sts2.Core.Rooms.CombatRoom(boss.ToMutable(),run);
                dread.BeforeRoomEntered(room).GetAwaiter().GetResult();
                Check(room.CombatState.Dominion==first && run.Dominion==first, "same boss preserves training dominion");
                Prepare();
                Check(run.Dominion!=first && run.Dominion?.Id==first?.Id, "restarted dominion is independent");
            }
            var id = Prop<string[]>("Dominions").Single();
            foreach (var args in new (int,string[])[]{(-1,[]),(12,[]),(11,["MISSING"]),(11,[id,id]),(0,[id])})
            {
                try { Restore(args.Item1,args.Item2); throw new Exception("invalid difficulty accepted"); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException)
                { Check(Prop<string[]>("Dominions").Single()==id, "invalid settings keep previous selection"); }
            }
            Restore(11);
            Prepare();
            Check(Prop<string[]>("Dominions").Single()==id, "defaults to current boss");
            var penalties = arena.Assembly.GetType("TrainingGround.TrainingHooks")!.GetMethod("StartingPenalties", flags)!;
            var restoring = arena.GetProperty("Restoring", flags)!;
            Check((bool)penalties.Invoke(null,null)!, "fresh training player gets starting penalties");
            restoring.SetValue(null,true);
            try { Check(!(bool)penalties.Invoke(null,null)!, "restored loadout avoids duplicate starting penalties"); }
            finally { restoring.SetValue(null,false); }
        }
        finally { owner.SetValue(null,old); Restore(0); }
    }

    private static void DifficultyDeckChecks(Type arena, Player edited)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var difficulty = arena.Assembly.GetType("TrainingGround.Difficulty", true)!;
        var set = difficulty.GetMethod("Restore", flags)!;
        var change = difficulty.GetMethod("ApplyDeckChange", flags)!;
        var restore = arena.GetMethod("RestoreInventory", flags)!;
        var badges = typeof(ModelDb).GetField("_badges", flags)!;
        var savedBadges = badges.GetValue(null);
        Player Switch(Player from, int before, int after)
        {
            var snapshot = from.ToSerializable();
            set.Invoke(null, [after, null]);
            change.Invoke(null, [snapshot, before]);
            return (Player)restore.Invoke(null, [snapshot])!;
        }
        try
        {
            badges.SetValue(null, new System.Collections.Generic.List<BadgeModel>());
            var low = Switch(edited, 0, 4);
            Check(!low.Deck.Cards.Any(c => c is Cards.AscendersBane), "no curse below A5");
            foreach (var (from, to) in new[] { (4, 5), (0, 10), (0, 11) })
            {
                var high = Switch(low, from, to);
                var curse = high.Deck.Cards.Single(c => c is Cards.AscendersBane);
                Check(curse.FloorAddedToDeck == 1 && high.Deck.Cards.Count == low.Deck.Cards.Count + 1 &&
                    high.Deck.Cards.Take(low.Deck.Cards.Count).Select(Identity).SequenceEqual(low.Deck.Cards.Select(Identity)) &&
                    high.PotionSlots.Select(p => p?.Id).SequenceEqual(low.PotionSlots.Select(p => p?.Id)) &&
                    high.Relics.Select(r => r.Id).SequenceEqual(low.Relics.Select(r => r.Id)),
                    "crossing A5 appends one curse and preserves edited deck and inventory");
                Check(Switch(high, 4, to).Deck.Cards.Count(c => c is Cards.AscendersBane) == 1 &&
                    Switch(high, to, 11).Deck.Cards.Count(c => c is Cards.AscendersBane) == 1 &&
                    Switch(high, to, 5).Deck.Cards.Count(c => c is Cards.AscendersBane) == 1,
                    "keep exactly one penalty when switching within A5 through Dread");
                var lowered = Switch(high, to, from);
                Check(lowered.Deck.Cards.Select(Identity).SequenceEqual(low.Deck.Cards.Select(Identity)) &&
                    lowered.PotionSlots.Select(p => p?.Id).SequenceEqual(low.PotionSlots.Select(p => p?.Id)) &&
                    lowered.Relics.Select(r => r.Id).SequenceEqual(low.Relics.Select(r => r.Id)),
                    "dropping below A5 removes the penalty and keeps all edits and inventory");
                Check(Switch(lowered, from, 5).Deck.Cards.Count(c => c is Cards.AscendersBane) == 1,
                    "returning to A5 after a downgrade restores a single penalty");
                var multiple = high.ToSerializable();
                multiple.Deck.Insert(0, new() { Id = curse.Id, FloorAddedToDeck = 7 });
                set.Invoke(null, [4, null]);
                change.Invoke(null, [multiple, to]);
                Check(multiple.Deck.Single(c => c.Id == curse.Id).FloorAddedToDeck == 7 &&
                    multiple.Deck.First().Id == curse.Id, "downgrade prefers starting curse over extra copy");
                set.Invoke(null, [0, null]);
                change.Invoke(null, [multiple, 4]);
                Check(multiple.Deck.Count(c => c.Id == curse.Id) == 1, "low to low preserves custom curse");
                set.Invoke(null, [to, null]);
                var run = RunState.CreateForTest([high], acts: [], ascensionLevel: Math.Min(10, to), seed: "A5");
                var combat = new CombatState(runState: run);
                combat.AddPlayer(high);
                high.ResetCombatState();
                high.PopulateCombatState(run.Rng.Shuffle, combat);
                Check(run.ContainsCard(curse) && high.PlayerCombatState!.DrawPile.Cards
                    .Single(c => c is Cards.AscendersBane).DeckVersion == curse, "curse participates in next deal");
            }
            Check(!Switch(low, 5, 10).Deck.Cards.Any(c => c is Cards.AscendersBane) &&
                !Switch(low, 11, 11).Deck.Cards.Any(c => c is Cards.AscendersBane) &&
                !Switch(low, 10, 4).Deck.Cards.Any(c => c is Cards.AscendersBane),
                "a deliberate removal survives changes that don't cross the threshold upward");
        }
        finally
        {
            badges.SetValue(null, savedBadges);
            set.Invoke(null, [0, null]);
        }
        static (ModelId, int, ModelId?, int?) Identity(CardModel c) =>
            (c.Id, c.CurrentUpgradeLevel, c.Enchantment?.Id, c.Enchantment?.Amount);
    }

    private static void StartingEquipment(Type arena)
    {
        var fake = Blank<SaveManager>();
        SaveManager.MockInstanceForTesting(fake);
        Set(fake, "_progressSaveManager", Blank<ProgressSaveManager>());
        var official = typeof(ModelDb).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.ContainsGenericParameters &&
                (t.IsSubclassOf(typeof(CharacterModel)) || t.IsSubclassOf(typeof(CardModel)) ||
                 t.IsSubclassOf(typeof(RelicModel)) || t.IsSubclassOf(typeof(PotionModel)) ||
                 t.IsSubclassOf(typeof(CardPoolModel)) || t.IsSubclassOf(typeof(RelicPoolModel)) ||
                 t.IsSubclassOf(typeof(PotionPoolModel)) || t.IsSubclassOf(typeof(EnchantmentModel))) &&
                 t.GetConstructor(Type.EmptyTypes) != null).ToArray();
        // Characters were registered with the encounter models for the hover test.
        ModelDb.Init(official.Where(t => !t.IsSubclassOf(typeof(CharacterModel))).ToArray());
        // Register only the serialized model properties. No multiplayer manager,
        // Godot logger or Steam transport is required by this in-memory test.
        foreach (var t in official) ModelIdSerializationCache.CacheSavedPropertiesForTypeDebug(t);
        typeof(ModelIdSerializationCache).GetField("_initialized", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, true);
        var original = ProgressState.CreateDefault();
        var fromJson = JsonSerializationUtility.FromJson<SerializableProgress>(
            JsonSerializationUtility.ToJson(original.ToSerializable())).SaveData!;
        fake.Progress = ProgressState.FromSerializable(fromJson, new DeserializationContext());
        Check(!ReferenceEquals(fake.Progress, original), "separate training progress");
        var heroes = ((System.Collections.Generic.IEnumerable<CharacterModel>)arena.GetProperty("Heroes")!.GetValue(null)!).ToArray();
        Check(heroes.Length == 6, "six characters on 0.115.0");
        foreach (var model in heroes)
        {
            var p = Player.CreateForNewRun(model, new UnlockState(fake.Progress), 1UL);
            Check(p.Deck.Cards.Select(c => c.Id).SequenceEqual(model.StartingDeck.Select(c => c.Id)), "starter deck");
            Check(p.Relics.Select(r => r.Id).SequenceEqual(model.StartingRelics.Select(r => r.Id)), "starter relics");
            Check(p.Creature.CurrentHp == model.StartingHp, "starting HP");
            var snapshot = p.ToSerializable();
            snapshot.CurrentHp = 0;
            var restored = (Player)arena.GetMethod("RestoreInventory", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { snapshot })!;
            Check(restored.Creature.CurrentHp == p.Creature.MaxHp && restored.IsActiveForHooks, "revived player");
            Check(restored.Deck.Cards.Select(c => c.Id).SequenceEqual(p.Deck.Cards.Select(c => c.Id)), "deck retained");
            Check(restored.Relics.Select(r => r.Id).SequenceEqual(p.Relics.Select(r => r.Id)), "relics retained");
            snapshot.Deck.Add(snapshot.Deck[0]);
            var changed = (Player)arena.GetMethod("RestoreInventory", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { snapshot })!;
            Check(changed.Deck.Cards.Count == p.Deck.Cards.Count + 1, "edited deck retained");
            Check(changed.Deck.Cards.First().Id == changed.Deck.Cards.Last().Id &&
                !ReferenceEquals(changed.Deck.Cards.First(), changed.Deck.Cards.Last()), "separate copies");
            var presets = arena.Assembly.GetType("TrainingGround.Presets")!;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var opponent = ModelDb.Monster<MegaCrit.Sts2.Core.Models.Monsters.CorpseSlug>();
            var example = changed.Deck.Cards.First(c => c.IsUpgradable);
            example.UpgradeInternal(silent:true);
            example.FinalizeUpgradeInternal();
            var enchant = ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Adroit>();
            var enchanted = changed.Deck.Cards.First(c => enchant.CanEnchant(c));
            enchanted.EnchantInternal(enchant.ToMutable(), 6);
            var bottle = ModelDb.AllPotions.First(v => v.Id.Entry=="FIRE_POTION");
            changed.AddPotionInternal(bottle.ToMutable(), changed.MaxPotionCount-1, silent:true);
            changed.Creature.SetCurrentHpInternal(1);
            var json = (string)presets.GetMethod("Encode",flags)!.Invoke(null,new object[]{changed,opponent,"训练 甲"})!;
            var data = presets.GetMethod("Read",flags)!.Invoke(null,new object[]{json})!;
            Check((string)data.GetType().GetProperty("Name")!.GetValue(data)! == "训练 甲" &&
                (string)data.GetType().GetProperty("Enemy")!.GetValue(data)! == opponent.Id.Entry, "preset metadata");
            var loaded = (Player)presets.GetMethod("Decode",flags)!.Invoke(null,new object[]{data})!;
            Check(loaded.Character.Id == changed.Character.Id && loaded.Deck.Cards.Select(c => c.Id)
                .SequenceEqual(changed.Deck.Cards.Select(c => c.Id)), "preset preserves character and edited deck");
            Check(loaded.Creature.CurrentHp==loaded.Creature.MaxHp && loaded.MaxPotionCount==changed.MaxPotionCount &&
                loaded.Relics.Select(r=>r.Id).SequenceEqual(changed.Relics.Select(r=>r.Id)), "preset restores HP, slots, relics");
            Check(loaded.Deck.Cards.Select(c=>c.CurrentUpgradeLevel).SequenceEqual(changed.Deck.Cards.Select(c=>c.CurrentUpgradeLevel))
                && loaded.Deck.Cards.Any(c=>c.IsUpgraded), "preset preserves upgrades on individual copies");
            var restoredCard = loaded.Deck.Cards[Array.IndexOf(changed.Deck.Cards.ToArray(), enchanted)];
            Check(restoredCard.Enchantment?.Amount == 6 && restoredCard.Enchantment.Card == restoredCard &&
                restoredCard.Enchantment.Id == enchant.Id && restoredCard.Enchantment != enchanted.Enchantment,
                "preset restores the correct enchantment, amount and owner");
            Check(loaded.PotionSlots[^1]?.Id==bottle.Id && loaded.PotionSlots.Select(v=>v?.Id)
                .SequenceEqual(changed.PotionSlots.Select(v=>v?.Id)), "preset preserves potion slot order");
            DifficultyDeckChecks(arena, loaded);
            ShareChecks(arena.Assembly, data, loaded);
        }
        Console.WriteLine($"Starter decks: {heroes.Length}");
        CameraChecks(arena.Assembly);
        PlayerActions(arena, Player.CreateForNewRun(heroes[0], new UnlockState(fake.Progress), 1UL));
        var allowed = arena.Assembly.GetType("TrainingGround.ItemInfo", true)!
            .GetMethod("Selectable", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Included(AbstractModel m) => (bool)allowed.Invoke(null, new object[]{m})!;
        int cards = ModelDb.AllCards.Count(Included);
        int relics = ModelDb.AllRelics.Count(Included);
        int potions = ModelDb.AllPotions.Count(Included);
        Console.WriteLine($"Items: {cards} cards, {relics} relics, {potions} potions");
        Check(cards > 400 && relics > 100 && potions > 30, "item catalog");
    }

    // JIT these only after the hooks have been installed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Exercise(Creature hero, Creature enemy, Creature other, Creature ally, Type rules)
    {
        int hpChanges = 0, hpLost = 0;
        void TrackHit(int before, int after) { hpChanges++; hpLost += before - after; }
        hero.CurrentHpChanged += TrackHit;
        var preview = hero.LoseHpInternal(60, dryRun: true);
        Check(!preview.killed && preview.hpLost == 49 && preview.overkillAmount == 0 &&
            hero.CurrentHp == 50 && hpChanges == 0, "lethal preview leaves HP untouched");
        var hit = hero.LoseHpInternal(9);
        Check(!hit.killed && hit.hpLost == 9 && hero.CurrentHp == 41, "normal player damage");
        hit = hero.LoseHpInternal(41);
        Check(!hit.killed && hit.hpLost == 40 && hit.overkillAmount == 0 && hero.CurrentHp == 1,
            "exact lethal damage leaves player at one");
        hit = hero.LoseHpInternal(99);
        Check(!hit.killed && hit.hpLost == 0 && hit.overkillAmount == 0 && hero.CurrentHp == 1,
            "hit at one HP causes no additional loss");
        Check(hpChanges == 2 && hpLost == 49, "HP notifications reflect real loss only");
        hero.CurrentHpChanged -= TrackHit;

        var result = enemy.LoseHpInternal(22);
        Check(enemy.CurrentHp == 28 && result.hpLost == 22 && !result.killed, "normal enemy damage");
        result = enemy.LoseHpInternal(60);
        Check(enemy.CurrentHp == 1 && result.hpLost == 27 && !result.killed && result.overkillAmount == 0,
            "enemy overkill limited to real loss");
        result = enemy.LoseHpInternal(1);
        Check(enemy.CurrentHp == 1 && !result.killed && result.hpLost == 0, "enemy protected at one HP");
        hero.HealInternal(17);
        enemy.HealInternal(100);
        Check(hero.CurrentHp == 18 && enemy.CurrentHp == 50, "healing works up to max HP");
        hero.SetCurrentHpInternal(8);
        Check(hero.CurrentHp == 8, "direct nonlethal HP reduction");
        hero.SetCurrentHpInternal(0);
        Check(hero.CurrentHp == 1, "direct lethal HP change");
        enemy.SetMaxHpInternal(13);
        Check(enemy.MaxHp == 13 && enemy.CurrentHp == 13, "max HP may fall normally");
        enemy.SetMaxHpInternal(0);
        Check(enemy.MaxHp == 1 && enemy.CurrentHp == 1, "max HP floor");
        Check(other.LoseHpInternal(60).killed && other.CurrentHp == 0, "other fight");
        Check(ally.LoseHpInternal(60).killed && ally.CurrentHp == 0, "non-player ally");

        enemy.SetMaxHpInternal(50);
        hero.HealInternal(19);
        enemy.HealInternal(19);
        rules.GetProperty("LockPlayer")!.SetValue(null, false);
        Check(hero.LoseHpInternal(20).killed && hero.CurrentHp == 0, "unlocked player can die");
        Check(!enemy.LoseHpInternal(20).killed && enemy.CurrentHp == 1, "enemy stays protected");
        hero.SetCurrentHpInternal(20);
        enemy.HealInternal(19);
        rules.GetProperty("LockPlayer")!.SetValue(null, true);
        rules.GetProperty("LockEnemies")!.SetValue(null, false);
        Check(!hero.LoseHpInternal(20).killed && hero.CurrentHp == 1, "player stays protected");
        Check(enemy.LoseHpInternal(20).killed && enemy.CurrentHp == 0, "unlocked enemy can die");
        enemy.SetCurrentHpInternal(20);
        rules.GetProperty("LockEnemies")!.SetValue(null, true);
        Check(!enemy.LoseHpInternal(100).killed && enemy.CurrentHp == 1, "enemy lock re-enabled");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Ordinary(Creature hero, Creature enemy)
    {
        Check(hero.CurrentHp == 1 && enemy.CurrentHp == 1, "leave with both locks on at one HP");
        var hit = hero.LoseHpInternal(100);
        Check(hit.killed && hero.CurrentHp == 0 && hit.hpLost == 1 && hit.overkillAmount == 99,
            "ordinary lethal damage and overkill after leaving");
        Check(enemy.LoseHpInternal(1).killed && enemy.CurrentHp == 0, "ordinary enemy damage after leaving");
        hero.SetCurrentHpInternal(10);
        hero.SetCurrentHpInternal(0);
        enemy.SetCurrentHpInternal(10);
        enemy.SetMaxHpInternal(0);
        Check(hero.CurrentHp == 0 && enemy.MaxHp == 0 && enemy.CurrentHp == 0, "no HP floors after leaving");
    }

    static void BackgroundChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var skin = mod.GetType("TrainingGround.SkinBridge", true)!;
        var active = mod.GetType("TrainingGround.Arena", true)!.GetField("_originalProgress", flags)!;
        var refresh = skin.GetField("_refreshBackground", flags)!;
        var read = skin.GetMethod("ReadTrainingBackground", flags)!;
        var write = skin.GetMethod("SetTrainingBackground", flags)!;
        var clear = skin.GetMethod("ResetBackgrounds", flags)!;
        var previous = refresh.GetValue(null);
        string? refreshed = null;
        const string docks = "bg::game::underdocks";
        string? Read(string map)
        {
            object?[] args = [map, null];
            return (bool)read.Invoke(null, args)! ? null : (string?)args[1];
        }
        bool Set(string id)
        {
            object?[] args = [" OVERGROWTH ", id, false];
            return !(bool)write.Invoke(null, args)! && (bool)args[2]!;
        }
        Check(active.GetValue(null) == null, "background isolation starts outside training");
        try
        {
            refresh.SetValue(null, (Action<string>)(id => refreshed = id));
            Check(!Set(docks) && refreshed == null, "regular changes pass through to Skin Changer");
            active.SetValue(null, Blank<ProgressState>());
            Check(Read("overgrowth") == null, "read existing preference before a training override");
            Check(Set(docks) && refreshed == "overgrowth" && Read("Overgrowth") == docks &&
                Read("underdocks") == null, "refresh just the selected map in training");
            Check(Set("__follow__") && Read("overgrowth") == "__follow__", "follow overrides an existing preference temporarily");
            active.SetValue(null, null);
            Check(Read("overgrowth") == null && !Set("__base__"), "ordinary runs never inherit the training overlay");
            clear.Invoke(null, null);
            active.SetValue(null, Blank<ProgressState>());
            Check(Read("overgrowth") == null, "new training session starts clean");
        }
        finally
        {
            active.SetValue(null, null);
            clear.Invoke(null, null);
            refresh.SetValue(null, previous);
        }
    }

    // Replay the catalog's factories without instantiating any Godot nodes.
    static void PreviewCatalogChecks<TTrack>(Type actions)
    {
        var observed = new System.Collections.Generic.List<string>();
        Func<string[], bool, TTrack> factory = (parts, isolated) =>
        {
            observed.Add((isolated ? "+" : "-") + string.Join(",", parts));
            return default!;
        };
        var main = actions.GetMethod("MainClips", BindingFlags.NonPublic | BindingFlags.Static)!;
        string[] Read(string input, string current = "idle_loop")
        {
            observed.Clear();
            var rows = (Array)main.Invoke(null, [input.Split(','), current, factory])!;
            foreach (object row in rows)
                ((Delegate)row.GetType().GetProperty("Create")!.GetValue(row)!).DynamicInvoke();
            return observed.ToArray();
        }
        var auto = Read("attack,shoot,shoot_heavy,walk,stretch,hurt,cast,idle_loop");
        Check(auto.Length == 8 && auto.Contains("-attack") && auto.Contains("+stretch") &&
            auto.Contains("+shoot") && auto.Contains("+shoot_heavy") && auto.Contains("+walk"),
            "use a separate track for discovered actions and alternate skin attacks");
        Check(Read("die_loop,attack_loop3,die_end,attack_start,ignore/hurt,noneed/hurtX,block_wip,unused/hit,fx_beam,test,revive,phase2_transition").Length == 0,
            "skip rig fragments, unused skin assets and incomplete animations");
        const string poses = "站姿/attack,跪姿/attack,趴姿/attack,attack,ignore/hurt";
        foreach (var pose in new[] { "站姿/", "跪姿/", "趴姿/" })
            Check(Read(poses, pose + "idle_loop").Single() == "+" + pose + "attack", "only show active pose " + pose);
        Check(Read(poses).Single() == "+站姿/attack", "pose fallback for a resource-only skin");
        foreach (var death in new[] { "die,die_loop", "die,dead_loop", "die_start,die_loop,die_end",
            "death_start,death,death_end", "die_start,die_end", "wither,dead_loop", "die_devouring",
            "die_puffed", "die_empty", "egg_die", "hidden_die", "plow_end_die" })
            Check(Read(death).Single() == "+" + death, "preview death sequence once on a private copy " + death);
    }

    // Run after the previous scenario has released its player and loaded the game models.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void BehaviorChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var actions = mod.GetType("TrainingGround.Behaviors", true)!;
        BackgroundChecks(mod);
        var catalogChecks = ((Action<Type>)PreviewCatalogChecks<object>).Method.GetGenericMethodDefinition();
        catalogChecks.MakeGenericMethod(actions.GetNestedType("PreviewTrack", BindingFlags.NonPublic)!).Invoke(null, [actions]);
        var modes = actions.GetNestedType("Mode", BindingFlags.NonPublic)!;
        object? Call(string name, params object?[] args) => actions.GetMethod(name, flags)!.Invoke(null, args);
        var arena = mod.GetType("TrainingGround.Arena", true)!;
        var active = arena.GetField("_originalProgress", flags)!;
        var owner = arena.GetField("_owner", flags)!;
        var cm = CombatManager.Instance;
        var field = typeof(CombatManager).GetField("_turnState", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var oldTurn = field.GetValue(cm);
        var testing = MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn;
        Check(active.GetValue(null) == null && owner.GetValue(null) == null, "no stale training player");
        try
        {
            MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn = true;
            var battle = new CombatState();
            var player = Blank<Player>();
            Set(player, "<Creature>k__BackingField", new Creature(player, 50, 50) { CombatState = battle });
            active.SetValue(null, Blank<ProgressState>());
            owner.SetValue(null, player);
            var turn = Activator.CreateInstance(field.FieldType, new object[]{battle})!;
            field.SetValue(cm, turn);
            field.FieldType.GetProperty("IsInProgress")!.SetValue(turn, true);

            MonsterModel Slug()
            {
                var slug = ModelDb.Monster<MegaCrit.Sts2.Core.Models.Monsters.CorpseSlug>().ToMutable();
                battle.AddCreature(battle.CreateCreature(slug, CombatSide.Enemy, null));
                slug.SetUpForCombat();
                slug.RollMove(Array.Empty<Creature>());
                return slug;
            }
            var foe = Slug();
            var other = Slug();
            bool SetMode(string name, MoveState? move = null) =>
                (bool)Call("SetOrder", foe, Enum.Parse(modes, name), move)!;
            var original = foe.NextMove;
            var options = (System.Collections.Generic.List<MoveState>)Call("Choices", foe, original)!;
            Check(options.Count == 3 && options.Contains(original), "all three Corpse Slug moves are available");
            var next = options.Single(m => m.Id == "GLOMP_MOVE");
            Check(SetMode("Once", next) && foe.NextMove == next && Call("Current", other) == null,
                "one-shot choice affects only the selected enemy");
            Check((bool)Call("BeforeMove", foe, Task.CompletedTask)! && Call("Current", foe) == null,
                "one-shot is consumed when the native action starts");
            Check(SetMode("Repeat", original) && foe.NextMove == original, "lock another move");
            foe.MoveStateMachine!.OnMovePerformed(original);
            foe.RollMove(Array.Empty<Creature>());
            Check(foe.NextMove == original, "lock survives the native roll");
            Check(SetMode("Automatic") && foe.NextMove == next, "exact native roll restored on release");
            Check(SetMode("Pause"), "pause a single monster");
            foe.PerformMove().GetAwaiter().GetResult();
            foe.RollMove(Array.Empty<Creature>());
            Check(foe.NextMove == next && Call("Current", foe) != null, "pause preserves the pending move");
            Check(SetMode("Automatic") && Call("Current", foe) == null, "resume normal behavior");
            Check(SetMode("Repeat", original), "relock for a scripted interrupt");
            foe.Creature.StunInternal(_ => Task.CompletedTask, next.Id);
            Check(Call("Current", foe) == null && !SetMode("Once", next) && foe.Creature.IsStunned,
                "mandatory stun overrides a lock");
            Check(Call("ClipName", "attack_double") != null && Call("ClipName", "hurt") != null,
                "skin preview offers attack and hit");
            Check(Equals(Call("ClipName", "die"), "死亡演出") && Equals(Call("ClipName", "skin/Death"), "死亡演出") &&
                Equals(Call("ClipName", "死亡"), "死亡演出"), "standalone skin death clips are selectable");
            Check(Call("ClipName", "die_loop") == null && Call("ClipName", "death-loop") == null &&
                Call("ClipName", "die_devouring") == null, "exclude persistent and scripted death states");
            Check(Equals(Call("ClipName", "Behit"), "受击") && Equals(Call("ClipName", "Idle_Action"), "待机动作") &&
                Equals(Call("ClipName", "Blink"), "眨眼"), "alternate skin skeleton names");
            var solovey = actions.GetNestedType("SoloveyPreview", BindingFlags.NonPublic)!;
            var preferred = (string[])solovey.GetField("Preferred", flags)!.GetValue(null)!;
            var label = solovey.GetMethod("DescribeClip", flags)!;
            Check(preferred.Length == 17 && preferred.Distinct().Count() == 17, "Solovey 0.1.127 combat clip catalog");
            foreach (var id in preferred)
            {
                var entry = (System.Runtime.CompilerServices.ITuple)label.Invoke(null, [id])!;
                Check(entry[0] is string title && title.Length > 0 && title != id, "translated Solovey clip " + id);
                Check((entry[1]?.ToString() == "Death") == (id == "DAMAGE_DIE"), "Solovey death mode " + id);
            }
        }
        finally
        {
            Call("Reset");
            active.SetValue(null, null);
            owner.SetValue(null, null);
            field.SetValue(cm, oldTurn);
            MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn = testing;
        }
    }
}
