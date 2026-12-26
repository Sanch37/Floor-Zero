using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.TestSupport;

namespace TrainingGround;

internal sealed partial class TrainingItems
{
    internal string ResetDeck()
    {
        if (!Current || player.PlayerCombatState is not { } state) return Lang.Text("当前没有可重置的训练牌组");
        var hand = TestMode.IsOn ? null : NCombatRoom.Instance?.Ui.Hand;
        if (!state.PlayPile.IsEmpty || (!TestMode.IsOn && (hand == null || hand.IsInCardSelection || hand.InCardPlay)))
            return Lang.Text("请等出牌或选牌结束后再重置");

        var run = player.RunState;
        var before = state.AllPiles.Prepend(player.Deck)
            .Where(p => p == player.Deck || p == state.DrawPile || p.Cards.Any(c => c.DeckVersion != null))
            .ToDictionary(p => p, p => p.Cards.ToArray());
        var slots = state.Hand.Cards.Select((card, index) => (card, index))
            .Where(x => x.card.DeckVersion != null).ToArray();
        var holders = slots.Select(x => hand?.GetCardHolder(x.card) as NHandCardHolder).ToArray();
        if (hand != null && holders.Any(h => h?.CardNode == null)) return Lang.Text("请等手牌动画结束后再重置");
        var nodes = holders.Select(h => h?.CardNode).ToArray();

        var fresh = new List<CardModel>();
        var copies = new List<CardModel>();
        var displayed = before.ToDictionary(x => x.Key, x => x.Value.Length);
        int fill = slots.Length;
        try
        {
            // Match Player.PopulateStartingDeck and RunState.CreateForNewRun.
            // In particular, modded AfterCreated callbacks can see the entire deck.
            foreach (var source in player.Character.StartingDeck)
            {
                var card = source.ToMutable();
                card.FloorAddedToDeck = 1;
                fresh.Add(card);
                run.AddCard(card, player);
            }
            player.Deck.Clear(silent: true);
            foreach (var card in fresh) player.Deck.AddInternal(card, silent: true);
            foreach (var card in fresh) card.AfterCreated();
            if (new AscensionManager(run.GameMode, run.AscensionLevel).HasLevel(AscensionLevel.AscendersBane))
            {
                var curse = run.CreateCard<AscendersBane>(player);
                fresh.Add(curse);
                curse.FloorAddedToDeck = 1;
                player.Deck.AddInternal(curse, silent: true);
            }

            foreach (var card in fresh)
            {
                var copy = battle.CloneCard(card);
                copies.Add(copy);
                copy.DeckVersion = card;
            }

            // No shuffle, discard, draw or acquisition hooks. Leave generated cards
            // in their original piles and avoid advancing the run's RNG streams.
            var replacement = copies.ToArray();
            Random.Shared.Shuffle(replacement);
            foreach (var (pile, cards) in before)
                if (pile != player.Deck)
                    foreach (var card in cards)
                        if (card.DeckVersion != null) pile.RemoveInternal(card, silent: true);
            fill = Math.Min(slots.Length, replacement.Length);
            for (int i = 0; i < fill; ++i)
                state.Hand.AddInternal(replacement[i], slots[i].index, silent: true);
            for (int i = fill; i < replacement.Length; ++i)
                state.DrawPile.AddInternal(replacement[i], silent: true);

            // Reuse the native hand holders, including their focus and position.
            // ModelChanged rebinds the holder's upgrade and cost subscriptions.
            for (int i = 0; i < fill; ++i) Rebind(holders[i], replacement[i]);
            // Keep detached nodes until every observer has accepted the reset.
            for (int i = fill; i < slots.Length && hand != null; ++i)
                hand.Remove(slots[i].card);
            PublishLayout(displayed);
        }
        catch
        {
            foreach (var (pile, cards) in before)
            {
                if (pile.Cards.SequenceEqual(cards)) continue;
                pile.Clear(silent: true);
                foreach (var card in cards) pile.AddInternal(card, silent: true);
            }
            foreach (var copy in copies) if (battle.ContainsCard(copy)) battle.RemoveCard(copy);
            foreach (var card in fresh) if (run.ContainsCard(card)) run.RemoveCard(card);
            for (int i = 0; i < fill; ++i) Rebind(holders[i], slots[i].card);
            for (int i = fill; i < slots.Length && hand != null; ++i)
                if (hand.GetCardHolder(slots[i].card) == null) hand.Add(nodes[i]!, slots[i].index);
            PublishLayout(displayed);
            throw;
        }

        for (int i = fill; i < slots.Length; ++i) nodes[i]?.QueueFreeSafely();
        // As in CardModel.RemoveFromState, keep owners available to combat history.
        foreach (var (pile, cards) in before)
            foreach (var card in cards)
                if (pile == player.Deck || card.DeckVersion != null) card.HasBeenRemovedFromState = true;
        RememberLayout(Lang.Text("重置卡组"), before, fresh.Concat(copies).Concat(before.SelectMany(pair =>
            pair.Value.Where(c => pair.Key == player.Deck || c.DeckVersion != null))));
        return Lang.Fmt($"已恢复初始牌组，共 {fresh.Count} 张");

        static void Rebind(NHandCardHolder? holder, CardModel card)
        {
            if (holder == null || holder.CardModel == card) return;
            holder.ReassignToCard(card, PileType.Hand, null, ModelVisibility.Visible);
            holder.UpdateCard();
        }
    }

    private void PublishLayout(Dictionary<CardPile, int> displayed)
    {
        SpecialResources.CardsChanged(player);
        foreach (var pile in displayed.Keys) pile.InvokeContentsChanged();
        // The deck counter reads the full count. Combat counters advance
        // one step per finished notification and clamp at the actual size.
        if (displayed.ContainsKey(player.Deck)) player.Deck.InvokeCardRemoveFinished();
        foreach (var pile in displayed.Keys)
        {
            if (pile == player.Deck || pile.Type == PileType.Hand) continue;
            int count = pile.Cards.Count;
            while (displayed[pile] < count) { ++displayed[pile]; pile.InvokeCardAddFinished(); }
            while (displayed[pile] > count) { --displayed[pile]; pile.InvokeCardRemoveFinished(); }
        }
    }
}
