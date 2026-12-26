using System;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace TrainingGround;

// Load the game's UI resources through Godot so texture replacements and the
// installed language fonts are respected. No game art is shipped with the mod.
internal static class ArenaStyle
{
    private const string PauseFace = "res://images/ui/reward_screen/reward_item_button.png";
    private const string Tip = "res://images/ui/hover_tip.png";
    private const string CheckOn = "res://images/atlases/ui_atlas.sprites/checkbox_ticked.tres";
    private const string CheckOff = "res://images/atlases/ui_atlas.sprites/checkbox_unticked.tres";
    private static Texture2D? _face, _panel, _checkOn, _checkOff;
    private static Font? _bold;
    private static readonly Color Outline = new("14232b");

    private static Texture2D? Load(string path) =>
        ResourceLoader.Exists(path) ? ResourceLoader.Load<Texture2D>(path) : null;

    internal static Theme CreateTheme()
    {
        _face = Load(PauseFace);
        _panel = Load(Tip);
        _checkOn = Load(CheckOn);
        _checkOff = Load(CheckOff);
        _bold = FontManager.GetSubstituteFont(Lang.Code, FontType.Bold);
        var theme = new Theme { DefaultFontSize = 21 };
        if (FontManager.GetSubstituteFont(Lang.Code, FontType.Regular) is { } regular)
            theme.DefaultFont = regular;
        if (_bold != null) theme.SetFont("font", "Button", _bold);
        foreach (string kind in new[] { "Label", "Button", "LineEdit", "TooltipLabel", "OptionButton", "PopupMenu" })
        {
            theme.SetColor("font_color", kind, ArenaUi.Cream);
            theme.SetColor("font_outline_color", kind, Outline);
            theme.SetConstant("outline_size", kind, 4);
        }
        var tip = Panel();
        tip.ContentMarginTop = tip.ContentMarginBottom = 12;
        tip.ContentMarginLeft = tip.ContentMarginRight = 18;
        theme.SetStylebox("panel", "TooltipPanel", tip);
        theme.SetStylebox("panel", "PopupMenu", tip);
        theme.SetFontSize("font_size", "TooltipLabel", 19);
        return theme;
    }

    internal static void Release()
    {
        _face = _panel = _checkOn = _checkOff = null;
        _bold = null;
    }

    internal static StyleBox Panel()
    {
        if (_panel == null) return ArenaUi.Box("172831", "806f50", 14, 2);
        // Same nine-patch boundaries as scenes/ui/hover_tip.tscn.
        var style = new StyleBoxTexture
        {
            Texture = _panel, TextureMarginLeft = 55, TextureMarginTop = 43,
            TextureMarginRight = 91, TextureMarginBottom = 32
        };
        style.SetContentMarginAll(0);
        return style;
    }

    internal static void Lettering(Label label, int size, bool gold)
    {
        if (_bold != null && (size >= 23 || gold)) label.AddThemeFontOverride("font", _bold);
        label.AddThemeColorOverride("font_outline_color", gold ? new Color("543f00") : Outline);
        label.AddThemeConstantOverride("outline_size", Math.Clamp(size / 4, 3, 10));
        label.AddThemeColorOverride("font_shadow_color", new Color("00000047"));
        label.AddThemeConstantOverride("shadow_offset_x", 2);
        label.AddThemeConstantOverride("shadow_offset_y", 3);
    }

    internal static StyleBox ButtonFace(bool selected) =>
        Face(selected ? Colors.White : new Color(.86f, .91f, .93f));

    private static StyleBox Face(Color tint, float grow = 0)
    {
        if (_face == null) return ArenaUi.Box("296a70", "79adb0", 10, 2);
        return new StyleBoxTexture
        {
            Texture = _face, ModulateColor = tint, ExpandMarginLeft = grow, ExpandMarginRight = grow,
            ExpandMarginTop = grow * .4f, ExpandMarginBottom = grow * .4f
        };
    }

    internal static void StyleButton(Button button, bool accent, int width, int height)
    {
        int size = height >= 60 ? 26 : height >= 50 ? 22 : 20;
        button.AddThemeFontSizeOverride("font_size", size);
        button.AddThemeColorOverride("font_color", accent ? ArenaUi.Gold : ArenaUi.Cream);
        button.AddThemeColorOverride("font_hover_color", ArenaUi.Gold);
        button.AddThemeColorOverride("font_pressed_color", ArenaUi.Cream);
        button.AddThemeColorOverride("font_disabled_color", new Color("bccecf"));
        button.AddThemeColorOverride("font_outline_color", new Color("24545c"));
        button.AddThemeConstantOverride("outline_size", Math.Max(5, size / 3));
        button.AddThemeStyleboxOverride("normal", ButtonFace(accent));
        button.AddThemeStyleboxOverride("hover", Face(new Color(1.09f, 1.09f, 1.09f), Math.Min(5, width * .02f)));
        button.AddThemeStyleboxOverride("pressed", Face(new Color(.78f, .86f, .86f), -1));
        button.AddThemeStyleboxOverride("disabled", Face(new Color(.6f, .65f, .65f, .84f)));

        // SelfModulate leaves child icons and externally managed HUD scales alone.
        Tween? tween = null;
        void Brighten(bool hover)
        {
            if (!button.IsInsideTree() || button.IsQueuedForDeletion()) return;
            if (hover && !button.Disabled) SfxCmd.Play("event:/sfx/ui/clicks/ui_hover");
            if (button.Flat) return;
            tween?.Kill();
            tween = button.CreateTween().SetIgnoreTimeScale().SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Expo);
            tween.TweenProperty(button, "self_modulate", hover && !button.Disabled
                ? new Color(1.09f, 1.09f, 1.09f) : Colors.White, hover ? .06 : .24);
        }
        button.MouseEntered += () => Brighten(true);
        button.MouseExited += () => Brighten(false);
        button.ButtonDown += () => SfxCmd.Play("event:/sfx/ui/clicks/ui_click");
    }

    internal static void TickBox(Button button, string caption, bool on)
    {
        button.Alignment = HorizontalAlignment.Left;
        button.Text = "    " + caption;
        button.AddThemeFontSizeOverride("font_size", 23);
        button.AddThemeColorOverride("font_color", on ? ArenaUi.Cream : ArenaUi.Muted);
        button.AddThemeColorOverride("font_outline_color", Outline);
        button.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        button.AddThemeStyleboxOverride("hover", ArenaUi.Box("7aa8aa33", "00000000", 10, 0));
        button.AddThemeStyleboxOverride("pressed", ArenaUi.Box("15252d88", "00000000", 10, 0));
        var icon = button.GetNodeOrNull<TextureRect>("LockState") ??
            ArenaUi.Place(button, new TextureRect
            {
                Name = "LockState", MouseFilter = Control.MouseFilterEnum.Ignore,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
            }, button.Size.X - 60, (button.Size.Y - 46) / 2, 46, 46);
        icon.Texture = on ? _checkOn : _checkOff;
        if (icon.Texture == null) button.Text += on ? Lang.Text("      开") : Lang.Text("      关");
    }
}
