using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace TrainingGround;

// TotalFloor is normally computed from the history. Keep the real room list,
// map coordinates and ActFloor intact, including when a training run is replaced.
[HarmonyPatch(typeof(RunState), nameof(RunState.TotalFloor), MethodType.Getter)]
internal static class TrainingFloor
{
    private sealed record Floor(int Number, bool Offset = false);
    private static readonly ConditionalWeakTable<RunState, Floor> Overrides = new();

    internal static int? CurrentFloor => Arena.Player?.RunState is RunState run &&
        Overrides.TryGetValue(run, out var floor) && !floor.Offset ? floor.Number : null;

    // A fresh run for opening SL has empty room history. Keep the previous
    // encounter seed while allowing EnterRoomDebug to advance the floor normally.
    internal static void RestoreProgress(int total)
    {
        if (Arena.Player?.RunState is RunState run && !Overrides.TryGetValue(run, out _))
            Overrides.Add(run, new Floor(total - run.TotalFloor, true));
    }

    internal static bool ApplyFloor(int floor)
    {
        if (floor is < 0 or > PlayerTools.MaxValue || Arena.Player?.RunState is not RunState run) return false;
        Overrides.AddOrUpdate(run, new Floor(floor));
        NRun.Instance?.GlobalUi?.TopBar?.FloorIcon?.Initialize(run);
        if (Arena.Ready) ResourceRules.NotifyChanged();
        return true;
    }

    [HarmonyPostfix]
    private static void Postfix(RunState __instance, ref int __result)
    {
        if (Arena.Active && ReferenceEquals(Arena.Player?.RunState, __instance) &&
            Overrides.TryGetValue(__instance, out var floor))
            __result = floor.Offset ? __result + floor.Number : floor.Number;
    }
}
