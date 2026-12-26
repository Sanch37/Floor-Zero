using System;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static class SelectionUi
{
    internal static string NameOf(AbstractModel model)
    {
        try
        {
            return model switch
            {
                CharacterModel c => c.Title.GetFormattedText(),
                MonsterModel m => m.Title.GetFormattedText(),
                _ => model.Id.Entry
            };
        }
        catch { return model.Id.Entry; }
    }

    internal static void OpenHeroes(Control anchor)
    {
        if (!Arena.Active || Arena.Busy || Arena.Editing || Modal || Arena.Player is not { } player ||
            !GodotObject.IsInstanceValid(anchor) || !anchor.IsVisibleInTree()) return;
        var heroes = Arena.Heroes.ToArray();
        if (heroes.Length == 0) return;

        const int width = 386, pad = 8, rowHeight = 62, gap = 4, footer = 36;
        const int top = pad + DifficultyUi.HeaderHeight;
        const int stride = rowHeight + gap, innerWidth = width - pad * 2;
        // Catch outside clicks without dimming the fight or playing a card underneath.
        var outside = new Control
        {
            Name = "TrainingHeroes", MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        };
        outside.GuiInput += e =>
        {
            if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right }) return;
            outside.AcceptEvent();
            ClosePanel();
        };
        var menu = Place(outside, new Panel
        {
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        }, 0, 0, width, 0);
        menu.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        DifficultyUi.AddSelector(menu, pad, innerWidth);
        var scroll = Place(menu, new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            MouseForcePassScrollEvents = false
        }, pad, top, innerWidth, 0);
        var rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", gap);
        scroll.AddChild(rows);
        var hint = Text(menu, Lang.Text("切换角色会重置牌组和物品"), pad, 0, innerWidth, footer, 16, Muted);
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        Button? selected = null;
        foreach (var hero in heroes)
        {
            bool current = hero.Id == player.Character.Id;
            var row = ActionButton(rows, "", 0, 0, innerWidth, rowHeight, () =>
            {
                if (hero.Id == Arena.Player?.Character.Id) ClosePanel();
                else _ = Arena.ChooseHero(hero);
            }, current);
            row.CustomMinimumSize = new Vector2(0, rowHeight);
            row.MouseForcePassScrollEvents = true;
            if (Portrait(hero) is { } texture)
                Place(row, new TextureRect
                {
                    Texture = texture, MouseFilter = Control.MouseFilterEnum.Ignore,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
                }, 8, 5, 52, 52);
            var title = Text(row, NameOf(hero), 70, 0, 0, rowHeight, 21, current ? Gold : Cream);
            title.AnchorRight = 1;
            title.OffsetRight = current ? -42 : -10;
            if (current)
            {
                selected = row;
                // Draw the tick independently of the active language's font coverage.
                var tick = new Line2D
                {
                    DefaultColor = Gold, Width = 3.5f, Antialiased = true,
                    Position = new Vector2(row.Size.X - 34, rowHeight / 2),
                    Points = [new(0, 0), new(7, 7), new(20, -8)]
                };
                row.AddChild(tick);
                row.Resized += () => tick.Position = new Vector2(row.Size.X - 34, rowHeight / 2);
            }
        }

        void AlignMenu()
        {
            if (!outside.IsInsideTree() || !GodotObject.IsInstanceValid(anchor) || !anchor.IsInsideTree()) return;
            // The top bar and the training controls are on different canvas layers.
            var transform = outside.GetGlobalTransformWithCanvas().AffineInverse() * anchor.GetGlobalTransformWithCanvas();
            var portrait = transform * new Rect2(Vector2.Zero, anchor.Size);
            var room = outside.Size - new Vector2(8, portrait.End.Y + 6);
            float scale = Math.Clamp(Math.Min(transform.Y.Length(),
                Math.Min(room.X / width, room.Y / (top + pad + rowHeight + footer))), 0.1f, 1.25f);
            int fit = (int)((room.Y / scale - top - pad - footer + gap) / stride);
            int visible = Math.Clamp(fit, 1, Math.Min(8, heroes.Length));
            int height = visible * stride - gap;
            scroll.Size = new Vector2(innerWidth, height);
            hint.Position = new Vector2(pad, top + height + 2);
            menu.Size = new Vector2(width, height + top + pad + footer);
            menu.Scale = Vector2.One * scale;
            menu.Position = new Vector2(Math.Clamp(portrait.Position.X, 4, Math.Max(4, outside.Size.X - width * scale - 4)),
                portrait.End.Y);
        }
        NHoverTipSet.Remove(anchor);
        outside.Resized += AlignMenu;
        OpenPanel(outside);
        AlignMenu();
        if (selected != null)
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(scroll) && scroll.IsVisibleInTree()) scroll.EnsureControlVisible(selected);
            }).CallDeferred();
    }

    internal static Texture2D? Portrait(CharacterModel hero)
    {
        try { if (hero.IconTexture is { } texture) return texture; }
        catch (Exception ex) { Plugin.Log.Warn("角色头像加载失败 " + ex.Message); }
        try { return hero.CharacterSelectIcon; }
        catch (Exception ex) { Plugin.Log.Warn("角色选择图标加载失败 " + ex.Message); return null; }
    }

    internal static string OpponentHint(MonsterModel monster) =>
        NameOf(monster) + "  ·  " + monster.Id.Entry + "\n" +
        (BattleRules.IsGroup(monster) ? Lang.Text("与所需同伴一起出场") : Lang.Text("可独立出场")) + Lang.Text("，保留当前牌组、遗物和剩余药水");
}
