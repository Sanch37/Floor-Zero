using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

internal static partial class Program
{
    static void ResetChecks(Assembly mod, Player player)
    {
        var owner = mod.GetType("TrainingGround.Arena", true)!.GetField("_owner", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = owner.GetValue(null);
        var badges = typeof(ModelDb).GetField("_badges", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousBadges = badges.GetValue(null);
        try
        {
            badges.SetValue(null, new System.Collections.Generic.List<BadgeModel>());
            var heroes = (System.Collections.Generic.IEnumerable<CharacterModel>)owner.DeclaringType!
                .GetProperty("Heroes")!.GetValue(null)!;
            foreach (var hero in heroes)
            {
                ExerciseReset(hero, 0);
                ExerciseReset(hero, (int)AscensionLevel.AscendersBane);
            }
        }
        finally
        {
            owner.SetValue(null, previous);
            badges.SetValue(null, previousBadges);
        }

        void ExerciseReset(CharacterModel hero, int level)
        {
            var p = Player.CreateForNewRun(hero, new UnlockState(SaveManager.Instance.Progress), player.NetId);
            var run = RunState.CreateForTest([p], acts: [], ascensionLevel: level, seed: "RESET");
            var battle = new CombatState(runState: run) { RoundNumber = 4 };
            battle.AddPlayer(p);
            var foe = battle.CreateCreature(ModelDb.Monster<CorpseSlug>().ToMutable(), CombatSide.Enemy, null);
            battle.AddCreature(foe);
            p.ResetCombatState();
            var state = p.PlayerCombatState!;
            state.Phase = PlayerTurnPhase.Play;
            state.Energy = 8;
            state.Stars = 3;
            p.AddPotionInternal(ModelDb.AllPotions.First().ToMutable(), silent: true);
            var relics = p.Relics.ToArray();
            var potions = p.Potions.ToArray();
            var hp = p.Creature.CurrentHp;
            var slots = p.MaxPotionCount;
            owner.SetValue(null, p);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
            var type = mod.GetType("TrainingGround.TrainingItems", true)!;
            var items = Activator.CreateInstance(type, flags, null, [p, battle], null)!;
            void Reset() => type.GetMethod("ResetDeck", flags)!.Invoke(items, null);

            var expected = p.Character.StartingDeck.Select(c => c.Id).ToList();
            if (level > 0) expected.Add(ModelDb.Card<AscendersBane>().Id);
            var custom = run.CreateCard<DingyDagger>(p);
            p.Deck.AddInternal(custom, silent: true);
            custom.UpgradeInternal();
            custom.FinalizeUpgradeInternal();
            var old = p.Deck.Cards.ToArray();
            var generated = battle.CreateCard<DingyDagger>(p);
            var extra = battle.CreateCard<DingyDagger>(p);
            var linked = old.Select(c =>
            {
                var copy = battle.CloneCard(c);
                copy.DeckVersion = c;
                return copy;
            }).ToArray();
            state.Hand.AddInternal(linked[0]);
            state.Hand.AddInternal(generated);
            state.Hand.AddInternal(linked[1]);
            state.DiscardPile.AddInternal(linked[2]);
            state.DiscardPile.AddInternal(extra);
            state.ExhaustPile.AddInternal(linked[3]);
            foreach (var c in linked.Skip(4)) state.DrawPile.AddInternal(c);

            int addedOrRemoved = 0, refreshes = 0;
            var snapshot = state.AllPiles.Prepend(p.Deck).ToDictionary(pile => pile, pile => pile.Cards.ToArray());
            foreach (var pile in snapshot.Keys)
            {
                pile.CardAdded += _ => ++addedOrRemoved;
                pile.CardRemoved += _ => ++addedOrRemoved;
            }
            void FailOnce()
            {
                state.DrawPile.ContentsChanged -= FailOnce;
                throw new InvalidOperationException("Reset test failure");
            }
            state.DrawPile.ContentsChanged += FailOnce;
            try { Reset(); }
            catch (TargetInvocationException e) when (e.InnerException?.Message == "Reset test failure") { }
            Check(snapshot.All(x => x.Key.Cards.SequenceEqual(x.Value)) &&
                old.Concat(linked).All(c => c.Owner == p && !c.HasBeenRemovedFromState), "deck reset failure restores every pile");
            p.Deck.ContentsChanged += () => ++refreshes;
            Reset();
            Check(p.Deck.Cards.Select(c => c.Id).SequenceEqual(expected) && p.Deck.Cards.All(c =>
                run.ContainsCard(c) && c.Owner == p && c.FloorAddedToDeck == 1), "reset matches starter deck and ascension");
            Check(old.Concat(linked).All(c => c.HasBeenRemovedFromState && c.Pile == null), "retire old linked cards");
            Check(state.Hand.Cards.Count == 3 && state.Hand.Cards[1] == generated &&
                state.DiscardPile.Cards.SequenceEqual([extra]) && state.ExhaustPile.IsEmpty &&
                state.DrawPile.Cards.Count == expected.Count - 2, "refill linked hand slots only and preserve generated cards");
            Check(p.Deck.Cards.All(card => state.AllCards.Count(c => c.DeckVersion == card &&
                c.Id == card.Id && c.Owner == p && battle.ContainsCard(c)) == 1), "one linked combat card per starter");
            Reset();
            Check(refreshes == 2 && addedOrRemoved == 0 && p.Deck.Cards.Select(c => c.Id).SequenceEqual(expected) &&
                state.AllCards.Count() == expected.Count + 2, "repeated reset stays silent and does not duplicate the curse");
            Check(p.PlayerCombatState == state && state.Energy == 8 && state.Stars == 3 && p.Creature.CurrentHp == hp &&
                p.Relics.SequenceEqual(relics) && p.Potions.SequenceEqual(potions) && p.MaxPotionCount == slots &&
                battle.RoundNumber == 4 && battle.Enemies.Single() == foe && run.AscensionLevel == level,
                "reset preserves battle, resources, inventory and difficulty");

            // Some mods lift the hand limit. A short starter deck cannot refill every slot.
            foreach (var c in state.DrawPile.Cards.ToArray())
            {
                state.DrawPile.RemoveInternal(c, silent: true);
                state.Hand.AddInternal(c, silent: true);
            }
            var overflow = run.CreateCard<DingyDagger>(p);
            p.Deck.AddInternal(overflow, silent: true);
            var live = battle.CloneCard(overflow);
            live.DeckVersion = overflow;
            state.Hand.AddInternal(live, silent: true);
            Reset();
            Check(state.Hand.Cards.Count == expected.Count + 1 && state.Hand.Cards[1] == generated &&
                state.DrawPile.IsEmpty && addedOrRemoved == 0, "short starter deck leaves no phantom hand slots");

            foreach (var c in state.Hand.Cards.Where(c => c.DeckVersion != null).ToArray())
            {
                state.Hand.RemoveInternal(c, silent: true);
                state.DiscardPile.AddInternal(c, silent: true);
            }
            Reset();
            Check(state.Hand.Cards.SequenceEqual([generated]) && state.DrawPile.Cards.Count == expected.Count &&
                addedOrRemoved == 0, "no free draw when the previous hand was entirely generated");
        }
    }
}
