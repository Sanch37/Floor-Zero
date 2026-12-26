using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;

internal static partial class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FormationChecks(Assembly mod, bool things = false)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var rules = mod.GetType("TrainingGround.BattleRules", true)!;
        var active = mod.GetType("TrainingGround.Arena", true)!.GetField("_originalProgress", flags)!;
        var oldActive = active.GetValue(null);
        var oldTest = TestMode.IsOn;
        var create = rules.GetMethod("CreateFormation", flags)!;
        var resolveSeat = rules.GetMethod("InitialSeat", flags)!;
        var sceneControlled = rules.GetMethod("SceneControlsPosition", flags)!;
        object? Seat(Creature c) => resolveSeat.Invoke(null, [c]);
        bool Fixed(Creature c) => (bool)sceneControlled.Invoke(null, [c])!;
        var models = ((IEnumerable<MonsterModel>)rules.GetProperty("Monsters")!.GetValue(null)!)
            .ToDictionary(m => m.Id.Entry);
        EncounterModel Mix(params string[] ids) => (EncounterModel)create.Invoke(null,
            [ids.Select(id => models[id]).ToArray(), NullRunState.Instance])!;
        CombatState Build(EncounterModel encounter)
        {
            var state = new CombatState(encounter);
            foreach (var (monster, slot) in encounter.MonstersWithSlots)
                state.AddCreature(state.CreateCreature(monster, CombatSide.Enemy, slot));
            state.SortEnemiesBySlotName();
            Check(state.Enemies.Select(c => c.Monster).SequenceEqual(encounter.MonstersWithSlots.Select(m => m.Item1)),
                "formation and native turn order agree across mixed slot names");
            return state;
        }
        try
        {
            TestMode.IsOn = true;
            active.SetValue(null, oldActive ?? Blank<ProgressState>());
            const string slug = "CORPSE_SLUG";
            if (things)
            {
                var special = Mix(slug, "THINGS_ABYSSAL_GLAND_TENTACLE", "THINGS_CAVE_GOD_CAPTIVE_CLAW",
                    "THINGS_SUN_CELESTIAL", "THINGS_SUN_CELESTIAL");
                var group = special.MonstersWithSlots;
                var partners = Mix(slug, "QUEEN", "THINGS_GRAVETIDE_SLUG_CORPSE").MonstersWithSlots;
                Check(group.Count(m => m.Item1.Id.Entry == "THINGS_SUN_CELESTIAL" && m.Item2 == "sun_boss") == 2 &&
                    group.Any(m => m.Item1.Id.Entry == "THINGS_ABYSSAL_INKMAW" && m.Item2 == "boss") &&
                    group.Any(m => m.Item1.Id.Entry == "THINGS_CAVE_GOD_BODY" && m.Item2 == "body") &&
                    partners.Any(m => m.Item1.Id.Entry == "THINGS_GRAVETIDE_SLUG" && m.Item2 == "gravetide_slug") &&
                    partners.Any(m => m.Item1 is TorchHeadAmalgam), "cross-mod boss groups retain their own partners and native slots");
                Check(group.Select(m => m.Item1).Distinct(ReferenceEqualityComparer.Instance).Count() == group.Count,
                    "THINGS duplicate selections have independent mutable models");
                var actual = Build(special);
                Check(actual.Enemies.Count == group.Count && actual.Enemies.All(c => c.CurrentHp > 0),
                    "mixed modded bosses create real, living combat creatures");
                Check(!Fixed(actual.Enemies[0]) && actual.Enemies.Where(c => c.Monster!.Id.Entry is
                    "THINGS_ABYSSAL_INKMAW" or "THINGS_CAVE_GOD_BODY" or "THINGS_SUN_CELESTIAL").All(Fixed),
                    "backdrop hitboxes stay attached without locking the ordinary monster next to them");
                foreach (var candidate in models.Keys.Where(id => id.StartsWith("THINGS_", StringComparison.Ordinal)))
                {
                    var mixed = Mix(slug, candidate, slug).MonstersWithSlots;
                    Check(mixed.First().Item1 is CorpseSlug && mixed.Last().Item1 is CorpseSlug &&
                        mixed.Skip(1).Any(entry => entry.Item1.Id.Entry == candidate), "mixed THINGS opening " + candidate);
                }
                return;
            }

            try { Mix(); Check(false, "empty formation must be rejected"); }
            catch (TargetInvocationException ex) { Check(ex.InnerException is InvalidOperationException, "empty rejected before entry"); }
            var solo = Mix("QUEEN");
            Check(solo is QueenBoss && solo.MonstersWithSlots.Count == 2, "single pick still uses native opening");
            var nativeSeats = Build(solo).Enemies.Select(Seat).ToArray();
            Check(nativeSeats.All(s => s != null) && nativeSeats.Distinct().Count() == 2,
                "one pick with an escort yields two distinct placement keys");
            try { Mix(Enumerable.Repeat(slug, 6).ToArray()); Check(false, "six picks must be rejected"); }
            catch (TargetInvocationException ex) { Check(ex.InnerException is InvalidOperationException, "six rejected before entry"); }
            var repeated = Build(Mix(Enumerable.Repeat(slug, 5).ToArray()));
            Check(repeated.Enemies.Count == 5 && repeated.Enemies.Select(c => c.Monster).Distinct(ReferenceEqualityComparer.Instance).Count() == 5 &&
                repeated.Enemies.Select(c => c.CombatId).Distinct().Count() == 5, "five independent duplicate enemies");
            repeated.Enemies[3].SetCurrentHpInternal(1);
            Check(repeated.Enemies.Count(c => c.CurrentHp == 1) == 1, "duplicate HP writes remain independent");
            var positions = repeated.Enemies.Select(Seat).ToArray();
            var replay = Build(Mix(Enumerable.Repeat(slug, 5).ToArray()));
            Check(positions.All(p => p != null) && positions.Distinct().Count() == 5 &&
                  positions.SequenceEqual(replay.Enemies.Select(Seat)),
                "duplicate monsters retain independent stable placement keys across rematches");

            var mixedBosses = Mix(slug, "QUEEN", "CRUSHER", "KIN_FOLLOWER", "QUEEN");
            var roster = Build(mixedBosses);
            Check(mixedBosses is KaiserCrabBoss && roster.Enemies.Select(c => c.Monster!.Id.Entry).SequenceEqual(
                new[] { slug, "TORCH_HEAD_AMALGAM", "QUEEN", "CRUSHER", "ROCKET",
                    "KIN_FOLLOWER", "KIN_PRIEST", "TORCH_HEAD_AMALGAM", "QUEEN" }),
                "the animated crab keeps its backdrop without reordering the selected bosses");
            var pair = typeof(Queen).GetProperty("Amalgam", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Check(roster.Enemies.Where(Fixed).Select(c => c.Monster!.Id.Entry).SequenceEqual(new[] { "CRUSHER", "ROCKET" }),
                "only the emperor crab's two background hitboxes are fixed in a mixed native team");
            pair.SetValue(roster.Enemies[8].Monster, roster.Enemies[1]);
            Check(ReferenceEquals(pair.GetValue(roster.Enemies[8].Monster), roster.Enemies[7]),
                "each queen finds her own companion");
            var crabs = Build(Mix("CRUSHER", "ROCKET", "CRUSHER"));
            Check(crabs.Enemies.Select(c => c.SlotName).SequenceEqual(
                new[] { "crusher", "rocket", "crusher", "rocket", "crusher", "rocket" }) &&
                crabs.Enemies.Select(c => c.Monster).Distinct(ReferenceEqualityComparer.Instance).Count() == 6,
                "repeated background bosses retain both independently targetable arms");

            var segmented = Build(Mix("DECIMILLIPEDE_SEGMENT_FRONT", "DECIMILLIPEDE_SEGMENT_MIDDLE",
                "DECIMILLIPEDE_SEGMENT_BACK", slug));
            for (int i = 0; i < 9; i++)
                Check(segmented.GetTeammatesOf(segmented.Enemies[i]).SequenceEqual(segmented.Enemies.Skip(i / 3 * 3).Take(3)),
                    "each independent three-segment body has a finite HP search and local revival partners");
            Check(segmented.GetTeammatesOf(segmented.Enemies[9]).Count == 10, "ordinary monsters still have all teammates");

            var summoners = Build(Mix("CRUSHER", "OVICOPTER", "LIVING_FOG", "LIVING_FOG"));
            var moving = typeof(MonsterModel).GetProperty(nameof(MonsterModel.IsPerformingMove))!;
            moving.SetValue(summoners.Enemies[2].Monster, true);
            Check(summoners.Encounter is OvicopterNormal && summoners.Encounter.Slots.Contains("egg5"),
                "secondary egg layer can enumerate its own slots");
            moving.SetValue(summoners.Enemies[2].Monster, false);
            moving.SetValue(summoners.Enemies[3].Monster, true);
            Check(summoners.Encounter!.GetNextSlot(summoners) == "bomb1", "secondary fog chooses a bomb slot");
            var bomb = summoners.CreateCreature(models["GAS_BOMB"].ToMutable(), CombatSide.Enemy, "bomb1");
            summoners.AddCreature(bomb);
            Check(Seat(bomb) == null, "summoned units cannot overwrite a starting position");
            Check(summoners.Encounter.GetNextSlot(summoners) != "bomb1", "occupied slots are skipped within the group");
            moving.SetValue(summoners.Enemies[3].Monster, false);
            moving.SetValue(summoners.Enemies[4].Monster, true);
            Check(summoners.Encounter.GetNextSlot(summoners) == "bomb1", "other copies have their own summon slots");
            moving.SetValue(summoners.Enemies[4].Monster, false);

            foreach (var candidate in models.Keys)
            {
                var mixed = Mix(slug, candidate, slug).MonstersWithSlots;
                Check(mixed.First().Item1 is CorpseSlug && mixed.Last().Item1 is CorpseSlug &&
                    mixed.Skip(1).Any(entry => entry.Item1.Id.Entry == candidate),
                    "every native opponent mixes with ordinary enemies " + candidate);
            }
            var pack = rules.GetMethod("PackFormation", flags)!;
            foreach (int count in new[] { 2, 6, 9, 23, 57, 120 })
            {
                var area = new Rect2(-55, -380, 930, 666);
                var bounds = Enumerable.Range(0, count).Select(i => i % 5 == 0 ?
                    new Rect2(-190, -480, 445, 590) : new Rect2(-110, -265, 220, 365)).ToArray();
                var (scale, feet) = ((float, Vector2[]))pack.Invoke(null, [bounds, area])!;
                Check(scale > 0 && scale <= 1 && feet.Length == count, "valid scale for " + count);
                var placed = bounds.Select((box, i) => new Rect2(feet[i] + box.Position * scale, box.Size * scale)).ToArray();
                Check(placed.All(box => area.Grow(.01f).Encloses(box)) &&
                    placed.Select((a, i) => placed.Skip(i + 1).All(b => !a.Grow(-.01f).Intersects(b))).All(ok => ok),
                    "all padded hitboxes inside the room without overlap for " + count);
            }

            active.SetValue(null, null);
            Check(segmented.GetTeammatesOf(segmented.Enemies[0]).Count == 10, "no partner filtering outside training");
            try { Mix(slug, slug); Check(false, "mixing must be disabled outside training"); }
            catch (TargetInvocationException ex) { Check(ex.InnerException is InvalidOperationException, "training-only builder"); }
        }
        finally
        {
            active.SetValue(null, oldActive);
            TestMode.IsOn = oldTest;
        }
    }
}
