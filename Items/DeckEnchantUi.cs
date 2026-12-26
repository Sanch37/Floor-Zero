using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static class DeckEnchantUi
{
    internal static Control Open(CardModel card, Action<EnchantmentModel?, int> apply)
    {
        var veil = new ColorRect
        {
            Name = "TrainingEnchantments", Color = new Color("020811bd"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        };
        var frame = Place(veil, new Panel { MouseForcePassScrollEvents = false }, 0, 0, 980, 660);
        frame.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        veil.GuiInput += e =>
        {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) ClosePanel();
        };
        veil.Resized += () => Center(frame, veil.Size);
        OpenPanel(veil);
        Center(frame, veil.Size);

        Text(frame, Lang.Text("卡牌附魔"), 37, 24, 310, 54, 34, Gold).HorizontalAlignment = HorizontalAlignment.Center;
        ShowCard(frame, card);
        var current = card.Enchantment;
        var currentText = current == null ? Lang.Text("尚未附魔") : Lang.Text("当前附魔  ") + ItemInfo.TitleOf(current) +
            (TrainingItems.CanAdjustAmount(current) ? " × " + current.Amount : "");
        Text(frame, currentText, 30, 504, 325, 52, 21, Aqua).HorizontalAlignment = HorizontalAlignment.Center;
        ActionButton(frame, Lang.Text("移除附魔"), 68, 573, 248, 54, () => apply(null, 0)).Disabled = current == null;

        var search = Field(376, 30, 426, 52);
        search.PlaceholderText = Lang.Text("搜索附魔名称或 ID");
        search.ClearButtonEnabled = true;
        ActionButton(frame, Lang.Text("返回"), 815, 30, 130, 52, ClosePanel);
        var scroll = Place(frame, new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, MouseForcePassScrollEvents = false
        }, 371, 100, 579, 293);
        var grid = new Control();
        scroll.AddChild(grid);
        var empty = Text(frame, "", 376, 190, 568, 72, 23, Muted);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Text(frame, "", 376, 405, 560, 40, 25, Gold);
        var description = Text(frame, "", 376, 449, 564, 102, 20, Cream);
        description.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        description.VerticalAlignment = VerticalAlignment.Top;
        description.MouseFilter = Control.MouseFilterEnum.Pass;
        var value = Field(506, 574, 72, 51);
        value.Alignment = HorizontalAlignment.Center;
        value.MaxLength = 2;
        var caption = Text(frame, Lang.Text("数值"), 376, 574, 70, 51, 22, Cream);
        var choices = new List<(EnchantmentModel Model, string Name, Button Button, Label Label)>();
        EnchantmentModel? selected = null;
        int amount = 1;
        var confirm = ActionButton(frame, "", 703, 573, 242, 54, () =>
        {
            if (selected != null && amount is >= 1 and <= 99) apply(selected, amount);
        }, true);
        Button minus = null!, plus = null!;
        minus = ActionButton(frame, "−", 449, 574, 51, 51, () => Adjust(-1));
        plus = ActionButton(frame, "+", 584, 574, 51, 51, () => Adjust(1));

        foreach (var model in TrainingItems.ChoicesFor(card)
            .OrderByDescending(e => e.Id == current?.Id).ThenBy(ItemInfo.TitleOf))
        {
            var name = ItemInfo.TitleOf(model);
            var button = ActionButton(grid, "", 0, 0, 266, 53, () => Pick(model));
            button.MouseForcePassScrollEvents = true;
            button.TooltipText = name + "  ·  " + model.Id.Entry;
            try
            {
                Place(button, new TextureRect
                {
                    Texture = model.Icon, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, MouseFilter = Control.MouseFilterEnum.Ignore
                }, 14, 7, 39, 39);
            }
            catch (Exception) { /* A missing Workshop icon should not hide the option. */ }
            var label = Text(button, name, 65, 0, 188, 53, 21, Cream);
            choices.Add((model, name, button, label));
        }
        value.TextChanged += _ => Refresh();
        search.TextChanged += _ => Filter();
        Filter();
        return veil;

        LineEdit Field(int x, int y, int w, int h)
        {
            var field = Place(frame, new LineEdit(), x, y, w, h);
            field.AddThemeStyleboxOverride("normal", Box("081420", "365365"));
            field.AddThemeStyleboxOverride("focus", Box("081420", "c8a466", 10, 2));
            field.AddThemeColorOverride("font_color", Cream);
            field.AddThemeColorOverride("font_placeholder_color", Muted);
            return field;
        }

        void Filter()
        {
            string query = search.Text.Trim();
            int i = 0;
            EnchantmentModel? first = null;
            foreach (var (model, name, button, _) in choices)
            {
                button.Visible = name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    model.Id.Entry.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!button.Visible) continue;
                first ??= model;
                button.Position = new Vector2(5 + i % 2 * 278, 3 + i / 2 * 61);
                ++i;
            }
            grid.CustomMinimumSize = new Vector2(552, (i + 1) / 2 * 61);
            scroll.ScrollVertical = 0;
            empty.Text = i > 0 ? "" : choices.Count == 0 ? Lang.Text("这张牌没有可用的附魔") : Lang.Text("未找到匹配的附魔");
            Pick(first);
        }

        void Pick(EnchantmentModel? choice)
        {
            selected = choice;
            foreach (var (model, _, button, label) in choices)
            {
                bool active = model == choice;
                button.AddThemeStyleboxOverride("normal", ArenaStyle.ButtonFace(active));
                label.AddThemeColorOverride("font_color", active ? Gold : Cream);
            }
            bool adjustable = choice != null && TrainingItems.CanAdjustAmount(choice);
            minus.Visible = plus.Visible = value.Visible = caption.Visible = adjustable;
            value.Text = adjustable && current != null && current.Id == choice?.Id
                ? Math.Clamp(current.Amount, 1, 99).ToString() : "1";
            confirm.Text = current == null ? Lang.Text("应用附魔") : current.Id == choice?.Id ? Lang.Text("更新附魔") : Lang.Text("替换附魔");
            Refresh();
        }

        void Adjust(int step)
        {
            value.Text = Math.Clamp(amount + step, 1, 99).ToString();
            Refresh();
        }

        void Refresh()
        {
            bool valid = int.TryParse(value.Text, out amount) && amount is >= 1 and <= 99;
            minus.Disabled = amount <= 1;
            plus.Disabled = amount >= 99;
            confirm.Disabled = selected == null || !valid ||
                (current != null && selected.Id == current.Id && (!value.Visible || current.Amount == amount));
            title.Text = selected == null ? "" : ItemInfo.TitleOf(selected);
            description.Text = description.TooltipText = selected == null ? "" :
                !valid ? Lang.Text("请输入 1 到 99 之间的整数。") : Describe(selected, card, amount);
        }
    }

    private static string Describe(EnchantmentModel choice, CardModel card, int amount)
    {
        try
        {
            var preview = TrainingItems.PreviewEnchantment(card, choice, amount);
            return ItemInfo.Plain(preview.DynamicDescription.GetFormattedText());
        }
        catch (Exception) { return choice.Id.Entry; }
    }

    private static void ShowCard(Panel frame, CardModel card)
    {
        NCard? node = null;
        try
        {
            node = NCard.Create(card);
            if (node != null)
            {
                frame.AddChild(node);
                node.MouseFilter = Control.MouseFilterEnum.Ignore;
                node.Scale = Vector2.One * .86f;
                node.Position = new Vector2(192, 292) - node.PivotOffset - (node.Size / 2 - node.PivotOffset) * node.Scale;
                node.UpdateVisuals(PileType.Deck, CardPreviewMode.Normal);
                return;
            }
        }
        catch (Exception ex)
        {
            node?.Hide();
            Plugin.Log.Warn("无法显示附魔卡牌预览 " + ex.Message);
        }
        Text(frame, ItemInfo.TitleOf(card), 34, 247, 316, 90, 26, Cream).HorizontalAlignment = HorizontalAlignment.Center;
    }
}
