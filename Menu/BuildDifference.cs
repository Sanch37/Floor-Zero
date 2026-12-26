using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

// Compare the two stored inventories directly. Constructing players would
// initialize relics and would also involve the current run's difficulty.
internal static class BuildDifference
{
    private readonly record struct Card(ModelId? Id, int Level, ModelId? Enchantment, int Amount);
    private readonly record struct Relic(ModelId? Id, string Counter);

    private static Card CardOf(SerializableCard card) => new(card.Id, card.CurrentUpgradeLevel,
        card.Enchantment?.Id, card.Enchantment?.Amount ?? 0);

    private static Relic RelicOf(SerializableRelic relic)
    {
        // Stored integer fields include counters such as Pen Nib. Do not
        // instantiate a live relic or call its owner-dependent display code.
        var values = relic.Props?.ints;
        string counter = values is not { Count: > 0 } ? "" : string.Join(" / ",
            values.OrderBy(v => v.name, StringComparer.Ordinal).Select(v => v.value));
        return new(relic.Id, counter);
    }

    private static string Title(ModelId id)
    {
        try
        {
            return ModelDb.GetByIdOrNull<AbstractModel>(id) switch
            {
                CardModel c => c.Title,
                RelicModel r => r.Title.GetFormattedText(),
                EnchantmentModel e => e.Title.GetFormattedText(),
                PotionModel p => p.Title.GetFormattedText(),
                CharacterModel h => SelectionUi.NameOf(h),
                _ => id.Entry
            };
        }
        catch { return id.Entry; }
    }

    private static Card[] Order(Card[] deck, int[]? order) => (order ?? []).Select(i =>
        (uint)i < (uint)deck.Length ? deck[i] : throw new InvalidOperationException(Lang.Text("已存牌序超出牌组范围"))).ToArray();

    internal static string Describe(SerializablePlayer a, int[]? orderA, SerializablePlayer b, int[]? orderB)
    {
        var left = a.Deck.Select(CardOf).ToArray();
        var right = b.Deck.Select(CardOf).ToArray();
        var lines = new List<string>();
        var labels = new Dictionary<ModelId, string>();
        string Name(ModelId? id)
        {
            if (id == null) return Lang.Text("空");
            if (!labels.TryGetValue(id, out var title)) labels[id] = title = Title(id);
            return title;
        }
        // Different characters' Strike cards can have the same localized title.
        // Match on model ID and variant, disambiguate titles only if necessary.
        var collisions = left.Concat(right).Select(c => c.Id).OfType<ModelId>().Distinct()
            .GroupBy(Name).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        string Label(Card c)
        {
            var title = Name(c.Id);
            if (c.Id != null && collisions.Contains(c.Id)) title += $" [{c.Id.Entry}]";
            if (c.Level > 0) title += c.Level == 1 ? "+" : $"+{c.Level}";
            if (c.Enchantment != null) title += $"〔{Name(c.Enchantment)} ×{c.Amount}〕";
            return title;
        }
        void Value(string title, int x, int y)
        {
            if (x != y) lines.Add($"{title}　{x} → {y}");
        }
        void Group<T>(string title, IEnumerable<T> first, IEnumerable<T> second, Func<T, string> describe)
            where T : notnull
        {
            var countsA = first.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            var countsB = second.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            bool started = false;
            foreach (var key in countsA.Keys.Union(countsB.Keys))
            {
                int x = countsA.GetValueOrDefault(key), y = countsB.GetValueOrDefault(key);
                if (x == y) continue;
                if (!started) lines.Add(title);
                started = true;
                Value(describe(key), x, y);
            }
        }

        if (a.CharacterId != b.CharacterId) lines.Add(Lang.Fmt($"角色　{Name(a.CharacterId)} → {Name(b.CharacterId)}"));
        Value(Lang.Text("生命上限"), a.MaxHp, b.MaxHp);
        Value(Lang.Text("能量上限"), a.MaxEnergy, b.MaxEnergy);
        Value(Lang.Text("金币"), a.Gold, b.Gold);
        Value(Lang.Text("充能球栏位"), a.BaseOrbSlotCount, b.BaseOrbSlotCount);
        Value(Lang.Text("牌组张数"), left.Length, right.Length);
        Group(Lang.Text("【卡牌数量】"), left, right, Label);
        Group(Lang.Text("【遗物数量】"), a.Relics.Select(RelicOf), b.Relics.Select(RelicOf),
            r => r.Counter.Length == 0 ? Name(r.Id) : $"{Name(r.Id)}（{r.Counter}）");
        Value(Lang.Text("药水栏位"), a.MaxPotionSlotCount, b.MaxPotionSlotCount);
        var potionsA = a.Potions.ToDictionary(p => p.SlotIndex, p => p.Id);
        var potionsB = b.Potions.ToDictionary(p => p.SlotIndex, p => p.Id);
        foreach (int slot in potionsA.Keys.Union(potionsB.Keys).Order())
        {
            var x = potionsA.GetValueOrDefault(slot);
            var y = potionsB.GetValueOrDefault(slot);
            if (x != y) lines.Add(Lang.Fmt($"药水 {slot + 1}　{Name(x)} → {Name(y)}"));
        }

        // Slot indices differ between decks. Compare the cards they designate,
        // so swapping physically separate identical copies is not a difference.
        var startA = Order(left, orderA);
        var startB = Order(right, orderB);
        if (!startA.SequenceEqual(startB))
        {
            lines.Add(Lang.Text("【起手与后续牌序】"));
            for (int i = 0; i < Math.Max(startA.Length, startB.Length); i++)
            {
                if (i < startA.Length && i < startB.Length && startA[i] == startB[i]) continue;
                string x = i < startA.Length ? Label(startA[i]) : Lang.Text("随机");
                string y = i < startB.Length ? Label(startB[i]) : Lang.Text("随机");
                lines.Add(Lang.Fmt($"第 {i + 1} 张　{x} → {y}"));
            }
        }
        return lines.Count == 0 ? Lang.Text("两套构筑的卡牌、遗物、药水、指定牌序和基础数值相同。") :
            string.Join("\n", lines);
    }
}
