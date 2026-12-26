using System;
using System.IO;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx.Utilities;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

[HarmonyPatch]
internal static class Presentation
{
    private const int Width = 422;
    private static readonly float[] Rates = [.25f, .5f, 1f, 2f];
    private static readonly Button[] Choices = new Button[4];
    private static NCursorManager? _cursor;
    private static bool _cursorWanted;
    private static Control? _strip, _shield;
    private static float _layoutWidth;
    private static Button _pause = null!, _hide = null!;
    private static Key _hotkey = Key.F8;
    private static bool _paused, _listening, _scaled;
    private static float _rate = 1f;
    internal static float Rate => _rate;
    internal static void RestoreRate(float rate) => SetRate(rate, false);
    private static float _nativeHit = 1f;
    private static double _previous = 1;
    internal static bool Hidden { get; private set; }
    internal static bool Capturing => Hidden || _paused || _listening;
    internal static string HideKey => _hotkey.ToString();
    private static string KeyPath => ProjectSettings.GlobalizePath("user://TrainingGround/hide-key.txt");

    internal static void Attach()
    {
        _hotkey = Key.F8;
        try
        {
            if (File.Exists(KeyPath) && Enum.TryParse<Key>(File.ReadAllText(KeyPath), out var key) && ValidKey(key))
                _hotkey = key;
        }
        catch (Exception e) { Plugin.Log.Warn("无法读取界面快捷键 " + e.Message); }

        _shield = new Control { Name = "TrainingInputGuard", Visible = false, MouseFilter = Control.MouseFilterEnum.Stop };
        Hud.AddChild(_shield);
        _shield.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _strip = Place(Hud, new Control
        {
            Name = "TrainingPlayback", Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore
        }, 0, 0, Width, 38);
        _pause = ActionButton(_strip, Lang.Text("暂停"), 0, 0, 68, 38, () => SetRate(_rate, !_paused));
        _pause.TooltipText = Lang.Text("暂停或继续战斗　Esc 恢复");
        for (int i = 0; i < Rates.Length; i++)
        {
            float rate = Rates[i];
            var btn = ActionButton(_strip, rate.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "×",
                72 + i * 60, 0, 56, 38, () => { SetRate(rate, false); TrainingPreferences.Changed(); });
            btn.AddThemeFontSizeOverride("font_size", 17);
            Choices[i] = btn;
        }
        _hide = ActionButton(_strip, "", 312, 0, 110, 38, HideUi);
        _hide.AddThemeFontSizeOverride("font_size", 17);
        _hide.GuiInput += e =>
        {
            if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right }) return;
            _hide.AcceptEvent();
            _listening = !_listening;
            Render();
        };
        Render();
    }

    private static void Render()
    {
        if (_strip == null) return;
        _pause.Text = _paused ? Lang.Text("继续") : Lang.Text("暂停");
        _hide.Text = _listening ? Lang.Text("请按键…") : Lang.Fmt($"纯净 {_hotkey}");
        _hide.TooltipText = _listening ? Lang.Text("按字母、数字或功能键设置，Esc 取消") :
            Lang.Fmt($"纯净展示会隐藏界面、鼠标、版本号和战斗提示。按 {_hotkey} 或 Esc 恢复，右键可更改快捷键");
        for (int i = 0; i < Choices.Length; i++)
        {
            bool selected = Rates[i] == _rate && !_paused;
            var b = Choices[i];
            b.AddThemeColorOverride("font_color", selected ? Gold : Cream);
            b.AddThemeStyleboxOverride("normal", selected ? Box("1f5553", "d4b368", 11, 2) :
                Box("172f3bea", "4c7981", 11));
        }
    }

    // Hit stop is driven by real time. Combine its short slowdown with the
    // requested speed so the final native write to 1 doesn't cancel slow motion.
    [HarmonyPrefix, HarmonyPatch(typeof(NHitStop), "SetTimeScale")]
    private static void HitStop(ref float timeScale)
    {
        if (!Arena.Active) return;
        _nativeHit = timeScale;
        if (_scaled) timeScale *= _paused ? 0f : _rate;
    }

    private static void SetRate(float rate, bool pause)
    {
        // A click during hit stop must not preserve its transient scale on exit.
        if (!_scaled) _previous = _nativeHit < 1f ? 1d : Engine.TimeScale;
        _paused = pause;
        _rate = rate;
        _scaled = pause || rate != 1f;
        Engine.TimeScale = pause ? 0d : _nativeHit * (_scaled ? rate : _previous);
        Render();
    }

    internal static void HideUi()
    {
        if (Hidden || !Arena.Ready || GameBlocked || (Modal && !Behaviors.Previewing) || _listening ||
            NCombatRoom.Instance is not { } room ||
            room.Ui.Hand.InCardPlay || room.Ui.Hand.IsInCardSelection ||
            NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection == true) return;
        Hidden = true;
        try
        {
            TrainingTips.Clear();
            StageView.RefreshPresentation(room);
            if (NGame.Instance?.CursorManager is { } cursor)
            {
                // The actual mouse mode may already be hidden by a controller.
                // Save the game's requested visibility so controller switching
                // still works after the recording.
                using var wanted = cursor.Get(NCursorManager.PropertyName._shouldShowCursor);
                _cursorWanted = wanted.AsBool();
                _cursor = cursor;
                cursor.SetCursorShown(false);
            }
        }
        catch (Exception e)
        {
            RestoreUi();
            Plugin.Log.Warn("无法进入纯净展示 " + e.Message);
        }
    }

    internal static void RestoreUi()
    {
        if (!Hidden) return;
        Hidden = false;
        if (GodotObject.IsInstanceValid(_cursor)) _cursor!.SetCursorShown(_cursorWanted);
        _cursor = null;
        StageView.RefreshPresentation(null);
    }

    internal static void Reset()
    {
        RestoreUi();
        if (_scaled) Engine.TimeScale = _previous;
        _paused = _scaled = _listening = false;
        _rate = _nativeHit = 1f;
        if (_strip != null) { _strip.Hide(); _shield!.Hide(); Render(); }
    }

    internal static void Detach()
    {
        Reset();
        _strip = _shield = null;
        _layoutWidth = 0;
        _pause = _hide = null!;
        Array.Clear(Choices);
    }

    internal static void Tick(bool available)
    {
        if (_strip == null) return;
        if (Hidden && Input.MouseMode != Input.MouseModeEnum.Hidden && GodotObject.IsInstanceValid(_cursor))
            _cursor!.SetCursorShown(false);
        if (Behaviors.Previewing)
        {
            _strip.Visible = _shield!.Visible = false;
            return;
        }
        if (!available || NCombatRoom.Instance is not { } room || !Arena.Ready)
        {
            if (Capturing)
            {
                RestoreUi();
                _listening = false;
                if (_paused) SetRate(_rate, false);
                else Render();
            }
            _strip.Visible = _shield!.Visible = false;
            return;
        }
        _shield!.Visible = Capturing;
        _strip.Visible = !Hidden && !room.Ui.Hand.IsInCardSelection && !room.Ui.Hand.InCardPlay &&
            NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection != true;
        if (!_strip.Visible || _layoutWidth == Hud.Size.X) return;
        _layoutWidth = Hud.Size.X;
        float scale = Math.Clamp(_layoutWidth / 1600f, .72f, 1f);
        _strip.Scale = Vector2.One * scale;
        _strip.Position = new Vector2((_layoutWidth - Width * scale) / 2, 91);
    }

    private static bool ValidKey(Key key) => key is >= Key.A and <= Key.Z or >= Key.F1 and <= Key.F12 or >= Key.Key0 and <= Key.Key9;

    internal static bool InputEvent(InputEvent input)
    {
        if (input is not InputEventKey { Pressed: true } key) return false;
        if (Behaviors.Previewing && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
        {
            if (key.Keycode == _hotkey)
            {
                if (!key.Echo) { if (Hidden) RestoreUi(); else HideUi(); }
                return true;
            }
            if (Behaviors.PlaybackKey(key)) return true;
        }
        if (key.Echo) return Capturing || (key.Keycode == _hotkey && Arena.Ready && !Blocked);
        if (key.Keycode == Key.Escape && Capturing)
        {
            if (_listening) { _listening = false; Render(); }
            else if (Hidden) RestoreUi();
            else SetRate(_rate, false);
            return true;
        }
        if (_listening)
        {
            if (!ValidKey(key.Keycode)) return true;
            _hotkey = key.Keycode;
            _listening = false;
            Render();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
                File.WriteAllText(KeyPath, _hotkey.ToString());
            }
            catch (Exception e) { Plugin.Log.Warn("无法保存界面快捷键 " + e.Message); }
            return true;
        }
        if (key.Keycode == _hotkey && (Hidden || Arena.Ready && !Blocked) &&
            !key.AltPressed && !key.CtrlPressed && !key.MetaPressed)
        {
            if (Hidden) RestoreUi(); else HideUi();
            return true;
        }
        return Capturing;
    }
}
