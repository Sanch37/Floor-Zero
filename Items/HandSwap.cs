using System;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace TrainingGround;

internal static class HandSwap
{
    private static CardModel? _pressed;
    private static Vector2 _point;
    internal static void Reset() => _pressed = null;

    internal static bool RightClick(NGame game, InputEventMouseButton click)
    {
        var old = _pressed;
        _pressed = null;
        if (!click.Pressed && old == null) return false;
        if (!Arena.Ready || Arena.Editing || ArenaUi.Blocked || (click.ButtonMask & MouseButtonMask.Left) != 0 ||
            NCombatRoom.Instance?.Ui?.Hand is not { InCardPlay: false, IsInCardSelection: false, FocusedHolder: { } holder } hand ||
            hand.IsAwaitingPlay(holder) || NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection == true ||
            NRun.Instance?.GlobalUi?.TargetManager?.LastTargetingFinishedFrame == game.GetTree().GetFrame() ||
            CombatManager.Instance.PlayerActionsDisabled || Arena.Player is not { } player ||
            player.Creature.CombatState is not { } battle || holder.CardModel is not { Pile.Type: PileType.Hand } card ||
            card.Owner != player || game.GetViewport().GuiGetHoveredControl() is not { } over ||
            (holder != over && !holder.IsAncestorOf(over))) return old != null;

        if (click.Pressed)
        {
            _pressed = card;
            _point = click.Position;
        }
        else if (card == old && _point.DistanceSquaredTo(click.Position) <= 144f)
        {
            var items = new TrainingItems(player, battle);
            if (!card.IsTransformable) Arena.Notify(Lang.Text("这张牌无法变化"));
            else if (items.CanEdit) ItemCompendium.Open("card", player, items, card);
        }
        return true;
    }
}

internal sealed partial class TrainingItems
{
    internal async Task SwapHand(CardModel current, CardModel source, bool upgraded)
    {
        // The compendium pauses combat. Let the capstone finish closing before
        // applying the game's transform, which keeps the exact hand index.
        await Arena.NextFrame();
        if (!CanEdit || current.Owner != player || !current.IsTransformable ||
            current.Pile?.Type != PileType.Hand || current.CombatState != battle)
        {
            if (Current) Arena.Notify(Lang.Text("手牌已变化，请重新选择"));
            return;
        }
        var next = battle.CreateCard(source.CanonicalInstance, player);
        try
        {
            int level = source.CurrentUpgradeLevel + (upgraded && source.IsUpgradable ? 1 : 0);
            for (int i = 0; i < level && next.IsUpgradable; i++) CardCmd.Upgrade(next, CardPreviewStyle.None);
            var result = await CardCmd.Transform(current, next, CardPreviewStyle.None);
            if (!Current) return;
            if (result?.cardAdded is { } added)
                Arena.Notify(Lang.Text("手牌已换成「") + ItemInfo.TitleOf(added) + "」");
            else Arena.Notify(Lang.Text("当前无法换牌"));
        }
        finally
        {
            if (Current) SpecialResources.CardsChanged(player);
            if (next.Pile == null && battle.ContainsCard(next)) battle.RemoveCard(next);
        }
    }
}
