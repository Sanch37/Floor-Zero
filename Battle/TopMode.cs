using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;

namespace TrainingGround;

internal static class TopMode
{
    private static PlayerCombatState? _owner;
    private static CombatId? _combat;
    private static int _attemptedTurn = -1;
    private static bool _emptyOnEnable;

    internal static bool Enabled => _owner != null && Arena.Player?.PlayerCombatState == _owner &&
        _combat == CombatManager.Instance.CurrentCombatId;

    internal static void Reset()
    {
        _owner = null;
        _combat = null;
        _attemptedTurn = -1;
        _emptyOnEnable = false;
    }

    internal static void Toggle()
    {
        bool wasEnabled = Enabled;
        Reset();
        if (wasEnabled || !Arena.Ready || Arena.Player?.PlayerCombatState is not { } state ||
            CombatManager.Instance.CurrentCombatId is not { } id) return;
        _owner = state;
        _combat = id;
        _emptyOnEnable = state.Hand.Cards.Count == 0;
    }

    internal static void Tick()
    {
        if (!Enabled || !Arena.Ready || Arena.Editing) return;
        var state = _owner!;
        if (state.Hand.Cards.Count != 0)
        {
            _attemptedTurn = -1;
            _emptyOnEnable = false;
            return;
        }

        if (_attemptedTurn == state.TurnNumber || state.Phase != PlayerTurnPhase.Play ||
            (state.DrawPile.Cards.Count == 0 && state.DiscardPile.Cards.Count == 0)) return;

        var player = Arena.Player!;
        var cm = CombatManager.Instance;
        var run = RunManager.Instance;
        if (player.Creature.IsDead || player.Creature.CombatState is not { } battle ||
            cm.PlayerActionsDisabled || cm.IsPaused || cm.IsPlayerReadyToEndTurn(player) ||
            run.IsPaused || run.ActionExecutor is not { IsPaused: false, IsRunning: false } ||
            run.ActionQueueSet is not { IsEmpty: true } || ArenaUi.Blocked ||
            !new TrainingItems(player, battle).CanEdit) return;

        // An equipped Top has already handled AfterHandEmptied inside the action.
        // Enabling the mode with an empty hand has no corresponding native event.
        if (!_emptyOnEnable && player.GetRelic<UnceasingTop>() is { IsMelted: false }) return;
        _emptyOnEnable = false;
        // Latch before calling the draw hooks. A prevented draw or a status that
        // immediately leaves the hand must not trigger another draw next frame.
        _attemptedTurn = state.TurnNumber;
        _ = Draw(player, state, _combat!.Value);
    }

    private static async Task Draw(Player player, PlayerCombatState state, CombatId id)
    {
        await PlayerTools.Apply(player, id, PlayerTools.Tool.Draw, 1, quick: true);
        // A queued play can empty the hand again before the next UI frame.
        if (_owner == state && _combat == id && state.Hand.Cards.Count != 0)
            _attemptedTurn = -1;
    }
}
