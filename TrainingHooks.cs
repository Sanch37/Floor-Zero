using System;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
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

    [HarmonyPrefix, HarmonyPatch(typeof(NGame), nameof(NGame._Input))]
    internal static bool HandleTrainingInput(NGame __instance, InputEvent inputEvent)
    {
        if (!Arena.Active && StartMenu.Editing && inputEvent is InputEventKey { Keycode: Key.Escape, Pressed: true, Echo: false } &&
            StartMenu.Escape())
        {
            __instance.GetViewport().SetInputAsHandled();
            return false;
        }
        if (!Arena.Active) return true;
        var handled = Presentation.InputEvent(inputEvent) || StageView.Handle(inputEvent) ||
            DeckEditing.HandleInput(inputEvent) || (inputEvent switch
        {
            InputEventKey { Keycode: Key.Escape, Pressed: true, Echo: false } =>
                DrawPicker.Cancel() || ArenaUi.HandleEscape(),
            InputEventMouseButton { ButtonIndex: MouseButton.Right } click when !Presentation.Capturing =>
                RelicMenu.RightClick(__instance, click) || DrawPicker.RightClick(__instance, click) ||
                HandSwap.RightClick(__instance, click) || ArenaInput.RightClick(__instance, click),
            _ => false
        });
        if (!handled) return true;
        __instance.GetViewport().SetInputAsHandled();
        return false;
    }

    // Keep search text and navigation inside the gallery. Other screens
    // (including native relic pickers) get normal input as soon as it closes.
    [HarmonyPrefix, HarmonyPatch(typeof(NInputManager), nameof(NInputManager._UnhandledKeyInput))]
    internal static bool Keyboard() => !StartMenu.Editing && (!Arena.Active || !(ArenaUi.Modal || Presentation.Capturing));

    [HarmonyPrefix, HarmonyPatch(typeof(NInputManager), nameof(NInputManager._UnhandledInput))]
    internal static bool Controller() => !StartMenu.Editing && (!Arena.Active || !(ArenaUi.Modal || Presentation.Capturing));

    [HarmonyPrefix, HarmonyPatch(typeof(NPlayerHand), nameof(NPlayerHand._UnhandledInput))]
    internal static bool Hand() => !Arena.Active || !(ArenaUi.Modal || Presentation.Capturing);

    [HarmonyPrefix, HarmonyPatch(typeof(NHotkeyManager), nameof(NHotkeyManager._UnhandledInput))]
    internal static bool Hotkeys() => !Arena.Active || !(ArenaUi.Modal || Presentation.Capturing);

    // The transition is covered by our own blocking curtain. Avoid playing
    // the act and room fades in succession on every character change.
    [HarmonyPrefix, HarmonyPatch(typeof(NTransition), nameof(NTransition.RoomFadeOut))]
    internal static bool FadeOut(ref Task __result) => !Arena.Active || !Arena.Busy || Skip(ref __result);

    [HarmonyPrefix, HarmonyPatch(typeof(NTransition), nameof(NTransition.RoomFadeIn))]
    internal static bool FadeIn(ref Task __result) => !Arena.Active || !Arena.Busy || Skip(ref __result);

    [HarmonyPostfix, HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    internal static void CleanUp() => Arena.OnCleanUp();

    [HarmonyPrefix, HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
    internal static void Menu()
    {
        if (Arena.Active) Arena.Release();
    }
}
