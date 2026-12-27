using System;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

[HarmonyPatch]
internal static class TrainingHooks
{
    private static bool Skip(ref Task result)
    {
        result = Task.CompletedTask;
        return false;
    }

    // Guard the actual storage layer as well as the normal save request. A
    // manually initiated save, abort, victory or death must not touch the slot.
    [HarmonyPrefix, HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRun))]
    internal static bool RequestSave(ref Task __result, AbstractRoom? preFinishedRoom) =>
        (!Arena.Active && !Arena.IsTrainingRoom(preFinishedRoom)) || Skip(ref __result);

    [HarmonyPrefix, HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), new[] { typeof(AbstractRoom) })]
    internal static bool RoomSave(ref Task __result, AbstractRoom? preFinishedRoom) =>
        (!Arena.Active && !Arena.IsTrainingRoom(preFinishedRoom)) || Skip(ref __result);

    [HarmonyPrefix, HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), new[] { typeof(SerializableRun), typeof(bool) })]
    internal static bool RunSave(ref Task __result) => !Arena.Active || Skip(ref __result);

    [HarmonyPrefix, HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.DeleteCurrentRun))]
    internal static bool Delete() => !Arena.Active;

    [HarmonyPrefix, HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.DeleteCurrentMultiplayerRun))]
    internal static bool DeleteMulti() => !Arena.Active;

    [HarmonyPrefix, HarmonyPatch(typeof(ProgressSaveManager), nameof(ProgressSaveManager.SaveProgress))]
    internal static bool Progress() => !Arena.Active;

    // The native victory continuation updates in-memory stats before calling
    // SaveProgress. Reject stale training rooms even after the menu has restored
    // the original progress object, while allowing live detached progress.
    [HarmonyPrefix, HarmonyPatch(typeof(SaveManager), nameof(SaveManager.UpdateProgressAfterCombatWon))]
    internal static bool VictoryProgress(CombatRoom combatRoom) =>
        !Arena.IsTrainingRoom(combatRoom) || Arena.IsCurrentRoom(combatRoom);

    // The vanilla continuation after each of these awaits writes to the global
    // combat manager (history, replay, events, and the current action queue).
    // Return the original Task for ordinary rooms, even after a training visit.
    [HarmonyPostfix, HarmonyPatch(typeof(Hook), nameof(Hook.AfterCombatEnd))]
    internal static void CombatEnding(CombatRoom room, ref Task __result) =>
        GuardSettlement(room, ref __result);

    [HarmonyPostfix, HarmonyPatch(typeof(Hook), nameof(Hook.AfterCombatVictory))]
    internal static void CombatVictory(CombatRoom room, ref Task __result) =>
        GuardSettlement(room, ref __result);

    private static void GuardSettlement(CombatRoom room, ref Task task)
    {
        if (!Arena.IsTrainingRoom(room) || (task.IsCompleted && Arena.IsCurrentRoom(room))) return;
        task = FinishInRoom(room, task);
    }

    private static async Task FinishInRoom(CombatRoom room, Task task)
    {
        // Observe even a late failure, without forwarding a stale listener's
        // exception to the next run. Live room errors retain their normal path.
        try { await task; }
        catch (Exception e) when (!Arena.IsCurrentRoom(room))
        {
            throw new OperationCanceledException("Training room closed", e);
        }
        if (!Arena.IsCurrentRoom(room)) throw new OperationCanceledException("Training room closed");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RunHistorySaveManager), nameof(RunHistorySaveManager.SaveHistory))]
    internal static bool History() => !Arena.Active;

    [HarmonyPrefix, HarmonyPatch(typeof(RunManager), nameof(RunManager.WriteReplay))]
    internal static bool Replay() => !Arena.Active;

    [HarmonyPrefix, HarmonyPatch(typeof(AchievementsUtil), nameof(AchievementsUtil.Unlock))]
    internal static bool Achievement(Player? localPlayer) =>
        !Arena.Active && !Arena.IsTrainingRun(localPlayer?.RunState);

    [HarmonyPostfix, HarmonyPatch(typeof(RunManager), "SetStartedWithNeowFlag")]
    internal static void SkipIntro(RunManager __instance)
    {
        if (Arena.Active && __instance.DebugOnlyGetState() is { } state)
            state.ExtraFields.StartedWithNeow = false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RunManager), nameof(RunManager.FinalizeStartingRelics))]
    internal static bool RestoreRelics(ref Task __result) =>
        !Arena.Active || !Arena.Restoring || Skip(ref __result);

    // Difficulty.ApplyDeckChange handles crossing the curse threshold separately.
    // Reapplying all starting effects could duplicate the curse and lose a slot.
    [HarmonyPrefix, HarmonyPatch(typeof(RunManager), nameof(RunManager.ApplyAscensionEffects))]
    internal static bool StartingPenalties() => !Arena.Active || !Arena.Restoring;

    [HarmonyPrefix, HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.Open))]
    internal static bool Map(NMapScreen __instance, ref NMapScreen __result)
    {
        if (!Arena.Active) return true;
        __result = __instance;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NCombatUi), "OnCombatWon")]
    internal static bool Win(CombatRoom room)
    {
        if (!Arena.Active) return !Arena.IsTrainingRoom(room);
        if (Arena.IsCurrentRoom(room)) Arena.FinishFight(true);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NRun), nameof(NRun.ShowGameOverScreen))]
    internal static bool Loss(RunState ____state)
    {
        if (!Arena.Active) return !Arena.IsTrainingRun(____state);
        if (ReferenceEquals(____state, Arena.Player?.RunState)) Arena.FinishFight(false);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NPauseMenu), "OnGiveUpButtonPressed")]
    internal static bool GiveUp()
    {
        if (!Arena.Active) return true;
        _ = Arena.Exit(fromPauseMenu: true);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NPauseMenu), "OnSaveAndQuitButtonPressed")]
    internal static bool SaveQuit() => GiveUp();

    [HarmonyPostfix, HarmonyPatch(typeof(NPauseMenu), nameof(NPauseMenu.OnSubmenuOpened))]
    internal static void Pause(NPauseMenu __instance)
    {
        if (!Arena.Active) return;
        if (__instance.FindChild("SaveAndQuit", true, false)?.GetNodeOrNull<Label>("Label") is { } label)
            label.Text = Lang.Text("退出训练场");
        if (__instance.FindChild("GiveUp", true, false) is Control giveUp) giveUp.Visible = false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NPlayerHand), nameof(NPlayerHand._UnhandledInput))]
    internal static bool Hand() => !Arena.Active || !(ArenaUi.Modal || Presentation.Capturing);

    // The transition is covered by our own blocking curtain. Avoid playing
    // the act and room fades in succession on every character change.
    [HarmonyPrefix, HarmonyPatch(typeof(NTransition), nameof(NTransition.RoomFadeOut))]
    internal static bool FadeOut(ref Task __result) => !Arena.Active || !Arena.Busy || Skip(ref __result);

    [HarmonyPrefix, HarmonyPatch(typeof(NTransition), nameof(NTransition.RoomFadeIn))]
    internal static bool FadeIn(ref Task __result) => !Arena.Active || !Arena.Busy || Skip(ref __result);

    [HarmonyPostfix, HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    internal static void CleanUp() => Arena.OnCleanUp();
}
