using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.FoolArrows;
using MegaCrit.Sts2.Core.Entities.Players;

namespace TrainingGround;

// Real shots remain attached to the enemy until vanilla dislodges them. Reserve
// only arrows put aside via the minus key, never an arrow already in a target.
[HarmonyPatch]
internal static class ArrowSupply
{
    private const int MaxSlots = 12;
    private static readonly Stack<ArrowSlot> Reserve = new();
    private static PlayerCombatState? _state;
    private static bool _infinite;

    internal static void Reset()
    {
        _state = null;
        _infinite = false;
        Reserve.Clear();
    }

    internal static bool Infinite(Player player) => _infinite && _state != null &&
        ReferenceEquals(Arena.Player, player) && ReferenceEquals(_state, player.PlayerCombatState);

    internal static void Restore(PlayerCombatState state)
    {
        if (state.Arrows.Count == 0) return;
        _state = state;
        _infinite = true;
        ResourceRules.NotifyChanged();
    }

    internal static bool CanAdd(PlayerCombatState state) =>
        (_state == state && Reserve.Count > 0) || state.Arrows.Count < MaxSlots;

    internal static void Click(Player player, int direction, bool shift)
    {
        if (!Arena.Ready || Arena.Player != player || player.PlayerCombatState is not { } state ||
            state.Arrows.Count == 0) return;
        if (_state != state)
        {
            Reset();
            _state = state;
        }
        if (direction == 0) _infinite = !_infinite;
        else for (int i = 0; i < (shift ? 5 : 1); i++)
        {
            if (direction < 0)
            {
                var current = state.Arrows.LastOrDefault(slot => slot.IsAvailable);
                if (current == null) break;
                current.Status = ArrowStatus.Away;
                Reserve.Push(current);
            }
            else if (Reserve.TryPop(out var saved))
                saved.Status = ArrowStatus.Retrieved;
            else if (CanAdd(state))
                ArrowCmd.GainArrowSlot(player);
            else break;
        }
        ResourceRules.NotifyChanged();
    }

    // The other caller of TryGetNextArrowToShoot is a frequent glow check.
    // Don't allocate projectiles for those availability probes.
    [HarmonyPrefix, HarmonyPatch(typeof(ArrowCmd), nameof(ArrowCmd.PlayerHasAnyArrows))]
    private static bool Any(Player player, ref bool __result)
    {
        if (!Infinite(player)) return true;
        __result = true;
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(ArrowCmd), "TryGetNextArrowToShoot")]
    private static void Next(Player player, ref ArrowSlot? __result)
    {
        if (Infinite(player)) __result = new ArrowSlot(player);
    }
}
