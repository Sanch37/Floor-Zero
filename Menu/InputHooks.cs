using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace TrainingGround;

[HarmonyPatch]
[HarmonyPatchCategory("Input")]
internal static class InputHooks
{
    [HarmonyPrefix, HarmonyPatch(typeof(NGame), nameof(NGame._Input))]
    internal static bool HandleTrainingInput(NGame __instance, InputEvent inputEvent)
    {
        if (StartMenu.Editing)
        {
            // Leave normal GUI events available to the top dialog's controls.
            if (MenuModal.HandleInput(inputEvent)) __instance.GetViewport().SetInputAsHandled();
            return false;
        }
        if (!Arena.Active) return true;
        var handled = Presentation.InputEvent(inputEvent) || Behaviors.PickPreviewTarget(inputEvent) ||
            StageView.Handle(inputEvent) ||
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

    private static bool AllowGameInput() => !StartMenu.Editing && AllowBattleInput();
    private static bool AllowBattleInput() => !Arena.Active || !(ArenaUi.Modal || Presentation.Capturing);

    [HarmonyPrefix, HarmonyPatch(typeof(NInputManager), nameof(NInputManager._UnhandledKeyInput))]
    internal static bool Keyboard() => AllowGameInput();

    [HarmonyPrefix, HarmonyPatch(typeof(NInputManager), nameof(NInputManager._UnhandledInput))]
    internal static bool Controller(InputEvent inputEvent) =>
        // Steam Input needs this mapping step for navigation. The hotkey
        // manager below stays blocked even for the translated actions.
        StartMenu.Editing
            ? inputEvent is InputEventJoypadButton or InputEventJoypadMotion or InputEventAction
            : AllowBattleInput();

    [HarmonyPrefix, HarmonyPatch(typeof(NHotkeyManager), nameof(NHotkeyManager._UnhandledInput))]
    internal static bool Hotkeys() => AllowGameInput();
}
