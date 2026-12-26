using System;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models.Dread;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static class DifficultyUi
{
    internal const int HeaderHeight = 130;

    internal static void AddSelector(Panel menu, int pad, int width)
    {
        int preview = Difficulty.Ascension;
        Text(menu, Lang.Text("难度"), pad + 5, pad, 50, 50, 21, Cream);
        var label = Text(menu, "", pad + 108, pad, width - 250, 50, 18, Gold);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        var detail = Text(menu, "", pad + 5, pad + 49, width - 10, 47, 17, Cream);
        detail.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        detail.HorizontalAlignment = HorizontalAlignment.Center;
        var note = Text(menu, "", pad, pad + 96, width, 27, 16, Muted);
        note.HorizontalAlignment = HorizontalAlignment.Center;
        Button less = null!, more = null!, apply = null!;
        less = Arrow(pad + 56, -1);
        more = Arrow(pad + width - 138, 1);
        apply = ActionButton(menu, Lang.Text("应用"), pad + width - 82, pad, 82, 50,
            () => _ = Difficulty.Apply(preview), true);
        Refresh();

        Button Arrow(int x, int direction)
        {
            var button = ActionButton(menu, "", x, pad, 48, 50, () =>
            {
                preview = Math.Clamp(preview + direction, 0, Difficulty.Dread);
                Refresh();
            });
            button.AddChild(new Line2D
            {
                DefaultColor = Cream, Width = 3.5f, Antialiased = true,
                Position = new Vector2(24, 25),
                Points = [new(-5 * direction, -9), new(5 * direction, 0), new(-5 * direction, 9)]
            });
            return button;
        }

        void Refresh()
        {
            bool dread = preview == Difficulty.Dread;
            less.Disabled = preview == 0;
            more.Disabled = dread;
            less.Modulate = less.Disabled ? Colors.Gray : Colors.White;
            more.Modulate = more.Disabled ? Colors.Gray : Colors.White;
            apply.Disabled = preview == Difficulty.Ascension;
            apply.Text = apply.Disabled ? Lang.Text("当前") : Lang.Text("应用");
            label.Text = dread ? Lang.Text("恐惧") : $"A{preview}  " + Plain(AscensionHelper.GetTitle(preview, GameMode.Standard).GetFormattedText());
            detail.Text = dread ? Lang.Text("启用全部进阶和首领支配，首领更强。")
                : Plain(AscensionHelper.GetDescription(preview, GameMode.Standard).GetFormattedText());
            note.Text = Difficulty.Selected != null && !dread ? Lang.Text("应用后清除支配并重新挑战")
                : Lang.Text("应用后重新挑战，点顶部首领头像选择支配");
        }
    }

    internal static void OpenDominions(Control anchor)
    {
        if (!Arena.Active || Arena.Busy || Arena.Editing || Blocked || Arena.Player?.RunState is not RunState run)
            return;
        NHoverTipSet.Remove(anchor);
        var shade = new ColorRect
        {
            Name = "TrainingDominions", Color = new Color("020811bd"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        };
        var frame = Place(shade, new Panel
        {
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        }, 0, 0, 1240, 758);
        frame.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        shade.GuiInput += e =>
        {
            if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right }) return;
            shade.AcceptEvent();
            ClosePanel();
        };
        shade.Resized += () => Center(frame, shade.Size);
        Text(frame, Lang.Text("首领支配"), 38, 23, 180, 58, 35, Gold);
        Text(frame, Lang.Text("选择一项支配，切换至恐惧并重新挑战。切回普通进阶会清除支配。"), 215, 29, 664, 46, 20, Muted);
        ActionButton(frame, Lang.Text("返回战斗"), 1040, 26, 162, 52, ClosePanel);
        if (Difficulty.Selected != null)
            ActionButton(frame, Lang.Text("回到 A10"), 890, 26, 140, 52, () => _ = Difficulty.Apply(Difficulty.Dread - 1));

        var scroll = Place(frame, new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, MouseForcePassScrollEvents = false
        }, 34, 100, 1172, 622);
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 12);
        grid.AddThemeConstantOverride("v_separation", 6);
        scroll.AddChild(grid);
        Button? current = null;
        foreach (var choice in Difficulty.Choices)
        {
            bool selected = choice.Id == Difficulty.Selected?.Id;
            var row = ActionButton(grid, "", 0, 0, 570, 98,
                () => _ = Difficulty.Apply(Difficulty.Dread, choice), selected);
            row.CustomMinimumSize = new Vector2(0, 98);
            row.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            row.MouseForcePassScrollEvents = true;
            if (selected) current = row;
            DrawChoice(row, choice, run, selected);
        }
        if (Difficulty.Choices.Count == 0)
            Text(frame, Lang.Text("暂无可用的首领支配"), 45, 116, 600, 50, 24, Muted);
        OpenPanel(shade);
        Center(frame, shade.Size);
        if (current != null)
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(scroll) && scroll.IsVisibleInTree()) scroll.EnsureControlVisible(current);
            }).CallDeferred();
    }

    private static void DrawChoice(Button row, Difficulty.Choice choice, RunState run, bool selected)
    {
        string title = choice.Boss.Id.Entry, detail = choice.Id;
        try
        {
            title = Plain(choice.Boss.Title.GetFormattedText());
            // Dynamic descriptions such as Kaiser Crab's read the current player count.
            var preview = (DominionModel)choice.Power.MutableClone();
            preview.RunState = run;
            detail = Plain(preview.Description.GetFormattedText());
            var path = ImageHelper.GetRoomIconPath(MapPointType.Boss, RoomType.Boss, choice.Boss.Id);
            if (path != null && ResourceLoader.Exists(path))
                Place(row, new TextureRect
                {
                    Texture = ResourceLoader.Load<Texture2D>(path), MouseFilter = Control.MouseFilterEnum.Ignore,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
                }, 14, 12, 74, 74);
        }
        catch (Exception e) { Plugin.Log.Warn($"无法完整显示支配 {choice.Id} {e.Message}"); }
        Text(row, title, 98, 8, 367, 34, 23, selected ? Gold : Cream);
        if (selected) Text(row, Lang.Text("当前"), 486, 10, 66, 32, 19, Gold);
        var description = Text(row, detail, 98, 42, 450, 49, 18, Muted);
        description.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        description.VerticalAlignment = VerticalAlignment.Top;
        description.MaxLinesVisible = 2;
    }

    private static string Plain(string text) => Regex.Replace(text, @"\[[^\]]+\]", "");
}
