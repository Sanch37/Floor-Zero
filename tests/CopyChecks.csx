using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Runs;

internal static partial class Program
{
    static void CopyChecks(Assembly mod, Player player)
    {
        var battle = player.Creature.CombatState!;
        var pcs = player.PlayerCombatState!;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var type = mod.GetType("TrainingGround.TrainingItems", true)!;
        var editor = Activator.CreateInstance(type, flags, null, [player, battle], null)!;
        void Edit(string method, params object[] args) =>
            ((Task<string>)type.GetMethod(method, flags)!.Invoke(editor, args)!).GetAwaiter().GetResult();
        CardModel Live(CardModel deckCard) => pcs.AllCards.Single(c => ReferenceEquals(c.DeckVersion, deckCard));

        // The offline battle starts without a run. Native card acquisition needs a real card scope.
        var previous = player.RunState;
        // Skip badge discovery, which requires a running ModManager.
        var badges = typeof(ModelDb).GetField("_badges", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousBadges = badges.GetValue(null);
        var deck = player.Deck.Cards.ToArray();
        var combat = pcs.AllCards.ToArray();
        var hand = pcs.Hand.Cards.ToArray();
        try
        {
            badges.SetValue(null, new System.Collections.Generic.List<BadgeModel>());
            var run = RunState.CreateForTest([player], acts: [], seed: "COPY");
            foreach (var card in hand) pcs.Hand.RemoveInternal(card);
            Edit("GiveCard", ModelDb.Card<DingyDagger>(), true);
            var source = player.Deck.Cards.Last();
            var original = Live(source);
            Check(source is DingyDagger && source.CurrentUpgradeLevel == 1 && pcs.Hand.Cards.Contains(original),
                "give card still links an upgraded card to its live copy");
            Edit("ChangeCard", source, 1);
            decimal damageAtTwo = source.DynamicVars.Damage.BaseValue;
            Edit("ChangeCard", source, 1);
            CardCmd.Enchant(ModelDb.Enchantment<Sharp>().ToMutable(), source, 4);
            CardCmd.Upgrade(original, CardPreviewStyle.None);
            Edit("CopyCard", source);
            var copy = player.Deck.Cards.Last();
            var live = Live(copy);
            Check(player.Deck.Cards.Count == deck.Length + 2 && !ReferenceEquals(source, copy) &&
                run.ContainsCard(copy) && battle.ContainsCard(live) && live.Pile == pcs.Hand &&
                !live.IsClone && !live.IsDupe, "copy creates one independent deck card and one linked hand card");
            Check(original.CurrentUpgradeLevel == 4 && copy.CurrentUpgradeLevel == 3 && live.CurrentUpgradeLevel == 3,
                "copy takes permanent levels and excludes temporary upgrades");
            Check(new[] {source, copy, live}.All(c => c.Enchantment is Sharp { Amount: 4 } e && ReferenceEquals(e.Card, c)),
                "each copy owns its own enchantment with the original amount");
            Edit("ChangeCard", copy, -1);
            Check(new[] {copy, live}.All(c => c.CurrentUpgradeLevel == 2 && c.DynamicVars.Damage.BaseValue == damageAtTwo &&
                c.Enchantment is Sharp { Amount: 4 }), "downgrade removes exactly one level and preserves enchantment");
            Check(source.CurrentUpgradeLevel == 3 && original.CurrentUpgradeLevel == 4,
                "editing a copy leaves its same-name original alone");
            Edit("ChangeCard", source, -1);
            Check(source.CurrentUpgradeLevel == 2 && original.CurrentUpgradeLevel == 4,
                "a deck downgrade preserves an existing temporary combat upgrade");
            while (pcs.Hand.Cards.Count < CardPile.MaxCardsInHand)
                pcs.Hand.AddInternal(battle.CreateCard(source.CanonicalInstance, player));
            Edit("CopyCard", copy);
            var overflow = player.Deck.Cards.Last();
            Check(Live(overflow).Pile == pcs.DiscardPile && pcs.Hand.Cards.Count == CardPile.MaxCardsInHand,
                "full-hand copy goes to discard through native pile rules");
            Edit("ChangeCard", copy, 0);
            Edit("CopyCard", copy);
            Edit("CopyCard", original);
            Check(player.Deck.Cards.Count == deck.Length + 2 && Live(overflow).Pile == pcs.DiscardPile &&
                Live(source) == original, "removed or combat-only cards cannot be copied");
        }
        finally
        {
            foreach (var card in pcs.AllCards.Except(combat).ToArray())
            {
                card.Pile!.RemoveInternal(card);
                battle.RemoveCard(card);
            }
            foreach (var card in hand) if (card.Pile == null) pcs.Hand.AddInternal(card);
            foreach (var card in player.Deck.Cards.Except(deck).ToArray())
            {
                player.Deck.RemoveInternal(card);
                player.RunState.RemoveCard(card);
            }
            Set(player, "_runState", previous);
            badges.SetValue(null, previousBadges);
        }
    }
}
