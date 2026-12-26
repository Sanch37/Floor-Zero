using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace TrainingGround;

internal static class DrawPicker
{
    private static Control? _down;
    private static NCombatPileCardSelectScreen? _picker;
    private static PlayerCombatState? _busy;
    internal static bool Busy => _busy != null && _busy == Arena.Player?.PlayerCombatState;

    internal static bool RightClick(NGame game, InputEventMouseButton click)
    {
        var down = _down;
        _down = null;
        if (!click.Pressed && down == null) return false;
        if (!Arena.Ready || ArenaUi.Blocked || Arena.Editing || (click.ButtonMask & MouseButtonMask.Left) != 0 ||
            NCombatRoom.Instance?.Ui is not { Hand: { InCardPlay: false, IsInCardSelection: false } } ui ||
            NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection == true ||
            Arena.Player is not { } player || player.Creature.CombatState is not { } battle ||
            player.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } state)
            return down != null;
        var over = game.GetViewport().GuiGetHoveredControl();
        if (over == null || !ui.DrawPile.IsVisibleInTree() || (over != ui.DrawPile && !ui.DrawPile.IsAncestorOf(over)))
            return down != null;
        if (click.Pressed) _down = ui.DrawPile;
        else if (down == ui.DrawPile && new TrainingItems(player, battle).CanEdit &&
            !CombatManager.Instance.PlayerActionsDisabled)
            _ = Open(player, state);
        return true;
    }

    internal static bool Cancel()
    {
        if (_picker == null || NOverlayStack.Instance?.Peek() != _picker) return false;
        NOverlayStack.Instance.Remove(_picker);
        _picker = null;
        return true;
    }

    internal static void Reset()
    {
        _down = null;
        _busy = null;
        _picker = null;
    }

    private static async Task Open(Player player, PlayerCombatState state)
    {
        int max = Math.Min(state.DrawPile.Cards.Count, CardPile.MaxCardsInHand - state.Hand.Cards.Count);
        if (max <= 0) { Arena.Notify(state.DrawPile.IsEmpty ? Lang.Text("抽牌堆为空") : Lang.Text("手牌已满")); return; }
        _busy = state;
        try
        {
            var prefs = new CardSelectorPrefs(new LocString("cards", "DREDGE.selectionScreenPrompt"), 0, max)
                { RequireManualConfirmation = true, Cancelable = true };
            var screen = NCombatPileCardSelectScreen.Create(state.DrawPile, prefs, null);
            _picker = screen;
            NOverlayStack.Instance!.Push(screen);
            if (screen.GetNodeOrNull<RichTextLabel>("%BottomLabel") is { } label)
                label.Text = Lang.Fmt($"指定抽牌　最多选择 {max} 张　·　不选牌直接确认可取消");
            var cards = (await screen.CardsSelected()).ToArray();
            // The selection task completes just before the game removes its overlay.
            await Arena.NextFrame();
            if (_picker != screen || !Busy || !Arena.Ready || cards.Length == 0) return;
            _picker = null;
            int drawn = 0;
            foreach (var card in cards)
            {
                if (!Busy || !Arena.Ready || state.Phase != PlayerTurnPhase.Play ||
                    state.Hand.Cards.Count >= CardPile.MaxCardsInHand) break;
                if (!state.DrawPile.Cards.Contains(card)) continue;
                if (!await DrawOne(player, card)) break;
                drawn++;
            }
            if (Busy && Arena.Ready) Arena.Notify(drawn == 0 ? Lang.Text("当前无法抽牌") : Lang.Fmt($"已指定抽取 {drawn} 张牌"));
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Plugin.Log.Error("训练场指定抽牌失败 " + e);
            if (Busy && Arena.Ready) { Cancel(); Arena.Notify(Lang.Text("本次抽牌未完成")); }
        }
        finally { if (_busy == state) Reset(); }
    }

    internal static async Task<bool> DrawOne(Player player, CardModel card)
    {
        if (!Arena.Ready || Arena.Player != player || player.PlayerCombatState is not { } state ||
            state.Hand.Cards.Count >= CardPile.MaxCardsInHand || !state.DrawPile.Cards.Contains(card)) return false;
        var pile = state.DrawPile;
        var previous = pile.Cards.TakeWhile(c => !ReferenceEquals(c, card)).ToArray();
        var context = new HookPlayerChoiceContext(player, player.NetId, GameActionType.Combat);
        pile.MoveToTopInternal(card);
        try
        {
            // Let the game's normal draw path handle restrictions, history and on-draw effects.
            var draw = CardPileCmd.Draw(context, player);
            await context.AssignTaskAndWaitForPauseOrCompletion(draw);
            return ReferenceEquals(await draw, card);
        }
        finally
        {
            // A rejected draw must not silently reorder the player's draw pile.
            if (player.PlayerCombatState == state && pile.Cards.FirstOrDefault() == card &&
                pile.Cards.Skip(1).Take(previous.Length).SequenceEqual(previous))
                for (int i = previous.Length - 1; i >= 0; i--) pile.MoveToTopInternal(previous[i]);
        }
    }
}
