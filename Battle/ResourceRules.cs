using System;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using Tool = TrainingGround.PlayerTools.Tool;

namespace TrainingGround;

// Bind switches to the actual combat state. A room change creates a fresh state
// even when the same Player and its deck are retained.
[HarmonyPatch]
internal static class ResourceRules
{
    private static PlayerCombatState? _owner;
    private static bool _energy, _stars;
    private static readonly MethodInfo? Refresh = AccessTools.Method(typeof(CombatStateTracker),
        "NotifyCombatStateChanged", [typeof(string)]);

    internal static void Reset()
    {
        _owner = null;
        _energy = _stars = false;
        SpecialResources.Reset();
        ArrowSupply.Reset();
        TopMode.Reset();
    }

    internal static bool Infinite(PlayerCombatState state, Tool tool) =>
        _owner != null && ReferenceEquals(state, _owner) && ReferenceEquals(Arena.Player?.PlayerCombatState, state) &&
        (tool == Tool.Energy ? _energy : tool == Tool.Stars && _stars);

    internal static void Restore(PlayerCombatState state, bool energy, bool stars)
    {
        _owner = state;
        _energy = energy;
        _stars = stars;
        if (energy || stars) NotifyChanged();
    }

    internal static void Toggle(PlayerCombatState state, Tool tool)
    {
        if (tool is not (Tool.Energy or Tool.Stars) || !ReferenceEquals(Arena.Player?.PlayerCombatState, state)) return;
        if (_owner != state)
        {
            _energy = _stars = false;
            _owner = state;
        }
        if (tool == Tool.Energy) _energy = !_energy;
        else _stars = !_stars;
        NotifyChanged();
    }

    // Force the hand to recheck playability even if the numeric balance is unchanged.
    internal static void NotifyChanged() =>
        Refresh?.Invoke(CombatManager.Instance.StateTracker, ["TrainingGround"]);

    // Preserve the game's exact costs, X values, history and payment hooks. Only
    // waive the matching shortage and the debit for the chosen combatant.
    // Resolve vanilla shortages before BaseLib checks independent mod costs. Some
    // of those resources reuse the EnergyCostTooHigh flag for their own UI.
    [HarmonyPostfix, HarmonyPriority(Priority.First)]
    [HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.HasEnoughResourcesFor))]
    private static void Payment(PlayerCombatState __instance, ref UnplayableReason reason, ref bool __result)
    {
        if (__result || reason == UnplayableReason.None || _owner != __instance) return;
        if (Infinite(__instance, Tool.Energy)) reason &= ~UnplayableReason.EnergyCostTooHigh;
        if (Infinite(__instance, Tool.Stars)) reason &= ~UnplayableReason.StarCostTooHigh;
        if (reason == UnplayableReason.None) __result = true;
    }

    // An energy shortfall can otherwise be converted into a real star payment.
    [HarmonyPostfix, HarmonyPatch(typeof(Hook), nameof(Hook.ShouldPayExcessEnergyCostWithStars))]
    private static void Conversion(Player player, ref bool __result)
    {
        if (__result && _energy && player.PlayerCombatState is { } state && Infinite(state, Tool.Energy))
            __result = false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.LoseEnergy))]
    private static bool SpendEnergy(PlayerCombatState __instance, decimal amount) =>
        amount <= 0 || !Infinite(__instance, Tool.Energy);

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.LoseStars))]
    private static bool SpendStars(PlayerCombatState __instance, decimal amount) =>
        amount <= 0 || !Infinite(__instance, Tool.Stars);
}
