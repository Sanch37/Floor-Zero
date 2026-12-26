using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

// Live choices refer to physical deck cards, not IDs or positions in a sorted grid.
// Only the serialized boundary needs indices. Generated combat cards have no slot.
[HarmonyPatch]
internal static class OpeningOrder
{
    private sealed class Plan
    {
        internal CardModel[] Picks = [];
        internal CardModel[] InitialHand = [];
        internal Deal? Opening;
        internal bool Dealt;
    }

    internal sealed class Deal
    {
        internal int[]? Shuffled;
        internal int? DrawCount;
    }

    private static readonly ConditionalWeakTable<Player, Plan> Plans = new();

    internal static void Begin(Player player, Deal deal)
    {
        var plan = Plans.GetOrCreateValue(player);
        plan.Opening = deal;
        plan.InitialHand = [];
        plan.Dealt = false;
    }

    internal static int? HandSize(Player player) =>
        Plans.TryGetValue(player, out var plan) ? plan.Opening?.DrawCount : null;

    internal static CardModel[] Selected(Player player)
    {
        if (!Plans.TryGetValue(player, out var plan) || plan.Picks.Length == 0) return [];
        // Keep detached references in the plan until the next edit so Ctrl+Z
        // after a removal/reset can recover the exact slot of that card.
        var deck = player.Deck.Cards.ToHashSet(ReferenceEqualityComparer.Instance);
        return plan.Picks.Where(deck.Contains).ToArray();
    }

    internal static void Toggle(Player player, CardModel card)
    {
        if (!player.Deck.Cards.Contains(card)) return;
        var picks = Selected(player).ToList();
        if (!picks.Remove(card)) picks.Add(card);
        Plans.GetOrCreateValue(player).Picks = picks.ToArray();
    }

    private static int[] Slots(Player player, IEnumerable<CardModel> sequence)
    {
        var slots = new Dictionary<CardModel, int>(ReferenceEqualityComparer.Instance);
        var deck = player.Deck.Cards;
        for (int i = 0; i < deck.Count; ++i) slots[deck[i]] = i;
        return sequence.Where(slots.ContainsKey).Select(card => slots[card]).Distinct().ToArray();
    }

    internal static int[]? Export(Player player) => Slots(player, Selected(player)) is { Length: > 0 } order ? order : null;

    internal static int[] OpeningSlots(Player player) => Plans.TryGetValue(player, out var plan)
        ? Slots(player, plan.InitialHand) : [];

    private static void Validate(int count, int[]? order)
    {
        if (order != null && (order.Length > count || order.Any(i => (uint)i >= (uint)count) ||
            order.Distinct().Count() != order.Length))
            throw new InvalidDataException(Lang.Text("牌序中有重复或超出牌组范围的位置"));
    }

    internal static void Import(Player player, int[]? indices)
    {
        var deck = player.Deck.Cards;
        Validate(deck.Count, indices);
        Plans.GetOrCreateValue(player).Picks = indices?.Select(i => deck[i]).ToArray() ?? [];
    }

    // Difficulty can insert or remove a particular Ascender's Bane among duplicates.
    internal static int[]? ApplyDeckChange(SerializablePlayer snapshot, int previous, int[]? indices)
    {
        Validate(snapshot.Deck.Count, indices);
        var selected = indices?.Select(i => snapshot.Deck[i]).ToArray();
        Difficulty.ApplyDeckChange(snapshot, previous);
        var result = selected?.Select(card => snapshot.Deck.FindIndex(c => ReferenceEquals(c, card)))
            .Where(index => index >= 0).ToArray();
        return result is { Length: > 0 } ? result : null;
    }

    private static void Arrange(CardPile draw, IReadOnlyList<CardModel> picks)
    {
        if (picks.Count == 0) return;
        var copies = new Dictionary<CardModel, CardModel>(ReferenceEqualityComparer.Instance);
        foreach (var card in draw.Cards)
            if (card.DeckVersion != null && !card.IsDupe && !card.IsClone)
                copies.TryAdd(card.DeckVersion, card);

        for (int i = picks.Count - 1; i >= 0; i--)
            if (copies.TryGetValue(picks[i], out var card)) draw.MoveToTopInternal(card);
    }

    // Keep the real shuffle and all relic hooks, including the RNG consumption.
    // Replaying an opening pins its exact initial shuffle, not later reshuffles.
    [HarmonyPostfix, HarmonyPatch(typeof(CardPile), nameof(CardPile.RandomizeOrderInternal))]
    private static void Shuffled(CardPile __instance, Player player)
    {
        if (!Arena.Active || !ReferenceEquals(player, Arena.Player) ||
            !ReferenceEquals(__instance, player.PlayerCombatState?.DrawPile) ||
            !Plans.TryGetValue(player, out var plan) || plan.Opening == null || plan.Dealt) return;
        if (plan.Opening.Shuffled is { } order)
        {
            var deck = player.Deck.Cards;
            Arrange(__instance, order.Where(i => i < deck.Count).Select(i => deck[i]).ToArray());
        }
        else
        {
            Arrange(__instance, plan.Picks);
            plan.Opening.Shuffled = Slots(player, __instance.Cards.Select(c => c.DeckVersion).OfType<CardModel>());
        }
    }

    // SetupPlayerTurn places innate/bottom cards after the shuffle. At this point
    // the game has also determined the real opening draw count, including relics.
    [HarmonyPrefix, HarmonyPatch(typeof(CardPileCmd), nameof(CardPileCmd.Draw),
        new[] { typeof(PlayerChoiceContext), typeof(decimal), typeof(Player), typeof(bool) })]
    private static void OpeningHand(decimal count, Player player, bool fromHandDraw)
    {
        if (!fromHandDraw || !Arena.Active || !ReferenceEquals(player, Arena.Player) ||
            player.PlayerCombatState is not { TurnNumber: 1 } state ||
            !Plans.TryGetValue(player, out var plan) || plan.Opening == null || plan.Dealt) return;
        plan.Dealt = true;
        var free = Math.Max(0, CardPile.MaxCardsInHand - state.Hand.Cards.Count);
        plan.Opening.DrawCount = (int)Math.Clamp(Math.Ceiling(count), 0, free);
        Arrange(state.DrawPile, plan.Picks);
        // Remember the original deck copies at deal time, even if the player
        // has already played, discarded or replaced cards before pressing Lock.
        plan.InitialHand = state.DrawPile.Cards.Take(plan.Opening.DrawCount.Value)
            .Select(c => c.DeckVersion).OfType<CardModel>().ToArray();
    }
}
