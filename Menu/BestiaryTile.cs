using System;
using Godot;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static class BestiaryTile
{
    private const int Size = 144;
    private const float PaperValue = 0.65f;

    internal static Button Create(Control parent, Action clicked)
    {
        var button = ActionButton(parent, "", 0, 0, Size, Size, clicked);
        button.Name = "TrainingBestiary";
        button.Flat = true;
        button.SelfModulate = Colors.Transparent;
        // Keep the hit area and ArenaUi's screen scaling independent of the hover animation.
        var card = Place(button, new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore, PivotOffset = new Vector2(Size - 4, Size / 2)
        }, 0, 0, Size, Size);

        ShaderMaterial? paper = null;
        if (Load<Texture2D>("res://images/packed/common_ui/submenu_panel_short.png") is { } texture)
        {
            var panel = Image(card, texture, 0, 0, Size, Size);
            if (Load<Shader>("res://shaders/hsv.gdshader") is { } shader)
            {
                // BestiaryButton/BgPanel in compendium_submenu.tscn has its own HSV tint.
                paper = new ShaderMaterial { Shader = shader };
                paper.SetShaderParameter("h", 0.93f);
                paper.SetShaderParameter("s", 1.2f);
                paper.SetShaderParameter("v", PaperValue);
                panel.Material = paper;
            }
        }
        else Plate(card, 2, 2, Size - 4, Size - 4, "6e5137");

        // Only the native portrait is instantiated. The full submenu registers navigation.
        var art = Load<Texture2D>(NSubmenuPortrait.GetIconPath("COMPENDIUM_BESTIARY"));
        if (art != null)
        {
            if (Load<PackedScene>("res://scenes/screens/main_menu/submenu_portrait.tscn") is { } scene)
            {
                var portrait = scene.Instantiate<NSubmenuPortrait>();
                portrait.Texture = art;
                portrait.MouseFilter = Control.MouseFilterEnum.Ignore;
                portrait.Scale = Vector2.One * 0.39f;
                Place(card, portrait, 22, 31, 252, 192);
            }
            else Image(card, art, 22, 31, 98, 75);
        }
        Caption(card, Lang.Text("怪物图鉴"), art == null ? 37 : 4, 30, 20, new Color("efc851"));
        if (Load<Texture2D>("res://images/packed/common_ui/popup_confirm_button.png") is { } confirm)
            Image(card, confirm, 34, 106, 76, 34);
        else Plate(card, 35, 108, 74, 28, "34567a");
        Caption(card, Lang.Text("切换"), 107, 28, 16, Cream);

        Tween? tween = null;
        void Animate(float scale, float value, double seconds)
        {
            if (!GodotObject.IsInstanceValid(card) || !card.IsInsideTree()) return;
            tween?.Kill();
            tween = card.CreateTween().SetIgnoreTimeScale().SetParallel();
            if (scale <= 1f) tween.SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            tween.TweenProperty(card, "scale", Vector2.One * scale, seconds);
            if (paper != null) tween.TweenProperty(paper, "shader_parameter/v", value, seconds);
        }

        // Match NShortSubmenuButton's focus, press and release timing.
        button.MouseEntered += () => { if (!button.Disabled) Animate(1.02f, PaperValue + 0.2f, 0.05); };
        button.MouseExited += () => Animate(1f, PaperValue, 0.3);
        button.ButtonDown += () => Animate(0.98f, PaperValue, 0.2);
        button.ButtonUp += () => Animate(1f, PaperValue, 0.3);
        button.Draw += () => card.Modulate = button.Disabled ? Colors.DarkGray : Colors.White;
        return button;
    }

    private static T? Load<T>(string path) where T : Resource =>
        ResourceLoader.Exists(path) ? ResourceLoader.Load<T>(path) : null;

    private static TextureRect Image(Control parent, Texture2D texture, int x, int y, int w, int h) =>
        Place(parent, new TextureRect
        {
            Texture = texture, MouseFilter = Control.MouseFilterEnum.Ignore,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.Scale
        }, x, y, w, h);

    private static void Plate(Control parent, int x, int y, int w, int h, string color)
    {
        var plate = Place(parent, new Panel { MouseFilter = Control.MouseFilterEnum.Ignore }, x, y, w, h);
        plate.AddThemeStyleboxOverride("panel", Box(color, "b4915e", 8));
    }

    private static void Caption(Control parent, string text, int y, int h, int size, Color color)
    {
        var label = Text(parent, text, 0, y, Size, h, size, color);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.AddThemeColorOverride("font_outline_color", new Color("332f27"));
        label.AddThemeConstantOverride("outline_size", 4);
    }
}
