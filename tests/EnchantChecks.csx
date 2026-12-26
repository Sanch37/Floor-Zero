using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Enchantments;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;

internal static partial class Program
{
    static void EnchantChecks(Assembly mod, Player player)
    {
        const BindingFlags stat = BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags inst = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        var type = mod.GetType("TrainingGround.TrainingItems", true)!;
        var battle = player.Creature.CombatState!;
        var editor = Activator.CreateInstance(type, inst, null, [player, battle], null)!;
        var pcs = player.PlayerCombatState!;
        var models = (IReadOnlyList<EnchantmentModel>)type.GetProperty("Enchantments", stat)!.GetValue(null)!;
        var set = type.GetMethod("SetEnchantment", inst)!;
        bool Eligible(CardModel c, EnchantmentModel e) =>
            (bool)type.GetMethod("CanEnchant", stat)!.Invoke(null, [c, e])!;
        void Apply(CardModel c, EnchantmentModel e, int amount = 1) => set.Invoke(editor, [c, e, amount]);
        var created = new List<CardModel>();
        CardModel Add(CardModel source)
        {
            var c = source.ToMutable();
            c.Owner = player;
            player.Deck.AddInternal(c, silent: true);
            created.Add(c);
            return c;
        }
        CardModel Live(CardModel source, CardPile pile)
        {
            var c = battle.CloneCard(source);
            c.DeckVersion = source;
            pile.AddInternal(c, silent: true);
            created.Add(c);
            return c;
        }
        try
        {
            Check(models.Any(e => e is Sharp) && models.All(e => e.IsCanonical && !e.IsMock &&
                e is not DeprecatedEnchantment), "only real registered enchantments are offered");
            var card = Add(ModelDb.Card<StrikeIronclad>());
            var other = Add(ModelDb.Card<StrikeIronclad>());
            var defend = Add(ModelDb.Card<DefendIronclad>());
            var sharp = ModelDb.Enchantment<Sharp>();
            var nimble = ModelDb.Enchantment<Nimble>();
            var inky = ModelDb.Enchantment<Inky>();
            var ember = ModelDb.Enchantment<TezcatarasEmber>();
            var adroit = ModelDb.Enchantment<Adroit>();
            var swift = ModelDb.Enchantment<Swift>();
            var drawn = Live(card, pcs.DrawPile);
            var discarded = Live(card, pcs.DiscardPile);
            var duplicate = Live(other, pcs.DrawPile);
            var linked = new[] { card, drawn, discarded };
            Check(Eligible(card, sharp) && !Eligible(defend, sharp) && Eligible(defend, nimble) &&
                !Eligible(card, nimble), "enchantment checks follow native card type and block rules");
            Check(Eligible(card, inky) && !Eligible(defend, inky) && !Eligible(Add(ModelDb.Card<Whirlwind>()), ember),
                "avoid missing enemy targets and X-cost conversion");
            Apply(card, sharp, 7);
            Check(linked.All(c => c.Enchantment is Sharp { Amount: 7 } e && ReferenceEquals(e.Card, c)) &&
                duplicate.Enchantment == null && other.Enchantment == null, "enchantment follows physical deck links");
            Apply(card, sharp, 5);
            Check(linked.All(c => c.Enchantment?.Amount == 5), "set absolute numeric enchantment strength");
            var originals = linked.Select(c => c.Enchantment).ToArray();
            Apply(card, nimble);
            Apply(card, sharp, -1);
            Check(linked.Select(c => c.Enchantment).SequenceEqual(originals) && originals.All(e => e?.Amount == 5),
                "invalid replacements preserve the existing enchantments");

            // Fail on the last target after the combat copies have already changed.
            void Reject() { if (card.Enchantment is Steady) throw new InvalidOperationException("test"); }
            card.EnchantmentChanged += Reject;
            try { Apply(card, ModelDb.Enchantment<Steady>()); }
            finally { card.EnchantmentChanged -= Reject; }
            Check(linked.Select(c => c.Enchantment).SequenceEqual(originals) && linked.All(c =>
                c.Enchantment?.Card == c && !c.Keywords.Contains(CardKeyword.Retain)),
                "a late hook rejection restores all original objects and removes partial keyword changes");
            Check(Eligible(card, adroit) && card.Enchantment == originals[0], "replacement preview is read-only");
            var available = (IEnumerable<EnchantmentModel>)type.GetMethod("ChoicesFor", stat)!.Invoke(null, [card])!;
            Check(available.SequenceEqual(models.Where(e => Eligible(card, e))), "filtered replacement list matches native eligibility");
            var preview = (EnchantmentModel)type.GetMethod("PreviewEnchantment", stat)!.Invoke(null, [card, adroit, 8])!;
            Check(preview.DynamicVars.Block.BaseValue == 8 && preview.Card != card && preview.Card.Pile == null &&
                preview.Card.Enchantment == null && card.Enchantment == originals[0] && card.Enchantment?.Amount == 5,
                "calculated enchantment preview uses an isolated card and displays the chosen amount");
            Apply(card, adroit, 300);
            Check(linked.All(c => c.Enchantment is Adroit { Amount: 99 } a && a.DynamicVars.Block.BaseValue == 99),
                "numeric cap also updates derived block");
            Apply(card, adroit, 3);
            Check(linked.All(c => c.Enchantment!.DynamicVars.Block.BaseValue == 3), "edited strength refreshes values");
            Apply(card, swift, 2);
            drawn.Enchantment!.Status = EnchantmentStatus.Disabled;
            Apply(card, swift, 4);
            Check(drawn.Enchantment is Swift { Amount: 4, Status: EnchantmentStatus.Disabled },
                "editing strength cannot recharge an already consumed first-play effect");

            drawn.AddKeyword(CardKeyword.Retain);
            Apply(card, ModelDb.Enchantment<RoyallyApproved>(), 9);
            Check(linked.All(c => c.Enchantment is RoyallyApproved { Amount: 1 } &&
                c.Keywords.Contains(CardKeyword.Innate) && c.Keywords.Contains(CardKeyword.Retain)),
                "fixed enchantments apply once to every linked copy");
            Apply(card, ember);
            Check(linked.All(c => !c.Keywords.Contains(CardKeyword.Innate) && !c.IsRemovable &&
                c.EnergyCost.GetWithModifiers(CostModifiers.None) == 0), "replacement removes old keyword effects");
            Apply(card, sharp, 0);
            Check(linked.All(c => c.Enchantment == null && c.IsRemovable &&
                c.EnergyCost.GetWithModifiers(CostModifiers.None) == 1) &&
                drawn.Keywords.Contains(CardKeyword.Retain) && !card.Keywords.Contains(CardKeyword.Retain),
                "zero clears the effect and preserves unrelated combat keywords");
            Apply(defend, ModelDb.Enchantment<Goopy>());
            Check(defend.Keywords.Contains(CardKeyword.Exhaust) && !Eligible(defend, ModelDb.Enchantment<SoulsPower>()),
                "eligibility excludes exhaust supplied only by the old enchantment");
            var restored = Live(defend, pcs.ExhaustPile);
            set.Invoke(editor, [defend, null, 1]);
            Check(new[] { defend, restored }.All(c => c.Enchantment == null && !c.Keywords.Contains(CardKeyword.Exhaust)),
                "clearing also repairs native combat copies created after the deck was enchanted");
            defend.AddKeyword(CardKeyword.Exhaust);
            restored.AddKeyword(CardKeyword.Exhaust);
            Apply(defend, ModelDb.Enchantment<SoulsPower>());
            Check(!defend.Keywords.Contains(CardKeyword.Exhaust) && !restored.Keywords.Contains(CardKeyword.Exhaust),
                "SoulsPower removes an existing local exhaust keyword");
            Apply(defend, nimble, 2);
            Check(new[] { defend, restored }.All(c => c.Enchantment is Nimble { Amount: 2 } &&
                c.Keywords.Contains(CardKeyword.Exhaust)), "replacing SoulsPower restores pre-existing exhaust");
            var stale = Activator.CreateInstance(type, inst, null, [player, new CombatState()], null)!;
            set.Invoke(stale, [card, ModelDb.Enchantment<Sharp>(), 1]);
            Apply(drawn, sharp);
            Check(linked.All(c => c.Enchantment == null), "stale edits and non-deck inputs are ignored");
        }
        finally
        {
            foreach (var c in created)
            {
                c.Pile?.RemoveInternal(c, silent: true);
                if (battle.ContainsCard(c)) battle.RemoveCard(c);
            }
        }
    }
}
