using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

internal static partial class Program
{
    static void DeckUndoChecks(Assembly mod, Player player)
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var owner = mod.GetType("TrainingGround.Arena", true)!.GetField("_owner", stat)!;
        var badges = typeof(ModelDb).GetField("_badges", stat)!;
        var previous = owner.GetValue(null);
        var previousBadges = badges.GetValue(null);
        var type = mod.GetType("TrainingGround.TrainingItems", true)!;
        void Clear() => type.GetMethod("ClearDeckUndo", stat)!.Invoke(null, null);
        bool HasUndo() => (bool)type.GetProperty("HasDeckUndo", stat)!.GetValue(null)!;
        try
        {
            badges.SetValue(null, new List<BadgeModel>());
            var p = Player.CreateForNewRun(player.Character, new UnlockState(SaveManager.Instance.Progress), player.NetId);
            var run = RunState.CreateForTest([p], acts: [], seed: "DECKUNDO");
            var battle = new CombatState(runState: run);
            battle.AddPlayer(p);
            battle.AddCreature(battle.CreateCreature(ModelDb.Monster<CorpseSlug>().ToMutable(), CombatSide.Enemy, null));
            p.ResetCombatState();
            var state = p.PlayerCombatState!;
            state.Phase = PlayerTurnPhase.Play;
            state.Energy = 7;
            state.Stars = 9;
            owner.SetValue(null, p);
            Clear();
            object Visit(CombatState room) => Activator.CreateInstance(type, inst, null, [p, room], null)!;
            var edit = Visit(battle);
            void Change(string method, params object?[] args)
            {
                if (type.GetMethod(method, inst)!.Invoke(edit, args) is Task pending)
                    pending.GetAwaiter().GetResult();
            }
            void Undo() => type.GetMethod("UndoCardEdit", inst)!.Invoke(Visit(battle), null);
            var source = run.CreateCard<StrikeIronclad>(p);
            var second = run.CreateCard<StrikeIronclad>(p);
            p.Deck.AddInternal(source);
            p.Deck.AddInternal(second);
            CardModel Link(CardModel c, CardPile pile)
            {
                var copy = battle.CloneCard(c);
                copy.DeckVersion = c;
                pile.AddInternal(copy);
                return copy;
            }
            var hand = Link(source, state.Hand);
            var generated = battle.CreateCard<StrikeIronclad>(p);
            state.Hand.AddInternal(generated);
            var other = Link(second, state.Hand);
            var temporary = Link(second, state.DrawPile);
            temporary.UpgradeInternal();
            temporary.FinalizeUpgradeInternal();
            var discarded = Link(source, state.DiscardPile);
            var exhausted = Link(source, state.ExhaustPile);
            var linked = new[] { source, hand, discarded, exhausted };
            var piles = state.AllPiles.Prepend(p.Deck).ToDictionary(pile => pile, pile => pile.Cards.ToArray());
            bool SamePiles() => piles.All(x => x.Key.Cards.SequenceEqual(x.Value) &&
                x.Value.All(c => !c.HasBeenRemovedFromState && c.Owner == p));

            var plan = mod.GetType("TrainingGround.OpeningOrder", true)!.GetMethod("Selected", stat)!;
            CardModel[] Picks() => (CardModel[])plan.Invoke(null, [p])!;
            Change("ChangeCard", source, 1);
            Change("ToggleOrder", second);
            Undo();
            Check(source.IsUpgraded && Picks().Length == 0 && !HasUndo(), "undo order does not undo a previous upgrade");
            Change("ChangeCard", source, -1);
            Change("ToggleOrder", second);
            Change("ToggleOrder", source);
            Change("ToggleOrder", second);
            Undo();
            Check(Picks().SequenceEqual(new[] { second, source }), "restore numbering of physical duplicates");
            Change("SetOrder", null, "clear");
            Check(Picks().Length == 0 && HasUndo(), "clear custom order");
            Undo();
            Check(Picks().SequenceEqual(new[] { second, source }) && SamePiles(), "undo clear without touching actual piles");
            Change("SetOrder", null, "clear");
            Clear();

            var screen = mod.GetType("TrainingGround.DeckEditing", true)!;
            var mode = screen.GetNestedType("Mode", BindingFlags.NonPublic)!;
            var models = type.GetProperty("Enchantments", stat)!.GetValue(null);
            bool Lit(string action, CardModel c, bool shift = false) =>
                (bool)screen.GetMethod("CanHighlight", stat)!.Invoke(null, [Enum.Parse(mode, action), c, shift, models])!;
            Check(Lit("Upgrade", source) && !Lit("Upgrade", source, true) && !Lit("Downgrade", source) &&
                !Lit("View", source), "only matching deck modes light an unupgraded strike");
            Check(Lit("Enchant", source) && !Lit("Enchant", ModelDb.Card<AscendersBane>().ToMutable()),
                "enchantment mode excludes ineligible curses");
            Change("ChangeCard", source, 1);
            Check(HasUndo() && linked.All(c => c.IsUpgraded), "upgrades create an undo step for linked copies");
            Check(!Lit("Upgrade", source) && Lit("Upgrade", source, true) && Lit("Downgrade", source) &&
                Lit("Upgrade", second), "Shift highlights the upgraded physical card for downgrade");
            Change("ChangeCard", second, -1);
            Undo();
            Check(!HasUndo() && linked.All(c => !c.IsUpgraded) && temporary.IsUpgraded,
                "an invalid edit cannot overwrite undo or downgrade another card's temporary level");
            Change("ChangeCard", source, 1);
            Change("ChangeCard", source, -1);
            Undo();
            Undo();
            Check(linked.All(c => c.IsUpgraded), "only the last successful edit can be undone once");
            var before = piles.Values.SelectMany(pile => pile).ToDictionary(c => c, c => c.CurrentUpgradeLevel);
            Change("UpgradeAll");
            Undo();
            Check(before.All(x => x.Key.CurrentUpgradeLevel == x.Value), "undo all-upgrade restores individual levels");

            Change("SetEnchantment", source, ModelDb.Enchantment<Sharp>(), 4);
            var old = linked.Select(c => c.Enchantment).ToArray();
            Change("SetEnchantment", source, ModelDb.Enchantment<Sharp>(), 8);
            Undo();
            Check(linked.All(c => c.Enchantment is Sharp { Amount: 4 }), "undo numeric enchantment adjustment");
            Change("SetEnchantment", source, ModelDb.Enchantment<TezcatarasEmber>(), 1);
            Undo();
            Check(linked.Select(c => c.Enchantment).SequenceEqual(old) && linked.All(c =>
                c.IsRemovable && c.EnergyCost.GetWithModifiers(CostModifiers.None) == 1 && c.Enchantment!.Card == c),
                "undo enchantment replacement restores cost, keywords and original bindings");
            Change("SetEnchantment", source, null, 0);
            Undo();
            Check(linked.Select(c => c.Enchantment).SequenceEqual(old), "undo clear enchantment");

            Change("ChangeCard", source, 0);
            Check(linked.All(c => c.Pile == null && c.HasBeenRemovedFromState), "delete removes only linked copies");
            void RejectOnce()
            {
                state.Hand.ContentsChanged -= RejectOnce;
                throw new InvalidOperationException("undo observer test");
            }
            state.Hand.ContentsChanged += RejectOnce;
            try { Undo(); }
            catch (TargetInvocationException e) when (e.InnerException?.Message == "undo observer test") { }
            Check(HasUndo() && linked.All(c => c.Pile == null && c.HasBeenRemovedFromState) &&
                state.Hand.Cards.SequenceEqual([generated, other]), "a rejected undo rolls back all piles and remains retryable");
            Undo();
            Check(SamePiles() && hand.DeckVersion == source && !other.IsUpgraded && !generated.IsUpgraded,
                "undo delete restores original objects and pile indices with unrelated cards untouched");
            Change("CopyCard", source);
            var copy = p.Deck.Cards.Last();
            var live = state.AllCards.Single(c => c.DeckVersion == copy);
            Undo();
            Check(SamePiles() && copy.HasBeenRemovedFromState && live.HasBeenRemovedFromState,
                "undo copy retires exactly the extra deck card and hand card");
            Change("GiveCard", ModelDb.Card<StrikeIronclad>(), true);
            Undo();
            Check(SamePiles(), "undo a library grant from another deck visit");
            var filler = new List<CardModel>();
            while (state.Hand.Cards.Count < CardPile.MaxCardsInHand)
            {
                var extra = battle.CreateCard<StrikeIronclad>(p);
                state.Hand.AddInternal(extra);
                filler.Add(extra);
            }
            Change("CopyCard", source);
            var overflow = state.DiscardPile.Cards.Last();
            Check(overflow.DeckVersion == p.Deck.Cards.Last(), "a full hand sends a copied card to discard");
            Undo();
            Check(overflow.HasBeenRemovedFromState && state.DiscardPile.Cards.SequenceEqual([discarded]) &&
                filler.All(c => c.Pile == state.Hand), "undo removes the overflow and keeps unrelated hand cards");
            foreach (var c in filler) state.Hand.RemoveInternal(c);
            Change("ResetDeck");
            Check(!SamePiles(), "reset changed the training deck");
            Undo();
            Check(SamePiles() && linked.Select(c => c.Enchantment).SequenceEqual(old) &&
                p.PlayerCombatState == state && state.Energy == 7 && state.Stars == 9 && temporary.IsUpgraded,
                "undo reset keeps combat resources, all five piles, card identity, upgrades and enchantments");

            Change("ChangeCard", source, -1);
            type.GetMethod("UndoCardEdit", inst)!.Invoke(Visit(new CombatState()), null);
            Check(HasUndo() && !source.IsUpgraded, "a stale screen cannot consume another battle's undo");
            state.Hand.RemoveInternal(generated);
            state.DiscardPile.AddInternal(generated);
            Undo();
            Check(!HasUndo() && !source.IsUpgraded && generated.Pile == state.DiscardPile,
                "a later pile change prevents a stale undo");
            Change("ChangeCard", source, 1);
            state.IncrementTurnNumber();
            Undo();
            Check(!HasUndo() && source.IsUpgraded, "undo expires across turns");
            Change("ChangeCard", source, -1);
            Clear();
            Undo();
            Check(!HasUndo() && !source.IsUpgraded, "leaving the room discards undo");
        }
        finally
        {
            Clear();
            owner.SetValue(null, previous);
            badges.SetValue(null, previousBadges);
        }
    }
}
