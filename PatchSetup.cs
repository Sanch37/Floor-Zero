using System;
using HarmonyLib;

namespace TrainingGround;

// Called synchronously on the game thread. Each stage owns only its own patches,
// so a failed install can be retried without disturbing the earlier stages.
internal static class PatchSetup
{
    private static bool _menu, _input, _training;

    internal static void EnsureMenu() =>
        Install(ref _menu, "local.TrainingGround.Menu",
            static h => h.CreateClassProcessor(typeof(MainMenuEntry)).Patch());

    internal static void EnsureInput() =>
        Install(ref _input, "local.TrainingGround.Input",
            static h => h.CreateClassProcessor(typeof(InputHooks)).Patch());

    internal static void EnsureTraining()
    {
        if (_training) return;
        EnsureInput();
        // All unclassified hooks are training-only. Leave the guards installed
        // after exit so late victory/save callbacks still recognize old runs.
        Install(ref _training, "local.TrainingGround",
            static h => h.PatchAllUncategorized(typeof(PatchSetup).Assembly));
    }

    private static void Install(ref bool installed, string id, Action<Harmony> patch)
    {
        if (installed) return;
        var harmony = new Harmony(id);
        try
        {
            patch(harmony);
            installed = true;
        }
        catch
        {
            harmony.UnpatchAll(id);
            throw;
        }
    }
}
