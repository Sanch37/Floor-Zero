using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

internal static partial class Program
{
    private static void OpeningChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var visible = mod.GetType("TrainingGround.StartMenu", true)!.GetMethod("RowWindow", flags)!;
        (int First, int End) Window(int count, int offset) =>
            ((int, int))visible.Invoke(null, [count, offset])!;
        Check(Window(0, 0) == (0, 0) && Window(3, 10000) == (0, 3),
            "a filtered start list forgets the old scroll offset");
        var middle = Window(1000, 5600);
        var last = Window(1000, int.MaxValue);
        Check(middle.First == 99 && middle.End >= 108 && middle.End - middle.First <= 10 &&
            last.End == 1000 && last.First >= 990,
            "a long start list exposes a bounded viewport with off-screen controller neighbors");
        var order = mod.GetType("TrainingGround.OpeningOrder", true)!;
        var arena = mod.GetType("TrainingGround.Arena", true)!;
        var snapshot = mod.GetType("TrainingGround.OpeningSnapshot", true)!;
        var seeds = mod.GetType("TrainingGround.TrainingSeed", true)!;
        var diff = mod.GetType("TrainingGround.Difficulty", true)!;
        var owner = arena.GetField("_owner", flags)!;
        var badges = typeof(ModelDb).GetField("_badges", flags)!;
        var oldOwner = owner.GetValue(null);
        var oldBadges = badges.GetValue(null);
        var oldLevel = diff.GetProperty("Ascension", flags)!.GetValue(null);
        var oldDominions = diff.GetProperty("Dominions", flags)!.GetValue(null);
        var selected = seeds.GetProperty("Selected", flags)!;
        var oldSeed = selected.GetValue(null);
        bool Lock(string? seed) => (bool)seeds.GetMethod("Set", flags)!.Invoke(null, [seed])!;
        bool Rewind(Player target, object checkpoint) =>
            (bool)seeds.GetMethod("RestoreIfMatching", flags)!.Invoke(null, [target, checkpoint])!;
        object? Call(string name, params object?[] args) => order.GetMethod(name, flags)!.Invoke(null, args);
        int[] Export(Player p) => (int[]?)Call("Export", p) ?? [];
        try
        {
            badges.SetValue(null, new List<BadgeModel>());
            var p = Player.CreateForNewRun(ModelDb.Character<Ironclad>(), new UnlockState(SaveManager.Instance.Progress), 1UL);
            owner.SetValue(null, p);
            const string seed = "FL00RZER0";
            var run = RunState.CreateForTest([p], acts: [], seed: seed);
            Check(Lock(" floorzero ") && (string?)selected.GetValue(null) == seed &&
                (string?)seeds.GetProperty("Current", flags)!.GetValue(null) == seed,
                "locking a seed uses the game's case and ambiguous-letter normalization");
            foreach (var bad in new[] { "", "    ", "1234567890123", "a b", "地", "foo_" })
                Check(!Lock(bad) && (string?)selected.GetValue(null) == seed,
                    "an invalid seed keeps the current lock");
            var battle = new CombatState(runState: run);
            battle.AddPlayer(p);
            p.ResetCombatState();
            var state = p.PlayerCombatState!;
            var deck = p.Deck.Cards;
            int[] orderIndices = [2, 1, 0, deck.Count - 1, 3, 4, 5];
            Call("Import", p, orderIndices);
            Check(Export(p).SequenceEqual(orderIndices), "ordered deck indices include distinct copies and later draws");
            foreach (var bad in new[] { new[] { 0, 0 }, new[] { -1 }, new[] { deck.Count } })
            {
                bool refused = false;
                try { Call("Import", p, bad); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { refused = true; }
                Check(refused && Export(p).SequenceEqual(orderIndices), "invalid imported order rejected atomically");
            }
            var removed = deck[1];
            p.Deck.RemoveInternal(removed, silent: true);
            Check(Export(p).SequenceEqual(new[] { 1, 0, deck.Count - 1, 2, 3, 4 }), "removal follows physical copies");
            p.Deck.AddInternal(removed, 1, silent: true);
            Check(Export(p).SequenceEqual(orderIndices), "undo returns the original deck slot");
            var save = p.ToSerializable();
            save.Deck.Insert(1, new() { Id = ModelDb.Card<AscendersBane>().Id, FloorAddedToDeck = 1 });
            diff.GetMethod("Restore", flags)!.Invoke(null, [0, null]);
            var lower = (int[])Call("ApplyDeckChange", save, 10, new[] { 2, 1, 0, 5 })!;
            Check(lower.SequenceEqual(new[] { 1, 0, 4 }), "selected curse removed and neighboring cards stay in order");

            run.Rng.Shuffle.NextInt();
            p.PlayerRng.Rewards.NextInt();
            p.Creature.SetCurrentHpInternal(37);
            var saved = snapshot.GetMethod("Capture", flags)!.Invoke(null, [p])!;
            const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
            var deal = snapshot.GetField("Deal", instance)!.GetValue(saved)!;
            Call("Begin", p, deal);
            int expectedRng = run.Rng.Shuffle.NextInt();
            int expectedPersonalRng = p.PlayerRng.Rewards.NextInt();
            p.PopulateCombatState(run.Rng.Shuffle, battle);
            var draw = state.DrawPile;
            Call("Shuffled", draw, p);
            var shuffled = draw.Cards.Select(c => c.DeckVersion).ToArray();
            Check(shuffled.Take(orderIndices.Length).SequenceEqual(orderIndices.Select(i => deck[i])),
                "pre-draw effects see the ordered physical cards");
            var generated = battle.CreateCard<DingyDagger>(p);
            draw.AddInternal(generated, 0);
            draw.MoveToBottomInternal(draw.Cards[1]);
            var before = draw.Cards.ToArray();
            Call("OpeningHand", 5m, p, false);
            Check(draw.Cards.SequenceEqual(before), "manual draw does not consume the opening");
            Call("OpeningHand", 5m, p, true);
            Check(draw.Cards.Take(7).Select(c => c.DeckVersion).SequenceEqual(orderIndices.Select(i => deck[i])) &&
                draw.Cards[7] == generated && draw.Cards.Count == deck.Count + 1 &&
                (int)Call("HandSize", p)! == 5, "initial deal orders the opening and later draws without deleting generated cards");
            draw.MoveToTopInternal(generated);
            Call("OpeningHand", 7m, p, true);
            Check(draw.Cards[0] == generated, "opening order is applied only once per fight");
            var locked = (int[])Call("OpeningSlots", p)!;
            Check(locked.SequenceEqual(orderIndices.Take(5)), "one-click lock remembers only the first five physical cards");
            Call("Import", p, locked);
            Check(Export(p).SequenceEqual(locked), "locked hand survives slot export");
            Call("Import", p, null);
            p.Creature.SetCurrentHpInternal(16);
            var restored = (Player)snapshot.GetMethod("Restore", instance)!.Invoke(saved, null)!;
            Check(Export(p).Length == 0 && Export(restored).SequenceEqual(orderIndices) &&
                restored.Creature.CurrentHp == 37 && !ReferenceEquals(restored.Deck.Cards[0], deck[0]),
                "opening checkpoint is independent from edits in the running fight");
            var replay = RunState.CreateForTest([restored], acts: [], seed: seed);
            owner.SetValue(null, restored);
            snapshot.GetMethod("RestoreRandomness", instance)!.Invoke(saved, [restored]);
            Check(replay.Rng.Shuffle.NextInt() == expectedRng, "opening replay restores pre-shuffle RNG");
            var combat = new CombatState(runState: replay);
            combat.AddPlayer(restored);
            restored.ResetCombatState();
            Call("Begin", restored, deal);
            restored.PopulateCombatState(replay.Rng.Shuffle, combat);
            var again = restored.PlayerCombatState!.DrawPile;
            again.MoveToTopInternal(again.Cards.Last());
            Call("Shuffled", again, restored);
            Check(again.Cards.Select(c => Array.IndexOf(restored.Deck.Cards.ToArray(), c.DeckVersion))
                .SequenceEqual(shuffled.Select(c => Array.IndexOf(deck.ToArray(), c))), "opening replay preserves the full shuffle including remaining cards");
            var variant = Player.CreateForNewRun(ModelDb.Character<Ironclad>(), new UnlockState(SaveManager.Instance.Progress), 1UL);
            var comparison = RunState.CreateForTest([variant], acts: [], seed: seed);
            owner.SetValue(null, variant);
            variant.Deck.RemoveInternal(variant.Deck.Cards[0], silent: true);
            Call("Import", variant, new[] { 2, 0 });
            Check(Rewind(variant, saved) && comparison.Rng.Shuffle.NextInt() == expectedRng &&
                variant.PlayerRng.Rewards.NextInt() == expectedPersonalRng &&
                variant.Deck.Cards.Count == deck.Count - 1 && Export(variant).SequenceEqual([2, 0]),
                "fixed-seed comparison restores both random streams without overwriting the new player's build or order");
            Check(Rewind(variant, saved) && comparison.Rng.Shuffle.NextInt() == expectedRng &&
                variant.PlayerRng.Rewards.NextInt() == expectedPersonalRng,
                "a fixed seed can rewind the same opening repeatedly");
            Check(Lock("newseed") && !Rewind(variant, saved), "an entered seed ignores a previous opening");
            Check(Lock(null) && selected.GetValue(null) == null && !Rewind(variant, saved),
                "turning seed lock off leaves normal retry random streams alone");
        }
        finally
        {
            Lock((string?)oldSeed);
            diff.GetMethod("Restore", flags)!.Invoke(null, [oldLevel, oldDominions]);
            owner.SetValue(null, oldOwner);
            badges.SetValue(null, oldBadges);
        }
    }
}
