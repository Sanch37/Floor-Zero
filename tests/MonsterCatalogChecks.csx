using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

internal static partial class Program
{
    static void MonsterCatalogChecks(Assembly mod)
    {
        var rules = mod.GetType("TrainingGround.BattleRules", true)!;
        var roster = (IReadOnlyList<MonsterModel>)rules.GetProperty("Monsters")!.GetValue(null)!;
        var catalog = mod.GetType("TrainingGround.MonsterCatalog", true)!;
        var row = catalog.GetNestedType("Row", BindingFlags.NonPublic)!;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var rows = ((IEnumerable)catalog.GetProperty("Rows", flags)!.GetValue(null)!).Cast<object>()
            .Select(item => (
                Monster: (MonsterModel)row.GetProperty("Monster")!.GetValue(item)!,
                Title: (string)row.GetProperty("Title")!.GetValue(item)!,
                Group: (string)row.GetProperty("Group")!.GetValue(item)!,
                Kind: (int)row.GetProperty("Kind")!.GetValue(item)!)).ToArray();
        var byId = rows.ToDictionary(r => r.Monster.Id.Entry);
        Check(roster.Count == rows.Length && roster.All(m => ReferenceEquals(byId[m.Id.Entry].Monster, m)),
            "catalog contains every selectable model exactly once");
        Check(rows.All(r => !string.IsNullOrWhiteSpace(r.Title) && !string.IsNullOrWhiteSpace(r.Group)
            && r.Kind is >= 1 and <= 4), "catalog labels and filters");
        Check(rows.GroupBy(r => r.Group).SelectMany(g => g.OrderBy(r => r.Kind)).SequenceEqual(rows),
            "catalog keeps each group contiguous and orders its filters");
        var native = rows.Where(r => r.Monster.GetType().Assembly == typeof(ModelDb).Assembly).ToArray();
        Check(rows.Take(native.Length).SequenceEqual(native), "native maps before mod groups");
        var groups = native.GroupBy(r => r.Group).ToArray();
        Check(groups.Select(g => g.Count()).SequenceEqual(new[] { 29, 22, 26, 25, 6 }),
            "v0.115 native map and event counts after cross-map deduplication");
        Check(byId["FOGMOG"].Group == groups[0].Key && byId["CUBEX_CONSTRUCT"].Group == groups[0].Key
            && byId["PUNCH_CONSTRUCT"].Group == groups[1].Key && byId["CORPSE_SLUG"].Group == groups[1].Key
            && byId["KNOWLEDGE_DEMON"].Group == groups[2].Key && byId["QUEEN"].Group == groups[3].Key,
            "map order and shared constructors");
        Check(byId["CORPSE_SLUG"].Kind == 1 && byId["WRIGGLER"].Kind == 2 && byId["QUEEN"].Kind == 3,
            "map room priority over alternate event encounters");
        Check(groups[4].All(r => r.Kind == 4) && native.Count(r => r.Kind == 4) == 6 &&
            byId["ARCHITECT"].Kind == 4 && byId["BATTLE_FRIEND_V2"].Kind == 4,
            "events include encounters outside the original bestiary list");
        var resolveMap = rules.GetMethod("BackgroundAct", flags)!;
        var encounterFor = rules.GetMethod("EncounterFor", flags)!;
        string? MapOf(string id)
        {
            var monster = byId[id].Monster;
            var encounter = encounterFor.Invoke(null, [monster]);
            return ((ActModel?)resolveMap.Invoke(null, [monster, encounter]))?.Id.Entry;
        }
        string[] maps = ["OVERGROWTH", "UNDERDOCKS", "HIVE", "GLORY"];
        for (int i = 0; i < maps.Length; ++i)
            foreach (var r in groups[i])
                Check(MapOf(r.Monster.Id.Entry) == maps[i], $"map background for {r.Monster.Id.Entry}");
        Check(MapOf("MYSTERIOUS_KNIGHT") == "HIVE" && Enumerable.Range(1, 3).All(i =>
            MapOf($"BATTLE_FRIEND_V{i}") == "GLORY"), "event backgrounds use their source acts");
        var segments = native.Where(r => r.Monster.Id.Entry.StartsWith("DECIMILLIPEDE_SEGMENT_")).ToArray();
        Check(segments.Select(r => r.Title).Distinct().Count() == 3 &&
            segments.All(r => r.Group == groups[2].Key && r.Kind == 2), "selectable segment rows");

        var supplement = catalog.GetMethod("SupplementGroup", flags)!;
        string GroupOf(string id) => (string)supplement.Invoke(null, [byId[id].Monster])!;
        var events = (string)catalog.GetProperty("EventGroup", flags)!.GetValue(null)!;
        var shown = ModelDb.AllEncounters.SelectMany(e => e.AllPossibleMonsters)
            .Where(m => m.ShouldShowInCompendium).Select(m => m.Id).ToHashSet();
        var missing = native.Where(r => !shown.Contains(r.Monster.Id)).Select(r => r.Monster.Id.Entry).ToHashSet();
        Check(missing.SetEquals(segments.Select(r => r.Monster.Id.Entry).Append("ARCHITECT")),
            "only the Architect and grouped millipede lack individual native bestiary rows");
        Check(events == groups[4].Key && GroupOf("ARCHITECT") == events &&
            GroupOf("FAKE_MERCHANT_MONSTER") == events, "supplement uses the bestiary event heading");
        Check(segments.All(r => GroupOf(r.Monster.Id.Entry) == groups[2].Key) &&
            GroupOf("CORPSE_SLUG") == groups[1].Key, "supplements resolve to the map title");
        var things = rows.Where(r => r.Monster.Id.Entry.StartsWith("THINGS_")).ToArray();
        if (things.Length != 0)
        {
            Check(things.Select(r => r.Group).Distinct().Count() == 1 && things[0].Group.StartsWith("模组 · "),
                "fallback catalog keeps mod grouping independent of native bestiary headings");
            Check(byId["THINGS_SUN_CELESTIAL"].Kind == 3 && byId["THINGS_ABYSSAL_GLAND_TENTACLE"].Kind == 3
                && byId["THINGS_GILDED_SCARAB"].Kind == 4, "THINGS bosses, summons, and event-only combat");
            // The offline fixture loads the THINGS models without running its map patches.
            var hidden = things.Where(r => !r.Monster.ShouldShowInCompendium).Select(r => r.Monster.Id.Entry).ToHashSet();
            Check(hidden.SetEquals(new[] { "THINGS_GRAVETIDE_CORPSE_SLUG", "THINGS_GRAVETIDE_SLUG_CORPSE" }) &&
                hidden.All(id => GroupOf(id) == groups[1].Key), "THINGS hidden slug variants belong to Underdocks");
            Check(GroupOf("THINGS_GILDED_SCARAB") == events, "THINGS event-only scarab belongs to events");
            Check(MapOf("THINGS_GILDED_SCARAB") == "HIVE" && hidden.All(id => MapOf(id) == "UNDERDOCKS")
                && MapOf("THINGS_HANGING_WORM") == "OVERGROWTH", "THINGS supplemental backgrounds");
        }
        Console.WriteLine($"Monster catalog: {rows.Length} rows, {rows.Select(r => r.Group).Distinct().Count()} groups");
    }
}
