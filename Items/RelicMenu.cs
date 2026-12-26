using System;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.addons.mega_text;

namespace TrainingGround;

internal static class RelicMenu
{
    private static (NRelicInventoryHolder Holder, RelicModel Relic, Vector2 Start)? _down;
    private static Control? _outside;
    private static TrainingItems? _pending;
    internal static bool Busy => _pending?.Current == true;

    internal static void Close()
    {
        _down = null;
        var menu = _outside;
        _outside = null;
        if (menu != null && GodotObject.IsInstanceValid(menu) && menu.IsVisibleInTree()) ArenaUi.ClosePanel();
    }

    internal static bool RightClick(NGame game, InputEventMouseButton click)
    {
        if (!Arena.Active || click.ButtonIndex != MouseButton.Right) return false;
        if (_outside != null && GodotObject.IsInstanceValid(_outside) && _outside.IsVisibleInTree())
        {
            if (!click.Pressed) Close();
            return true;
        }

        // Consume both edges of our gesture. Some relics use MousePressed for
        // abilities, others MouseReleased. Shift passes both through unchanged.
        var down = _down;
        _down = null;
        if (click.Pressed ? click.ShiftPressed : down == null) return false;
        try
        {
            if (ArenaUi.Blocked || NHoverTipSet.shouldBlockHoverTips ||
                (click.ButtonMask & MouseButtonMask.Left) != 0 ||
                NRun.Instance?.GlobalUi?.TargetManager?.LastTargetingFinishedFrame == game.GetTree().GetFrame() ||
                FindHolder(game) is not { } holder || holder.Relic?.Model is not { } relic ||
                Arena.Player is not { } player || player.Creature.CombatState is not { } battle)
                return down != null;
            var items = new TrainingItems(player, battle);
            if (!CanDiscard(items, holder, relic)) return down != null;
            if (click.Pressed) _down = (holder, relic, click.Position);
            else if (down is { } start && ReferenceEquals(start.Holder, holder) &&
                ReferenceEquals(start.Relic, relic) && start.Start.DistanceSquaredTo(click.Position) <= 144f)
                Open(items, holder, relic);
            return true;
        }
        catch (Exception ex)
        {
            Close();
            Plugin.Log.Error("训练场遗物菜单加载失败 " + ex);
            Arena.Notify(Lang.Text("无法打开遗物菜单"));
            return true;
        }
    }

    private static NRelicInventoryHolder? FindHolder(NGame game)
    {
        for (Node? node = game.GetViewport().GuiGetHoveredControl(); node is Control; node = node.GetParent())
            if (node is NRelicInventoryHolder holder) return holder;
        return null;
    }

    private static bool CanDiscard(TrainingItems items, NRelicInventoryHolder holder, RelicModel relic) =>
        items.CanEdit && !Arena.Editing && !ArenaUi.GameBlocked && !Presentation.Capturing &&
        Arena.Player is { } player && player.PlayerCombatState?.Phase == PlayerTurnPhase.Play &&
        !player.Creature.IsDead && !CombatManager.Instance.PlayerActionsDisabled &&
        !CombatManager.Instance.IsPlayerReadyToEndTurn(player) &&
        RunManager.Instance.ActionExecutor is { IsRunning: false, IsPaused: false } &&
        RunManager.Instance.ActionQueueSet is { IsEmpty: true } &&
        NCombatRoom.Instance?.Ui?.Hand is { InCardPlay: false, IsInCardSelection: false } &&
        NRun.Instance?.GlobalUi is { } ui && ui.TargetManager?.IsInSelection != true &&
        GodotObject.IsInstanceValid(holder) && holder.IsVisibleInTree() && holder.IsEnabled &&
        ReferenceEquals(holder.Inventory, ui.RelicInventory) && ReferenceEquals(holder.Relic?.Model, relic) &&
        player.Relics.Any(r => ReferenceEquals(r, relic));

    private static void Open(TrainingItems items, NRelicInventoryHolder holder, RelicModel relic)
    {
        NHoverTipSet.Remove(holder);
        var outside = new Control
        {
            Name = "TrainingRelicMenu", MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        };
        outside.GuiInput += e =>
        {
            if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left } mouse) return;
            outside.AcceptEvent();
            if (!mouse.Pressed) Close();
        };
        outside.TreeExiting += () => { if (ReferenceEquals(_outside, outside)) _outside = null; };
        _outside = outside;
        ArenaUi.OpenPanel(outside);
        var popup = RelicCounter.Bind(relic) is { } counter
            ? CounterPopup(outside, items, holder, relic, counter)
            : DiscardPopup(outside, items, holder, relic);

        void Align()
        {
            if (!outside.IsInsideTree() || !GodotObject.IsInstanceValid(holder) || !holder.IsInsideTree()) return;
            var canvas = outside.GetGlobalTransformWithCanvas().AffineInverse() * holder.GetGlobalTransformWithCanvas();
            var bounds = canvas * new Rect2(Vector2.Zero, holder.Size);
            popup.Scale = Vector2.One * Math.Clamp(canvas.Y.Length(), 0.25f, 1.25f);
            var size = popup.Size * popup.Scale;
            var spot = new Vector2(bounds.GetCenter().X - size.X / 2, bounds.End.Y + 3);
            popup.Position = spot.Clamp(Vector2.Zero, (outside.Size - size).Max(Vector2.Zero));
            var side = bounds.GetCenter().X < outside.Size.X / 2 ? HoverTipAlignment.Right : HoverTipAlignment.Left;
            try { NHoverTipSet.CreateAndShow(popup, relic.HoverTips, side); }
            catch (Exception ex)
            {
                NHoverTipSet.Remove(popup);
                Plugin.Log.Warn("无法显示遗物说明 " + ex.Message);
            }
        }
        outside.Resized += Align;
        Align();
    }

    private static Control DiscardPopup(Control outside, TrainingItems items, NRelicInventoryHolder holder, RelicModel relic)
    {

        // Only the artwork and button enter the tree. NPotionPopup itself
        // requires a live bottle and registers potion, combat and input hooks.
        var scene = ResourceLoader.Load<PackedScene>("res://scenes/potions/potion_popup.tscn").Instantiate<Control>();
        Control popup;
        try
        {
            popup = scene.GetNode<Control>("Container");
            scene.RemoveChild(popup);
            outside.AddChild(popup);
            popup.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
            popup.Size = scene.Size.X > 0 && scene.Size.Y > 0 ? scene.Size : new Vector2(259, 239);
        }
        finally { scene.Free(); }

        var title = popup.GetNode<Control>("UseButton");
        title.FocusMode = Control.FocusModeEnum.None;
        title.MouseFilter = Control.MouseFilterEnum.Ignore;
        title.GetNode<Control>("Background").MouseFilter = Control.MouseFilterEnum.Ignore;
        var label = title.GetNode<MegaLabel>("Label");
        label.MouseFilter = Control.MouseFilterEnum.Ignore;
        if (relic.GetType().Assembly != typeof(RelicModel).Assembly)
        {
            label.OffsetBottom = -22;
            var hint = ArenaUi.Text(title, Lang.Text("Shift + 右键保留模组操作"), 3, 52, 230, 26, 16, ArenaUi.Muted);
            hint.HorizontalAlignment = HorizontalAlignment.Center;
        }
        label.SetTextAutoSize(ItemInfo.TitleOf(relic));
        var discard = popup.GetNode<NPotionPopupButton>("DiscardButton");
        discard.MouseFilter = Control.MouseFilterEnum.Stop;
        discard.GetNode<Control>("Background").MouseFilter = Control.MouseFilterEnum.Ignore;
        discard.GetNode<Control>("Label").MouseFilter = Control.MouseFilterEnum.Ignore;
        discard.SetLocKey("POTION_POPUP.discard");
        discard.Released += _button =>
        {
            if (ReferenceEquals(_outside, outside)) _ = Discard(items, holder, relic);
        };
        return popup;
    }

    private static Control CounterPopup(Control outside, TrainingItems items, NRelicInventoryHolder holder,
        RelicModel relic, RelicCounter counter)
    {
        var panel = ArenaUi.Place(outside, new Panel
        {
            Name = "TrainingRelicCounter", MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        }, 0, 0, 326, 238);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        ArenaUi.Text(panel, ItemInfo.TitleOf(relic), 16, 12, 294, 44, 25, ArenaUi.Gold)
            .HorizontalAlignment = HorizontalAlignment.Center;
        var field = ArenaUi.Place(panel, new LineEdit
        {
            Text = counter.Amount.ToString(), Alignment = HorizontalAlignment.Center, SelectAllOnFocus = true
        }, 90, 64, 146, 48);
        field.AddThemeFontSizeOverride("font_size", 22);
        field.AddThemeColorOverride("font_color", ArenaUi.Aqua);
        field.AddThemeStyleboxOverride("normal", ArenaUi.Box("081420", "365365"));
        field.AddThemeStyleboxOverride("focus", ArenaUi.Box("081420", "d3b574", 10, 2));
        var hint = ArenaUi.Text(panel, "", 14, 117, 298, 34, 17, ArenaUi.Muted);
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        Button less = null!, more = null!;
        less = ArenaUi.ActionButton(panel, "−", 24, 64, 58, 48, () => Apply(-1));
        more = ArenaUi.ActionButton(panel, "+", 244, 64, 58, 48, () => Apply(1));
        ArenaUi.ActionButton(panel, Lang.Text("丢弃"), 24, 163, 119, 50, () =>
        {
            if (ReferenceEquals(_outside, outside)) _ = Discard(items, holder, relic);
        });
        ArenaUi.ActionButton(panel, Lang.Text("设定计数"), 153, 163, 149, 50, () => Apply(0), true);
        field.TextSubmitted += _ => Apply(0);
        Refresh();
        return panel;

        void Refresh()
        {
            int amount = counter.Amount;
            field.Text = amount.ToString();
            hint.Text = Lang.Fmt($"当前计数 {amount}　·　可设 0 至 {counter.Maximum}");
            less.Disabled = amount <= 0;
            more.Disabled = amount >= counter.Maximum;
        }

        void Apply(int step)
        {
            if (!ReferenceEquals(_outside, outside) || !ArenaUi.IsPanel(outside)) return;
            try
            {
                if (!CanDiscard(items, holder, relic)) { Close(); return; }
                int value;
                if (step != 0) value = Math.Clamp(counter.Amount + step, 0, counter.Maximum);
                else if (!PlayerTools.ReadAmount(field.Text, 0, out value) || value > counter.Maximum)
                {
                    hint.Text = Lang.Fmt($"请输入 0 至 {counter.Maximum} 之间的整数");
                    field.GrabFocus();
                    field.SelectAll();
                    return;
                }
                bool changed = counter.Set(value);
                Refresh();
                if (!changed) hint.Text = Lang.Fmt($"当前计数 {counter.Amount}，未能设为 {value}");
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"无法调整遗物计数 {relic.Id} {ex.Message}");
                hint.Text = Lang.Text("这件遗物暂时无法调整");
            }
        }
    }

    private static async Task Discard(TrainingItems items, NRelicInventoryHolder holder, RelicModel relic)
    {
        Close();
        try
        {
            if (!CanDiscard(items, holder, relic))
            {
                if (items.Current) Arena.Notify(Lang.Text("当前无法丢弃这件遗物"));
                return;
            }
            _pending = items;
            string result = await items.RemoveItem(relic);
            if (items.Current && result.Length > 0) Arena.Notify(result);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error("训练场丢弃遗物失败 " + ex);
            if (items.Current) Arena.Notify(Lang.Text("操作中断，请检查遗物栏"));
        }
        finally { if (ReferenceEquals(_pending, items)) _pending = null; }
    }
}
