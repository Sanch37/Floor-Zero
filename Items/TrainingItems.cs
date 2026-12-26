using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace TrainingGround;

// Capture the actual combat as well as its player. A rematch may reuse the player.
internal sealed partial class TrainingItems(Player player, ICombatState battle)
{
    internal bool Current => Arena.Active && ReferenceEquals(Arena.Player, player) &&
        ReferenceEquals(player.Creature.CombatState, battle);

    internal bool CanEdit => Current && Arena.Ready && CombatManager.Instance is
        { IsInProgress: true, IsOverOrEnding: false, EndingPlayerTurnPhaseOne: false, EndingPlayerTurnPhaseTwo: false } cm &&
        cm.IsPartOfPlayerTurn(player) && !cm.IsExecutingCardOrPotionEffect(player);

    internal async Task<string> GiveCard(CardModel source, bool upgraded)
    {
        if (!Current) return "";
        // The library also contains pre-upgraded entries, e.g. Dingy Dagger +3 and +6.
        int level = source.CurrentUpgradeLevel + (upgraded && source.IsUpgradable ? 1 : 0);
        return await AddCard(player.RunState.CreateCard(source.CanonicalInstance, player), Lang.Text("添加卡牌"), level);
    }

    internal async Task<string> CopyCard(CardModel source)
    {
        if (!Current || !ReferenceEquals(source.Pile, player.Deck)) return Lang.Text("这张牌已不在牌组中");
        // Clone the permanent card, including its own enchantment and saved card-specific values.
        return await AddCard(player.RunState.CloneCard(source), Lang.Text("复制卡牌"));
    }

    private async Task<string> AddCard(CardModel deckCard, string label, int upgrades = 0)
    {
        var before = Layout();
        CardModel combatCard;
        CardModel permanent;
        try
        {
            for (int i = 0; i < upgrades && deckCard.IsUpgradable; ++i)
                CardCmd.Upgrade(deckCard, CardPreviewStyle.None);
            var add = await CardPileCmd.Add(deckCard, PileType.Deck, skipVisuals: true);
            if (!add.success) return Lang.Text("当前效果阻止了卡牌加入牌组");
            if (!Current) return "";
            // Hooks can replace or upgrade the card during acquisition. Clone the final result,
            // just like Player.PopulateCombatState, so edits can find this particular copy.
            if (add.cardAdded is not { } final || final.Pile != player.Deck)
                return Lang.Text("牌组已由当前效果调整");
            combatCard = battle.CloneCard(final);
            combatCard.DeckVersion = final;
            permanent = final;
        }
        finally
        {
            if (deckCard.Pile == null && player.RunState.ContainsCard(deckCard))
                player.RunState.RemoveCard(deckCard);
        }

        try
        {
            var added = await CardPileCmd.AddGeneratedCardToCombat(combatCard, PileType.Hand, player);
            RememberLayout(label, before, [permanent, added.cardAdded ?? combatCard]);
            if (!added.success) return Lang.Text("已加入牌组，本场未能获得手牌");
            if (Current && Arena.Ready && player.PlayerCombatState != null)
                SpecialResources.For(player).Track(added.cardAdded ?? combatCard);
            var destination = (added.cardAdded ?? combatCard).Pile?.Type switch
            {
                PileType.Discard => Lang.Text("弃牌堆（手牌已满）"),
                PileType.Hand => Lang.Text("手牌"),
                _ => Lang.Text("本场战斗")
            };
            return Lang.Text("已加入牌组和") + destination;
        }
        finally
        {
            if (combatCard.Pile == null && battle.ContainsCard(combatCard))
                battle.RemoveCard(combatCard);
        }
    }

    internal async Task<string> ChangeCard(CardModel deckCard, int levelDelta)
    {
        if (!Current || !ReferenceEquals(deckCard.Pile, player.Deck)) return Lang.Text("这张牌已不在牌组中");
        if (levelDelta == 0)
        {
            var before = Layout();
            var copies = CombatCopies().Where(c => ReferenceEquals(c.DeckVersion, deckCard)).ToArray();
            try
            {
                await CardPileCmd.RemoveFromDeck(deckCard, showPreview: false);
                if (Current)
                    await CardPileCmd.RemoveFromCombat(copies.Where(c => c.Pile?.IsCombatPile == true).ToArray());
            }
            finally { if (Current) SpecialResources.CardsChanged(player); }
            RememberLayout(Lang.Text("删除卡牌"), before, copies.Append(deckCard));
            return Lang.Text("已从训练牌组移除");
        }

        if (ChangeLevels([deckCard], levelDelta > 0) == 0) return Lang.Text("当前无法调整这张牌的等级");
        return levelDelta > 0 ? Lang.Text("已升级") : Lang.Text("已降级");
    }

    internal string UpgradeAll()
    {
        if (!Current) return "";
        int changed = ChangeLevels(player.Deck.Cards.ToArray(), true, true);
        return changed == 0 ? Lang.Text("没有可升级的牌") : Lang.Fmt($"已升级 {changed} 张牌");
    }

    private IEnumerable<CardModel> CombatCopies() => player.PlayerCombatState!.AllCards
        .Where(c => c.DeckVersion != null && !c.IsClone && !c.IsDupe && c.Pile?.Type != PileType.Play);

    private int ChangeLevels(CardModel[] cards, bool upgrade, bool all = false)
    {
        // Match physical cards, even if a deck has several otherwise identical strikes.
        var copies = CombatCopies().ToLookup(c => c.DeckVersion!, ReferenceEqualityComparer.Instance);
        var levels = new Dictionary<CardModel, int>();
        int changed = 0;
        try
        {
            foreach (var card in cards)
            {
                if (!Current) break;
                if (!ReferenceEquals(card.Pile, player.Deck) || !(upgrade ? card.IsUpgradable : card.IsUpgraded)) continue;
                int previous = card.CurrentUpgradeLevel;
                levels[card] = previous;
                // Native Downgrade rebuilds the remaining levels and reapplies the enchantment.
                if (upgrade) CardCmd.Upgrade(card, CardPreviewStyle.None);
                else CardCmd.Downgrade(card);
                if (card.CurrentUpgradeLevel == previous) continue;
                ++changed;

                foreach (var copy in copies[card])
                {
                    if (!Current || copy.Id != card.Id || copy.Pile is not { IsCombatPile: true }) continue;
                    levels[copy] = copy.CurrentUpgradeLevel;
                    // Keep temporary upgrades that were already present in combat.
                    if (upgrade && copy.IsUpgradable && copy.CurrentUpgradeLevel < card.CurrentUpgradeLevel)
                        CardCmd.Upgrade(copy, CardPreviewStyle.None);
                    else if (!upgrade && copy.IsUpgraded && copy.CurrentUpgradeLevel == previous)
                        CardCmd.Downgrade(copy);
                }
            }
        }
        finally
        {
            // NDeckViewScreen rebuilds the entire grid on each ContentsChanged.
            if (changed > 0 && Current)
            {
                RememberLevels(levels, all ? Lang.Text("全部升级") : upgrade ? Lang.Text("升级卡牌") : Lang.Text("降级卡牌"));
                RefreshEdited(levels.Where(x => x.Value != x.Key.CurrentUpgradeLevel).Select(x => x.Key));
            }
        }
        return changed;
    }

    internal async Task<string> GiveRelic(RelicModel relic)
    {
        if (!Current) return "";
        if (!relic.IsStackable && player.GetRelicById(relic.Id) != null) return Lang.Text("已拥有这件遗物");
        await RelicCmd.Obtain(relic.CanonicalInstance.ToMutable(), player);
        return Lang.Text("已获得遗物，开战效果在重开后生效");
    }

    internal async Task<string> GivePotion(PotionModel potion)
    {
        if (!Current) return "";
        var result = await PotionCmd.TryToProcure(potion.CanonicalInstance.ToMutable(), player);
        if (result.success) return Lang.Text("药水已放入药水栏");
        return result.failureReason == PotionProcureFailureReason.TooFull
            ? Lang.Text("药水栏已满，请先在顶栏丢弃药水") : Lang.Text("当前效果阻止了获取药水");
    }

    internal async Task<string> RemoveItem(AbstractModel model)
    {
        if (!Current) return "";
        switch (model)
        {
            case RelicModel relic when player.Relics.Any(r => ReferenceEquals(r, relic)):
                await RelicCmd.Remove(relic);
                return Lang.Text("已移除遗物，已触发的效果不会回退");
            case PotionModel potion when player.Potions.Any(p => ReferenceEquals(p, potion)):
                await PotionCmd.Discard(potion);
                return Lang.Text("已丢弃一瓶药水");
            default:
                return Lang.Text("未持有该物品");
        }
    }
}
