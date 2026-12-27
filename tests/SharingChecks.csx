using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Saves.Runs;

internal static partial class Program
{
    static void ShareChecks(Assembly mod, object data, Player player)
    {
        CompareChecks(mod, player);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = mod.GetType("TrainingGround.Presets", true)!;
        var floor = data.GetType().GetProperty("Floor")!;
        var enemy = data.GetType().GetProperty("Enemy")!;
        var lineup = data.GetType().GetProperty("Lineup")!;
        var rules = mod.GetType("TrainingGround.BattleRules", true)!;
        var roster = (IReadOnlyList<MonsterModel>)rules.GetProperty("Monsters")!.GetValue(null)!;
        var first = roster.Single(m => m.Id.Entry == (string)enemy.GetValue(data)!);
        var resolve = type.GetMethod("ResolveLineup", flags)!;
        string[] Ids(object value) => ((MonsterModel[])resolve.Invoke(null, [value])!).Select(m => m.Id.Entry).ToArray();
        string Encode() => (string)type.GetMethod("Encode", flags)!.Invoke(null, [player, first, "训练 甲"])!;
        object Parse(string json) => type.GetMethod("Read", flags)!.Invoke(null, [json])!;
        string Share(object value) => (string)type.GetMethod("Share", flags)!.Invoke(null, [value])!;
        var read = type.GetMethod("Import",flags)!;
        Check(floor.GetValue(data) == null, "ordinary presets don't override the floor");
        Check(lineup.GetValue(data) == null && Ids(data).SequenceEqual([first.Id.Entry]),
            "a null lineup resolves only the primary enemy");
        // Older files omit the property completely. Edit a detached copy for the floor test.
        var oldJson = Encode().Replace(",\"Lineup\":null", "").Replace(",\"DrawOrder\":null", "")
            .Replace(",\"Field\":null", "");
        var header = type.GetNestedType("BuildRow", BindingFlags.NonPublic)!.GetMethod("ReadHeader", flags)!;
        using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            """{"Version":1,"Name":"预设","Enemy":"MOB","Lineup":["MOB","MOB"],"Inventory":{},"Field":"ignored"}""")))
        {
            var row = header.Invoke(null, ["unused.json", stream])!;
            Check((int)Property(row, "Picks") == 2 && (string)Property(row, "Name") == "预设",
                "the menu indexes names and lineup sizes without deserializing players or the battlefield");
        }
        var legacy = Parse(oldJson);
        object Index(string json)
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
            return header.Invoke(null, ["unused.json", stream])!;
        }
        string Caption(object row) => (string)row.GetType().GetMethod("LocalSummary",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(row, null)!;
        var indexed = Index(oldJson);
        Check((int)Property(indexed, "DeckSize") == player.Deck.Cards.Count &&
            (string)Property(indexed, "HeroId") == player.Character.Id.ToString() &&
            Caption(indexed) == (string)type.GetMethod("SummaryText", flags)!.Invoke(null, [legacy])!,
            "lightweight build headers match the localized full-preset summary");
        var missingRow = Index("""
            {"Version":1,"Name":"test","Summary":"saved","Enemy":"MISSING","Inventory":{"character_id":"CHARACTER.IRONCLAD","deck":[{"nested":[1,2]},{"unknown":3}]}}
            """);
        Check(Caption(missingRow) == "saved" && (int)Property(missingRow, "DeckSize") == 2,
            "the index counts top-level cards only and falls back to saved text for unavailable models");
        Check(!oldJson.Contains("\"Lineup\"") && Ids(legacy).SequenceEqual([first.Id.Entry]),
            "a pre-lineup preset still resolves its single enemy");
        floor.SetValue(legacy, 57);
        var code = Share(legacy);
        var result = read.Invoke(null, ["  " + code + "\n"])!;
        var imported = (Player)type.GetMethod("Decode",flags)!.Invoke(null,[result])!;
        Check(Ids(result).SequenceEqual([first.Id.Entry]), "legacy share code imports as a single pick");
        var order = data.GetType().GetProperty("DrawOrder")!;
        Check(order.GetValue(result) == null, "legacy presets leave the deck shuffled");
        var field = data.GetType().GetProperty("Field")!;
        Check(!oldJson.Contains("\"Field\"") && field.GetValue(result) == null,
            "legacy presets leave monster health, positions and behavior at their defaults");
        object Property(object o, string key) => o.GetType().GetProperty(key)!.GetValue(o)!;
        string WithField(string entries) => oldJson[..^1] + ",\"Field\":[" + entries + "]}";
        var entry = """{"Seat":{"Pick":0,"Member":0,"Monster":"MONSTER_ID","Slot":null},"Health":{"Current":71,"Maximum":123},"Position":{"X":12.5,"Y":-4},"Cycle":["GOOP_MOVE","GOOP_MOVE"]}"""
            .Replace("MONSTER_ID", first.Id.Entry);
        var extended = Parse(WithField(entry));
        var fieldResult = read.Invoke(null, [Share(extended)])!;
        var storedField = (Array)field.GetValue(fieldResult)!;
        var target = storedField.GetValue(0)!;
        Check(storedField.Length == 1 && (string)Property(Property(target, "Seat"), "Monster") == first.Id.Entry &&
            (float)Property(Property(target, "Position"), "X") == 12.5f &&
            (int)Property(Property(target, "Health"), "Current") == 71 &&
            (int)Property(Property(target, "Health"), "Maximum") == 123 &&
            ((string[])Property(target, "Cycle")).SequenceEqual(["GOOP_MOVE", "GOOP_MOVE"]),
            "share code keeps the seat, hand-edited position, HP and repeated intent IDs");
        foreach (var invalid in new[] {entry + "," + entry, entry.Replace("\"Pick\":0", "\"Pick\":1"),
            entry.Replace("12.5", "9000"), entry.Replace("71", "124"), entry.Replace("71", "0"),
            entry.Replace("GOOP_MOVE", ""), entry.Replace("\"Y\":-4", "\"Y\":-4,\"CrabOffset\":true")})
        {
            try { Parse(WithField(invalid)); throw new Exception("accepted invalid field " + invalid); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
            { Check(true, "invalid or duplicate field rejected"); }
        }
        // Keep the valid preset used by the independent starting-build case intact.
        var invalidCycle = Parse(WithField(entry));
        var rawEntry = ((Array)field.GetValue(invalidCycle)!).GetValue(0)!;
        rawEntry.GetType().GetProperty("Cycle")!.SetValue(rawEntry, Enumerable.Repeat("GOOP_MOVE", 25).ToArray());
        try { read.Invoke(null, [Share(invalidCycle)]); throw new Exception("accepted invalid cycle length"); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
        { Check(true, "untrusted field data is checked on import"); }
        foreach (var id in new[] { player.Character.Id.Entry, player.Deck.Cards[0].Id.Entry, "FIRE_POTION", "ADROIT" }
            .Concat(player.Relics.Select(r => r.Id.Entry)))
        {
            const string missingId = "TRAINING_TEST_MISSING_MODEL";
            var invalid = Parse(oldJson.Replace(id, missingId));
            try { read.Invoke(null, [Share(invalid)]); throw new Exception("accepted missing content " + id); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException problem &&
                problem.Message.Contains(missingId))
            { Check(true, "missing model ID is actionable on import: " + id); }
        }
        var mixedMissing = Parse(oldJson.Replace(player.Character.Id.Entry, "TEST_MISSING_HERO")
            .Replace("FIRE_POTION", "TEST_MISSING_POTION").Replace("ADROIT", "TEST_MISSING_ENCHANTMENT"));
        enemy.SetValue(mixedMissing, "TEST_MISSING_ENEMY");
        lineup.SetValue(mixedMissing, new[] { "TEST_MISSING_ENEMY", "TEST_MISSING_ENEMY" });
        try { read.Invoke(null, [Share(mixedMissing)]); throw new Exception("accepted incomplete build"); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException issue)
        {
            var missingIds = (string)issue.Data["MissingIds"]!;
            Check(missingIds.Split('\n').Count(s => s.EndsWith("TEST_MISSING_ENEMY")) == 1 &&
                missingIds.Contains("TEST_MISSING_HERO") && missingIds.Contains("TEST_MISSING_POTION") &&
                missingIds.Contains("TEST_MISSING_ENCHANTMENT") && !missingIds.Contains("训练 甲"),
                "the copyable report collects all missing model categories and deduplicates picks without user data");
        }
        var sorted = Parse(Encode());
        int[] pick = [player.Deck.Cards.Count - 1, 0];
        order.SetValue(sorted, pick);
        var sortedResult = read.Invoke(null, [Share(sorted)])!;
        Check(order.GetValue(sortedResult) is int[] actual && actual.SequenceEqual(pick),
            "share code preserves ordered physical copies");
        order.SetValue(sorted, new[] { 0, 0 });
        try { read.Invoke(null, [Share(sorted)]); throw new Exception("accepted repeated deck slot"); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
        { Check(true, "duplicate order slots rejected on import"); }
        Check(floor.GetValue(result) is 57, "manual floor survives export and import");
        Check(code.StartsWith("FZ1-") && imported.Character.Id == player.Character.Id &&
            result.GetType().GetProperty("Name")!.GetValue(result)!.Equals("训练 甲"), "share code and Chinese preset title");
        Check(imported.Deck.Cards.Select(c => (c.Id,c.CurrentUpgradeLevel,c.Enchantment?.Id,c.Enchantment?.Amount))
            .SequenceEqual(player.Deck.Cards.Select(c => (c.Id,c.CurrentUpgradeLevel,c.Enchantment?.Id,c.Enchantment?.Amount))),
            "sharing preserves cards, levels and enchantments");
        Check(imported.Relics.Select(r => r.Id).SequenceEqual(player.Relics.Select(r => r.Id)) &&
            imported.PotionSlots.Select(p => p?.Id).SequenceEqual(player.PotionSlots.Select(p => p?.Id)) &&
            imported.Gold == player.Gold, "sharing preserves relics, potion order and gold");
        foreach (var invalid in new[] { "ordinary clipboard text", "FZ1-abc!", code[..(code.Length / 2)] })
        {
            try { read.Invoke(null, [invalid]); throw new Exception("accepted invalid preset"); }
            catch (TargetInvocationException) { Check(true, "ignore malformed share code"); }
        }

        var kind = rules.GetMethod("Kind", flags)!;
        MonsterModel Pick(RoomType room) => roster.First(m => (RoomType)kind.Invoke(null, [m])! == room);
        var ordinary = Pick(RoomType.Monster);
        var elite = Pick(RoomType.Elite);
        var boss = Pick(RoomType.Boss);
        MonsterModel[] picks = [first, elite, ordinary, boss, boss];
        string[] expected = picks.Select(m => m.Id.Entry).ToArray();
        var current = mod.GetType("TrainingGround.Arena", true)!.GetProperty("Lineup", flags)!;
        var previous = current.GetValue(null);
        var selectedMap = mod.GetType("TrainingGround.Arena", true)!.GetProperty("LineupMap", flags)!;
        var previousMap = selectedMap.GetValue(null);
        var mapId = data.GetType().GetProperty("MapId")!;
        var resolveMap = type.GetMethod("ResolveMap", flags)!;
        ActModel? Map(object build, params MonsterModel[] members) =>
            (ActModel?)resolveMap.Invoke(null, [build, members]);
        var queue = type.GetMethod("QueueField", flags)!;
        var pending = type.GetField("_pendingField", flags)!;
        try
        {
            Check(Map(legacy, first) == null && mapId.GetValue(result) == null, "old presets use the native map fallback");
            foreach (var monster in roster.Where(m => m.Id.Entry is "CUBEX_CONSTRUCT" or "PUNCH_CONSTRUCT"))
            {
                current.SetValue(null, new[] { monster });
                var glory = ModelDb.Acts.Single(a => a.Id.Entry == "GLORY");
                selectedMap.SetValue(null, glory);
                var savedFromBook = Parse((string)type.GetMethod("Encode", flags)!.Invoke(null,
                    [player, monster, "Cross-map"])!);
                var recovery = type.GetMethod("CaptureRecovery", flags)!.Invoke(null,
                    [player, monster, 0, Array.Empty<string>()])!;
                selectedMap.SetValue(null, null);
                Check(Map(savedFromBook, monster) == glory && Map(recovery, monster) == glory &&
                    Map(read.Invoke(null, [Share(savedFromBook)])!, monster) == glory, "single picks retain map on save, recovery and import");
                Check(Map(savedFromBook, monster, monster) == null, "group backgrounds never use a saved single act");
                foreach (string bad in new[] { "HIVE", "MISSING_MAP", "", new string('x', 257) })
                {
                    mapId.SetValue(savedFromBook, bad);
                    Check(Map(savedFromBook, monster) == null &&
                        mapId.GetValue(read.Invoke(null, [Share(savedFromBook)])!) == null,
                        "ignore missing, invalid and unrelated map IDs without losing the preset");
                }
            }
            current.SetValue(null, new[] { first });
            queue.Invoke(null, [fieldResult]);
            Check(pending.GetValue(null) == storedField, "matching opponents receive the preset field once ready");
            current.SetValue(null, picks);
            queue.Invoke(null, [fieldResult]);
            Check(pending.GetValue(null) == null, "changing opening opponents drops stale preset field settings");
            var json = Encode();
            var saved = Parse(json);
            Check(lineup.GetValue(saved) is string[] stored && stored.SequenceEqual(expected),
                "saving preserves all five picks, including repeated monsters and different room types");
            var restored = read.Invoke(null, [Share(saved)])!;
            Check(lineup.GetValue(restored) is string[] ids && ids.SequenceEqual(expected) &&
                Ids(restored).SequenceEqual(expected), "sharing preserves the exact lineup order and multiplicity");
            var single = Parse(json);
            lineup.SetValue(single, new[] { first.Id.Entry });
            Check(Ids(read.Invoke(null, [Share(single)])!).SequenceEqual([first.Id.Entry]),
                "a one-element lineup is valid even with an active multi-monster encounter");

            void Reject(string primary, string[]? invalid, string reason)
            {
                var broken = Parse(json);
                enemy.SetValue(broken, primary);
                lineup.SetValue(broken, invalid);
                var badCode = Share(broken);
                try { read.Invoke(null, [badCode]); throw new Exception("accepted " + reason); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
                {
                    Check(ReferenceEquals(current.GetValue(null), picks) &&
                        picks.Select(m => m.Id.Entry).SequenceEqual(expected) && Ids(restored).SequenceEqual(expected),
                        "rejection leaves active and imported lineups unchanged: " + reason);
                }
            }
            const string missing = "TRAINING_TEST_MISSING_MONSTER";
            var config = type.GetNestedType("StartConfig", BindingFlags.NonPublic)!;
            var start = Activator.CreateInstance(config, [player.Character.Id.Entry,
                new[] {first.Id.Entry, missing, first.Id.Entry}, 4, legacy, null])!;
            object?[] warning = [null];
            var fallback = config.GetMethod("WithAvailableContent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(start, warning)!;
            Check(((string[])Property(fallback, "Enemies")).SequenceEqual([first.Id.Entry, first.Id.Entry]) &&
                ((string[])Property(start, "Enemies")).Length == 3 && (int)Property(fallback, "Level") == 4 &&
                Property(fallback, "Build") == legacy && warning[0] is string note && note.Contains(missing),
                "missing opponent temporarily drops only the bad slot and reports its ID");
            Reject(missing, null, "unavailable legacy opponent");
            Reject(first.Id.Entry, [], "empty lineup");
            Reject(first.Id.Entry, [expected.First(id => id != first.Id.Entry), first.Id.Entry], "primary enemy mismatch");
            Reject(first.Id.Entry, [..expected, missing], "missing monster beyond the fifth slot");
            Reject(first.Id.Entry, [..expected, first.Id.Entry], "six valid opponents");
            string[] tooMany = [..expected, boss.Id.Entry, elite.Id.Entry];
            var oldStart = Activator.CreateInstance(config, [player.Character.Id.Entry, tooMany, 4, legacy, null])!;
            warning[0] = null;
            var limitedStart = config.GetMethod("WithAvailableContent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(oldStart, warning)!;
            Check(((string[])Property(limitedStart, "Enemies")).SequenceEqual(expected) && warning[0] != null &&
                ((string[])Property(oldStart, "Enemies")).Length == 7 && Property(limitedStart, "Build") == legacy,
                "old start keeps the first five, its build and the original record");
            var oldPreset = Parse(oldJson[..^1] + ",\"Lineup\":[\"" + string.Join("\",\"", tooMany) + "\"]" +
                ",\"Field\":[" + entry + "," + entry.Replace("\"Pick\":0", "\"Pick\":5") + "]}");
            var playable = type.GetMethod("ForBattle", flags)!.Invoke(null, [oldPreset])!;
            Check(Ids(playable).SequenceEqual(expected) && ((Array)field.GetValue(playable)!).Length == 1 &&
                ((Array)field.GetValue(oldPreset)!).Length == 2 && ((string[])lineup.GetValue(oldPreset)!).Length == 7,
                "temporary preset copy keeps field settings for retained picks without overwriting originals");
            var limitNote = (string)type.GetProperty("ShortenedLineup", flags)!.GetValue(null)!;
            object StartWith(string[] ids, object build)
            {
                var original = Activator.CreateInstance(config, [player.Character.Id.Entry, ids, 4, build, null])!;
                warning[0] = null;
                return config.GetMethod("WithAvailableContent", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(original, warning)!;
            }
            var missingTail = StartWith([..expected, missing], legacy);
            Check(((string[])Property(missingTail, "Enemies")).SequenceEqual(expected) && Equals(warning[0], limitNote),
                "missing content outside the original five slots does not trigger a mod warning");

            string[] oldIds = [missing, first.Id.Entry, first.Id.Entry, boss.Id.Entry, boss.Id.Entry, elite.Id.Entry];
            string At(int former) => entry.Replace("\"Pick\":0", "\"Pick\":" + former);
            var oldFields = string.Join(",", At(0), At(1), At(2).Replace("\"Current\":71", "\"Current\":73"),
                At(4).Replace("\"Member\":0", "\"Member\":1"), At(5));
            var withMissing = Parse(oldJson[..^1] + ",\"Lineup\":[\"" + string.Join("\",\"", oldIds) +
                "\"],\"Field\":[" + oldFields + "]}");
            enemy.SetValue(withMissing, missing);
            var compact = StartWith(oldIds, withMissing);
            var compactBuild = Property(compact, "Build");
            const BindingFlags member = BindingFlags.Instance | BindingFlags.NonPublic;
            var edits = type.GetNestedType("StartEdits", BindingFlags.NonPublic)!;
            object SaveEdits(object active, object source, string fields) =>
                config.GetMethod("MergeEdits", member)!.Invoke(active, [source, Enum.Parse(edits, fields)])!;
            var originalStart = Activator.CreateInstance(config, [player.Character.Id.Entry, oldIds, 4, withMissing, null])!;
            config.GetProperty("Level")!.SetValue(compact, 9);
            var changedLevel = SaveEdits(compact, originalStart, "Level");
            Check((int)Property(changedLevel, "Level") == 9 && (int)Property(originalStart, "Level") == 4 &&
                ((string[])Property(changedLevel, "Enemies")).SequenceEqual(oldIds) &&
                ReferenceEquals(Property(changedLevel, "Build"), withMissing),
                "changing difficulty does not overwrite absent enemies, legacy slots or unremapped field data");
            var changedEnemies = SaveEdits(compact, originalStart, "Opponents");
            Check(((string[])Property(changedEnemies, "Enemies")).SequenceEqual((string[])Property(compact, "Enemies")) &&
                (int)Property(changedEnemies, "Level") == 4,
                "explicit opponent edits replace the original slots independently of difficulty");
            var missingHero = Activator.CreateInstance(config, ["TEST_MISSING_HERO", new[] { first.Id.Entry }, 11,
                mixedMissing, new[] { "TEST_MISSING_DOMINION" }])!;
            var fallbackHero = config.GetMethod("WithAvailableContent", member)!.Invoke(missingHero, [null])!;
            var changedOnlyEnemies = SaveEdits(fallbackHero, missingHero, "Opponents");
            Check((string)Property(changedOnlyEnemies, "Hero") == "TEST_MISSING_HERO" &&
                ReferenceEquals(Property(changedOnlyEnemies, "Build"), mixedMissing) &&
                ((string[])Property(changedOnlyEnemies, "Dominions")).Single() == "TEST_MISSING_DOMINION" &&
                ReferenceEquals(SaveEdits(fallbackHero, missingHero, "All"), fallbackHero),
                "fallback character, build and dominion only replace stored choices on explicit edits or reset");
            var survivors = new[] { first, first, boss, boss };
            var survivingIds = survivors.Select(m => m.Id.Entry).ToArray();
            Check(((string[])Property(compact, "Enemies")).SequenceEqual(survivingIds) &&
                Ids(compactBuild).SequenceEqual(survivingIds) && warning[0] is string both &&
                both.Contains(limitNote) && both.Contains(missing),
                "a missing first slot never pulls a sixth opponent into the old default start");
            var compactField = (Array)field.GetValue(compactBuild)!;
            object SeatAt(int index) => Property(compactField.GetValue(index)!, "Seat");
            Check(compactField.Length == 3 && (int)Property(SeatAt(0), "Pick") == 0 &&
                (int)Property(SeatAt(1), "Pick") == 1 && (int)Property(SeatAt(2), "Pick") == 3 &&
                (int)Property(SeatAt(2), "Member") == 1 &&
                (int)Property(Property(compactField.GetValue(1)!, "Health"), "Current") == 73 &&
                (float)Property(Property(compactField.GetValue(2)!, "Position"), "X") == 12.5f &&
                ((string[])Property(compactField.GetValue(2)!, "Cycle")).Length == 2,
                "original slots preserve duplicates, companions, HP, positions and intent loops");
            current.SetValue(null, survivors);
            queue.Invoke(null, [compactBuild]);
            Check(pending.GetValue(null) == compactField && ((Array)field.GetValue(withMissing)!).Length == 5 &&
                ((string[])lineup.GetValue(withMissing)!).SequenceEqual(oldIds) &&
                (string)enemy.GetValue(withMissing)! == missing, "only the temporary start receives the compacted field");
            var separate = Property(StartWith(oldIds, extended), "Build");
            queue.Invoke(null, [separate]);
            Check(ReferenceEquals(separate, extended) && pending.GetValue(null) == null,
                "a separately chosen build keeps its own field when the starting opponents differ");
            current.SetValue(null, picks);
            Reject(first.Id.Entry, [first.Id.Entry, ""], "empty monster ID");
            Reject(first.Id.Entry, [first.Id.Entry, null!], "null monster ID");
            Check(Ids(saved).SequenceEqual(expected) && floor.GetValue(data) == null &&
                lineup.GetValue(data) == null && Ids(data).SequenceEqual([first.Id.Entry]),
                "share checks preserve both original preset records");
        }
        finally { queue.Invoke(null, [null]); current.SetValue(null, previous); selectedMap.SetValue(null, previousMap); }
    }

    static void CompareChecks(Assembly mod, Player player)
    {
        var describe = mod.GetType("TrainingGround.BuildDifference", true)!
            .GetMethod("Describe", BindingFlags.Static | BindingFlags.NonPublic)!;
        var a = player.ToSerializable();
        string Compare(SerializablePlayer b, int[]? x = null, int[]? y = null) =>
            (string)describe.Invoke(null, [a, x, b, y])!;
        var same = Compare(player.ToSerializable());
        var shuffled = player.ToSerializable();
        shuffled.Deck.Reverse();
        int tail = a.Deck.Count - 1;
        Check(Compare(shuffled, [0, 1], [tail, tail - 1]) == same,
            "A/B comparison ignores physical deck reordering when selected card variants are the same");
        var duplicates = a.Deck.Select((c, i) => (card: c, index: i)).GroupBy(x =>
            (x.card.Id, x.card.CurrentUpgradeLevel, x.card.Enchantment?.Id, x.card.Enchantment?.Amount))
            .First(g => g.Count() > 1).Select(x => x.index).ToArray();
        Check(Compare(player.ToSerializable(), [duplicates[0]], [duplicates[1]]) == same,
            "duplicate starting cards don't cause a false difference");
        var updated = player.ToSerializable();
        updated.Deck[duplicates[0]].CurrentUpgradeLevel++;
        Check(Compare(updated) != same, "one upgrade among duplicate cards is visible");
        updated = player.ToSerializable();
        updated.Deck.First(c => c.Enchantment != null).Enchantment!.Amount++;
        Check(Compare(updated) != same, "an enchantment amount change is visible");
        updated = player.ToSerializable();
        updated.Deck.RemoveAt(duplicates[0]);
        Check(Compare(updated) != same, "duplicate card count change is visible");
        updated = player.ToSerializable();
        updated.Potions.Clear();
        Check(Compare(updated) != same, "missing potions appear in the slot comparison");
        updated = player.ToSerializable();
        updated.Relics.Clear();
        Check(Compare(updated) != same, "missing relics appear in the slot comparison");
        Check(Compare(player.ToSerializable(), [0], null) != same,
            "a fixed first draw differs from a random opening");
    }

    static void CameraChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var view = mod.GetType("TrainingGround.StageView", true)!;
        float Zoom(float zoom,float steps) => (float)view.GetMethod("ZoomAfter",flags)!.Invoke(null,[zoom,steps])!;
        Check(Zoom(1,100) == 4f && Zoom(1,-100) == .45f &&
            Math.Abs(Zoom(Zoom(1,1),-1) - 1f) < .0001f, "bounded reversible wheel zoom");
        var point = new Vector2(310,545);
        var pivot = new Vector2(895,488);
        var offset = (Vector2)view.GetMethod("ZoomOffset",flags)!.Invoke(null,[point,pivot,2f])!;
        Check(pivot + offset + (point - pivot)*2 == point, "zoom at pointer with nonzero encounter pivot");
    }
}
