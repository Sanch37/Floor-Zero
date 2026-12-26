using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.TestSupport;

namespace TrainingGround;

internal sealed partial class TrainingItems
{
    private sealed record UndoStep(TrainingItems Session, string Label, Func<bool> Valid, Action Restore);
    private static UndoStep? _lastEdit;
    internal static void ClearDeckUndo() => _lastEdit = null;
    internal static object? LastDeckEdit => _lastEdit;
    internal static bool HasDeckUndo => _lastEdit is { } edit && edit.Session.Current && edit.Valid();

    private Dictionary<CardPile, CardModel[]> Layout() => player.PlayerCombatState!.AllPiles.Prepend(player.Deck)
        .ToDictionary(p => p, p => p.Cards.ToArray());

    // Only the immediately preceding edit is reversible. Keep the actual objects:
    // serializing would discard temporary costs, statuses, and deck-copy identity.
    private void Remember(string label, Action restore)
    {
        if (!Current || player.PlayerCombatState is not { } state) return;
        var turn = state.TurnNumber;
        int round = battle.RoundNumber;
        var last = CombatManager.Instance.History.Entries.LastOrDefault();
        var piles = Layout();
        var order = OpeningOrder.Selected(player);
        var cards = piles.Values.SelectMany(p => p).Select(c => (Card: c, c.DeckVersion, c.CurrentUpgradeLevel,
            c.Enchantment, Amount: c.Enchantment?.Amount, Status: c.Enchantment?.Status)).ToArray();
        _lastEdit = new UndoStep(this, label, () =>
            ReferenceEquals(player.PlayerCombatState, state) && state.TurnNumber == turn && battle.RoundNumber == round &&
            ReferenceEquals(CombatManager.Instance.History.Entries.LastOrDefault(), last) &&
            order.SequenceEqual(OpeningOrder.Selected(player), ReferenceEqualityComparer.Instance) &&
            piles.All(p => p.Key.Cards.SequenceEqual(p.Value)) && cards.All(c =>
                c.Card.DeckVersion == c.DeckVersion && c.Card.CurrentUpgradeLevel == c.CurrentUpgradeLevel &&
                c.Card.Enchantment == c.Enchantment && c.Enchantment?.Amount == c.Amount && c.Enchantment?.Status == c.Status),
            restore);
    }

    internal void ToggleOrder(CardModel card)
    {
        if (!Current || !player.Deck.Cards.Contains(card)) return;
        var before = OpeningOrder.Export(player);
        OpeningOrder.Toggle(player, card);
        Remember(Lang.Text("调整牌序"), () => OpeningOrder.Import(player, before));
    }

    internal void SetOrder(int[]? order, string label)
    {
        if (!Current) return;
        var before = OpeningOrder.Export(player);
        if ((before ?? []).SequenceEqual(order ?? [])) return;
        OpeningOrder.Import(player, order);
        Remember(label, () => OpeningOrder.Import(player, before));
    }

    internal string UndoCardEdit()
    {
        if (!Current || _lastEdit is not { } edit || !edit.Session.Current) return Lang.Text("没有可撤销的牌组编辑");
        if (!edit.Valid())
        {
            ClearDeckUndo();
            return Lang.Text("战斗已有变化，无法撤销");
        }
        var hand = TestMode.IsOn ? null : NCombatRoom.Instance?.Ui.Hand;
        if (!player.PlayerCombatState!.PlayPile.IsEmpty ||
            (!TestMode.IsOn && (hand == null || hand.IsInCardSelection || hand.InCardPlay)))
            return Lang.Text("请等出牌或选牌结束后再撤销");
        ClearDeckUndo();
        try { edit.Restore(); }
        catch
        {
            if (_lastEdit == null && edit.Session.Current && edit.Valid()) _lastEdit = edit;
            throw;
        }
        return Lang.Text("已撤销") + edit.Label;
    }

    private void RememberLevels(Dictionary<CardModel, int> levels, string label)
    {
        var changed = levels.Where(x => x.Key.CurrentUpgradeLevel != x.Value).ToDictionary();
        if (changed.Count == 0) return;
        Remember(label, () =>
        {
            var reverse = changed.Keys.ToDictionary(c => c, c => c.CurrentUpgradeLevel);
            try { Restore(changed); }
            catch { Restore(reverse); throw; }
        });

        static void Restore(Dictionary<CardModel, int> targets)
        {
            foreach (var (card, level) in targets)
            {
                if (card.CurrentUpgradeLevel > level)
                    card.DowngradeInternal(card.CurrentUpgradeLevel - level);
                else if (card.CurrentUpgradeLevel < level)
                {
                    card.UpgradeInternal();
                    card.FinalizeUpgradeInternal();
                }
            }
            RefreshEdited(targets.Keys);
        }
    }

    private void RememberEnchantments(List<Edit> edits, CardModel[] cards)
    {
        if (!edits.Any(e => e.Changed)) return;
        Remember(Lang.Text("附魔编辑"), () =>
        {
            var reverse = cards.Select(c => new Edit(c)).ToArray();
            try
            {
                foreach (var e in edits) e.Restore();
                RefreshEdited(cards);
            }
            catch
            {
                foreach (var e in reverse) e.Restore();
                RefreshEdited(cards);
                throw;
            }
        });
    }

    private static void RefreshEdited(IEnumerable<CardModel> cards)
    {
        foreach (var pile in cards.Select(c => c.Pile).Distinct()) pile?.InvokeContentsChanged();
        if (TestMode.IsOn || NCombatRoom.Instance?.Ui.Hand is not { } hand) return;
        foreach (var c in cards)
            if (c.Pile?.Type == PileType.Hand && hand.GetCardHolder(c) is NHandCardHolder holder)
                holder.UpdateCard();
    }

    private void RememberLayout(string label, Dictionary<CardPile, CardModel[]> before, IEnumerable<CardModel> edited)
    {
        if (!Current) return;
        var affected = edited.ToHashSet();
        var changed = before.Where(p => !p.Key.Cards.SequenceEqual(p.Value)).ToDictionary();
        if (changed.Count == 0) return;
        // A grant hook may also change another card. Do not rewind unrelated work.
        if (changed.Any(p => !p.Key.Cards.Where(c => !affected.Contains(c))
                .SequenceEqual(p.Value.Where(c => !affected.Contains(c)))))
        {
            ClearDeckUndo();
            return;
        }
        Remember(label, () => RestoreLayout(changed));
    }

    private void RestoreLayout(Dictionary<CardPile, CardModel[]> desired)
    {
        var state = player.PlayerCombatState!;
        var original = desired.Keys.ToDictionary(p => p, p => p.Cards.ToArray());
        var displayed = original.ToDictionary(x => x.Key, x => x.Value.Length);
        var hand = TestMode.IsOn || !desired.ContainsKey(state.Hand) ? null : NCombatRoom.Instance?.Ui.Hand;
        var outgoing = new Dictionary<CardModel, NCard>();
        var incoming = new Dictionary<CardModel, NCard>();
        if (desired.SelectMany(p => p.Value).Any(c => !ReferenceEquals(c.Owner, player)))
            throw new InvalidOperationException("Card owner changed during the edit");
        if (hand != null)
        {
            foreach (var c in original[state.Hand].Except(desired[state.Hand]))
                outgoing.Add(c, hand.GetCard(c) ?? throw new InvalidOperationException("Missing hand card"));
        }

        try
        {
            Place(desired);
            if (hand != null)
            {
                foreach (var c in outgoing.Keys) hand.Remove(c);
                foreach (var c in desired[state.Hand].Except(original[state.Hand]))
                {
                    var node = NCard.Create(c) ?? throw new InvalidOperationException("Missing restored card");
                    incoming.Add(c, node);
                    NCombatRoom.Instance!.Ui.AddChildSafely(node);
                    node.GlobalPosition = hand.GetGlobalRect().GetCenter();
                    hand.Add(node, Array.IndexOf(desired[state.Hand], c)).UpdateCard();
                }
            }
            PublishLayout(displayed);
        }
        catch
        {
            Place(original);
            if (hand != null)
            {
                foreach (var (c, node) in incoming)
                {
                    if (hand.GetCardHolder(c) != null) hand.Remove(c);
                    node.QueueFreeSafely();
                }
                foreach (var (c, node) in outgoing)
                    if (hand.GetCardHolder(c) == null)
                        hand.Add(node, Array.IndexOf(original[state.Hand], c)).UpdateCard();
            }
            PublishLayout(displayed);
            throw;
        }
        foreach (var node in outgoing.Values) node.QueueFreeSafely();

        static void Place(Dictionary<CardPile, CardModel[]> target)
        {
            // Survivors stay in their own piles, with their subscriptions intact.
            // RemoveFromState keeps card ownership for history, and only marks a flag.
            foreach (var (pile, cards) in target)
            {
                foreach (var c in pile.Cards.Except(cards).ToArray())
                {
                    pile.RemoveInternal(c, silent: true);
                    c.HasBeenRemovedFromState = true;
                }
                for (int i = 0; i < cards.Length; ++i)
                {
                    if (i < pile.Cards.Count && pile.Cards[i] == cards[i]) continue;
                    cards[i].HasBeenRemovedFromState = false;
                    pile.AddInternal(cards[i], i, silent: true);
                }
            }
        }
    }
}
