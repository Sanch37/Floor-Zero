using Godot;
using MegaCrit.Sts2.Core.ControllerInput;

namespace TrainingGround;

// The opening setup can itself open Preferences. Only the front dialog may
// receive focus, including when the player navigates past a panel edge.
internal sealed class MenuModal(Control background, Control shade, Control first)
{
    private static MenuModal? _top;
    private readonly MenuModal? _parent = _top;
    private readonly Control _root = shade;
    private readonly Control _initial = first;
    private readonly Control? _previous = shade.GetViewport().GuiGetFocusOwner();
    private readonly Control.FocusBehaviorRecursiveEnum _focus = background.FocusBehaviorRecursive;
    private readonly Control.MouseBehaviorRecursiveEnum _mouse = background.MouseBehaviorRecursive;
    private Control? _pressed;
    private bool _closed;

    internal static MenuModal Open(Control menu, Control shade, Control first)
    {
        var background = _top?._root ?? menu;
        var modal = new MenuModal(background, shade, first);
        _top = modal;
        try
        {
            shade.TreeExiting += modal.Close;
            shade.Theme.SetStylebox("focus", "Button", ArenaUi.Box("00000000", "e2be72", 9, 2));
            shade.FocusBehaviorRecursive = Control.FocusBehaviorRecursiveEnum.Enabled;
            shade.MouseBehaviorRecursive = Control.MouseBehaviorRecursiveEnum.Enabled;
            background.FocusBehaviorRecursive = Control.FocusBehaviorRecursiveEnum.Disabled;
            background.MouseBehaviorRecursive = Control.MouseBehaviorRecursiveEnum.Disabled;
            first.GrabFocus();
            return modal;
        }
        catch
        {
            modal.Close();
            throw;
        }
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        if (GodotObject.IsInstanceValid(_root)) _root.TreeExiting -= Close;
        bool wasTop = _top == this;
        if (wasTop) _top = _parent is { _closed: false } ? _parent : null;
        if (!GodotObject.IsInstanceValid(background)) return;
        background.FocusBehaviorRecursive = _focus;
        background.MouseBehaviorRecursive = _mouse;
        if (wasTop && GodotObject.IsInstanceValid(_previous) && _previous!.IsVisibleInTree() &&
            !_previous.IsQueuedForDeletion() && _previous.GetFocusModeWithOverride() != Control.FocusModeEnum.None)
            _previous.GrabFocus();
    }

    internal static bool HandleInput(InputEvent input)
    {
        if (input is InputEventKey { Keycode: Key.Escape } ||
            input is InputEventAction back && (back.Action == MegaInput.cancel || back.Action == MegaInput.back ||
                back.Action == MegaInput.pauseAndBack))
        {
            if (input.IsPressed() && !input.IsEcho()) StartMenu.Escape();
            return true;
        }
        if (_top is not { } modal || input is not (InputEventKey or InputEventAction or InputEventJoypadButton))
            return false;
        var focus = modal._root.GetViewport().GuiGetFocusOwner();
        if (focus == null || !modal._root.IsAncestorOf(focus))
        {
            modal._initial.GrabFocus();
            focus = modal._initial;
        }

        // Steam Input maps confirm to ui_select. Plain Godot buttons listen for
        // ui_accept. Keep that normal path and handle only the translated action.
        if (input is not InputEventAction select || select.Action != MegaInput.select) return false;
        if (select.Pressed) modal._pressed = focus;
        else
        {
            bool activate = modal._pressed == focus;
            modal._pressed = null;
            if (activate && focus is Button { Disabled: false } button) button.EmitSignal(BaseButton.SignalName.Pressed);
            else if (activate && focus is LineEdit edit) edit.Edit();
        }
        return true;
    }
}
