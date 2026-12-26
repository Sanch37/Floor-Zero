using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Enchantments;

namespace TrainingGround;

internal sealed partial class TrainingItems
{
    internal static IReadOnlyList<EnchantmentModel> Enchantments => ModelDb.All
        .OfType<EnchantmentModel>().Where(Offered).OrderBy(e => e.Id.Entry, StringComparer.Ordinal).ToArray();

    private static bool Offered(EnchantmentModel e) => !e.IsMock && e is not DeprecatedEnchantment;

    // Sharp, Swift, etc. have an editable value even though a second application
    // is forbidden. Always set the requested value, never add it to the old one.
    internal static bool CanAdjustAmount(EnchantmentModel enchantment) =>
        enchantment.ShowAmount || enchantment.IsStackable;

    // Reconstruct the bare card once per picker, even with many installed enchantments.
    // If a modded card can't be reconstructed, don't offer an unsafe replacement.
    private static CardModel? Candidate(CardModel card)
    {
        try { return card.Enchantment == null ? card : WithoutEnchantment(card); }
        catch (Exception) { return null; }
    }

    internal static IEnumerable<EnchantmentModel> ChoicesFor(CardModel card)
    {
        var candidate = Candidate(card);
        return Enchantments.Where(e => Compatible(card, candidate, e));
    }

    internal static bool CanEnchant(CardModel card, EnchantmentModel enchantment) =>
        Compatible(card, Candidate(card), enchantment);

    private static bool Compatible(CardModel card, CardModel? candidate, EnchantmentModel enchantment)
    {
        try
        {
            if (candidate == null || !Offered(enchantment)) return false;
            // Inky.OnPlay passes the selected enemy to PowerCmd without a null check.
            if (enchantment is Inky && card.TargetType is not (TargetType.AnyEnemy or TargetType.AllEnemies))
                return false;
            if (enchantment is TezcatarasEmber or SlumberingEssence or Slither &&
                (card.EnergyCost.CostsX || card.EnergyCost.Canonical < 0)) return false;

            // A detached card has no pile, so repeat the deck-only check in CanEnchant.
            return !(card.Pile?.Type == PileType.Deck && candidate.Keywords.Contains(CardKeyword.Unplayable)) &&
                enchantment.CanonicalInstance.CanEnchant(candidate);
        }
        catch (Exception) { return false; }
    }

    internal static EnchantmentModel PreviewEnchantment(CardModel card, EnchantmentModel choice, int amount)
    {
        // Calculated descriptions (e.g. Adroit's block) need a bound card and final
        // values. Never call OnEnchant, register a card or change the actual deck.
        var detached = card.Enchantment == null ? (CardModel)card.ClonePreservingMutability() : WithoutEnchantment(card);
        var preview = choice.ToMutable();
        preview.ApplyInternal(detached, amount);
        preview.RecalculateValues();
        return preview;
    }

    internal string SetEnchantment(CardModel card, EnchantmentModel? enchantment, int amount)
    {
        if (!Current || player.PlayerCombatState == null || !ReferenceEquals(card.Pile, player.Deck))
            return Lang.Text("这张牌已不在牌组中");
        if (amount == 0) enchantment = null;
        var cards = CombatCopies().Where(c => ReferenceEquals(c.DeckVersion, card) && c.Id == card.Id)
            .Append(card).ToArray();
        var edits = new List<Edit>();
        try
        {
            if (enchantment != null)
            {
                if (amount < 0) return Lang.Text("附魔数值不能为负数");
                enchantment = enchantment.CanonicalInstance;
                if (!cards.All(c => CanEnchant(c, enchantment))) return Lang.Text("这张牌无法使用该附魔");
                amount = CanAdjustAmount(enchantment) ? Math.Min(amount, 99) : 1;
                // UpgradeBy(negative) permanently clips existing absolute cost modifiers.
                if (enchantment is TezcatarasEmber && cards.Any(c => c.EnergyCost.HasLocalModifiers))
                    return Lang.Text("这张牌有临时费用变化，请稍后再试");
            }
            else if (cards.All(c => c.Enchantment == null)) return Lang.Text("这张牌没有附魔");

            // Update combat copies first. Only a successful deck enchantment is recorded
            // in the native map history. Keep the old objects in case any hook rejects it.
            foreach (var target in cards)
            {
                var edit = new Edit(target);
                edits.Add(edit);
                edit.Apply(enchantment, amount);
            }
        }
        catch (Exception)
        {
            bool restored = true;
            for (int i = edits.Count - 1; i >= 0; --i)
            {
                try { edits[i].Restore(); }
                catch (Exception) { restored = false; }
            }
            return restored ? Lang.Text("无法调整附魔，已保留原附魔") : Lang.Text("附魔恢复失败，请重开训练战斗");
        }
        RememberEnchantments(edits, cards);
        RefreshEdited(cards);
        return enchantment == null ? Lang.Text("已移除附魔") : Lang.Text("已设置附魔");
    }

    // ClearEnchantment only unbinds the model. Several enchantments also write to
    // the card itself (Goopy, SoulsPower, Steady, RoyallyApproved and the Ember).
    // Keep just their changes so other effects received in combat survive removal.
    private sealed class Values(CardModel card)
    {
        internal readonly int Level = card.CurrentUpgradeLevel;
        internal readonly HashSet<CardKeyword> Keywords = new(card.GetKeywordsWithSources(KeywordSources.Local));
        internal int Cost = card.EnergyCost.GetWithModifiers(CostModifiers.None);

        internal void Write(CardModel target)
        {
            var current = target.GetKeywordsWithSources(KeywordSources.Local);
            foreach (var key in current.Except(Keywords).ToArray()) target.RemoveKeyword(key);
            foreach (var key in Keywords.Except(current).ToArray()) target.AddKeyword(key);
            if (target.EnergyCost.GetWithModifiers(CostModifiers.None) != Cost)
                target.EnergyCost.SetCustomBaseCost(Cost);
        }
    }

    private sealed record Effect(Values Before, Values After);
    private static readonly ConditionalWeakTable<EnchantmentModel, Effect> Effects = new();

    private static CardModel WithoutEnchantment(CardModel card)
    {
        var saved = card.ToSerializable();
        var old = saved.Enchantment;
        saved.Enchantment = null;
        var bare = CardModel.FromSerializable(saved);
        if (!Effects.TryGetValue(card.Enchantment!, out var effect) || effect.Before.Level != card.CurrentUpgradeLevel)
        {
            // New combat copies, upgraded cards and restored presets have no matching
            // edit record. Compare two detached native reconstructions at this level.
            saved.Enchantment = old;
            effect = new Effect(new Values(bare), new Values(CardModel.FromSerializable(saved)));
            Effects.AddOrUpdate(card.Enchantment!, effect);
        }
        var clean = new Values(card);
        clean.Keywords.ExceptWith(effect.After.Keywords.Except(effect.Before.Keywords));
        clean.Keywords.UnionWith(effect.Before.Keywords.Except(effect.After.Keywords));
        if (clean.Cost == effect.After.Cost) clean.Cost = effect.Before.Cost;
        clean.Write(bare);
        if (card.Owner != null) bare.Owner = card.Owner;
        return bare;
    }

    private sealed class Edit(CardModel card)
    {
        private readonly EnchantmentModel? _original = card.Enchantment;
        private readonly int _amount = card.Enchantment?.Amount ?? 0;
        private readonly Values _before = new(card);
        internal bool Changed => !ReferenceEquals(card.Enchantment, _original) || (_original?.Amount ?? 0) != _amount;

        internal void Apply(EnchantmentModel? next, int amount)
        {
            if (_original != null && _original.Id == next?.Id)
            {
                // Preserve used-once status and other combat-local state such as Momentum.
                if (CanAdjustAmount(_original) && _amount != amount)
                {
                    _original.Amount = amount;
                    _original.RecalculateValues();
                    card.DynamicVars.RecalculateForUpgradeOrEnchant();
                }
                return;
            }
            if (_original != null)
            {
                var clean = new Values(WithoutEnchantment(card));
                CardCmd.ClearEnchantment(card);
                clean.Write(card);
                card.DynamicVars.RecalculateForUpgradeOrEnchant();
            }
            if (next == null) return;
            var before = new Values(card);
            var bound = CardCmd.Enchant(next.ToMutable(), card, amount)
                ?? throw new InvalidOperationException("Enchantment rejected");
            Effects.Add(bound, new Effect(before, new Values(card)));
        }

        internal void Restore()
        {
            if (!ReferenceEquals(card.Enchantment, _original))
            {
                // A failing EnchantmentChanged callback can throw again when the
                // rejected enchantment is detached. Relink the original either way.
                try { CardCmd.ClearEnchantment(card); }
                finally
                {
                    if (_original != null && card.Enchantment == null)
                        card.EnchantInternal(_original, _amount);
                }
            }
            _before.Write(card);
            if (_original != null)
            {
                _original.Amount = _amount;
                _original.RecalculateValues();
            }
            card.DynamicVars.RecalculateForUpgradeOrEnchant();
            card.FinalizeUpgradeInternal();
        }
    }
}
