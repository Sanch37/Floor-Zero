using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace TrainingGround;

[HarmonyPatch]
internal static class DeckEditing
{
    private enum Mode { View, Upgrade, Downgrade, UpgradeAll, Enchant, Apply, Copy, Remove, Order, Reset, Undo }
    private static Visit? _visit;
    private static TrainingItems? _pending;
    internal static bool Busy => _pending?.Current == true;
    internal static void Close() => _visit?.Detach();
    internal static bool ClosePicker() => _visit?.ClosePicker() == true;

    internal static bool HandleInput(InputEvent input)
    {
        if (!Arena.Active || input is not InputEventKey { Echo: false } key) return false;
        if (key.Keycode == Key.Shift && _visit is { Selection: Mode.Upgrade, Top: true } active)
            active.RefreshMarks(key.Pressed);
        if (key is not { Keycode: Key.Z, Pressed: true, CtrlPressed: true, AltPressed: false, ShiftPressed: false } ||
            !Arena.Ready || Arena.Busy || Arena.Editing || ArenaUi.Modal || Presentation.Capturing ||
            NOverlayStack.Instance?.ScreenCount > 0 || NModalContainer.Instance?.OpenModal != null ||
            NGame.Instance?.GetViewport().GuiGetFocusOwner() is LineEdit or TextEdit) return false;
        if (_visit?.Top == true)
        {
            _visit.Edit(Mode.Undo);
            return true;
        }
        if ((ArenaUi.Blocked && !ItemCompendium.CardPage) || !TrainingItems.HasDeckUndo ||
            Arena.Player is not { } player || player.Creature.CombatState is not { } battle) return false;
        var items = new TrainingItems(player, battle);
        if (!items.CanEdit) return false;
        _pending = items;
        try { ItemCompendium.ReportUndo(items.UndoCardEdit()); }
        catch (Exception e)
        {
            Plugin.Log.Error("训练牌组撤销失败 " + e);
            ItemCompendium.ReportUndo(Lang.Text("撤销中断，请检查牌组"));
        }
        finally { _pending = null; }
        return true;
    }

    // Native grids discard all rows on sort/resize and recycle individual rows on scroll.
    [HarmonyPrefix, HarmonyPatch(typeof(NCardGrid), "InitGrid", new Type[] { })]
    private static void BeforeRebuild(NCardGrid __instance)
    {
        if (_visit is { } visit && ReferenceEquals(__instance, visit.Grid)) visit.ClearMarks();
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCardGrid), "InitGrid", new Type[] { })]
    private static void AfterRebuild(NCardGrid __instance)
    {
        if (_visit is { } visit && ReferenceEquals(__instance, visit.Grid))
            visit.RefreshMarks(Input.IsKeyPressed(Key.Shift));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCardGrid), "AssignCardsToRow")]
    private static void Row(NCardGrid __instance, List<NGridCardHolder> row)
    {
        if (_visit is { } visit && ReferenceEquals(__instance, visit.Grid))
            visit.RefreshMarks(Input.IsKeyPressed(Key.Shift), row);
    }

    private static bool CanHighlight(Mode selection, CardModel card, bool shift,
        IReadOnlyList<EnchantmentModel>? choices) => selection switch
    {
        Mode.Upgrade when !shift => card.IsUpgradable,
        Mode.Upgrade or Mode.Downgrade => card.IsUpgraded,
        Mode.Enchant => card.Enchantment != null || choices!.Any(e => TrainingItems.CanEnchant(card, e)),
        Mode.Copy or Mode.Remove => true,
        _ => false
    };

    [HarmonyPostfix, HarmonyPatch(typeof(NDeckViewScreen), nameof(NDeckViewScreen.ShowScreen))]
    private static void Opened(Player player, NDeckViewScreen? __result)
    {
        if (!Arena.Active || !Arena.Ready || !ReferenceEquals(Arena.Player, player) ||
            player.Creature.CombatState is not { } battle || __result == null ||
            NCapstoneContainer.Instance?.CurrentCapstoneScreen != __result) return;
        try
        {
            Close();
            _visit = new Visit(__result, new TrainingItems(player, battle), player);
            _visit.Mount();
        }
        catch (Exception e)
        {
            Close();
            Plugin.Log.Error("训练牌组编辑按钮加载失败 " + e);
        }
    }

    // Only intercept primary clicks in the exact grid we augmented. The
    // separate AltPressed signal still opens the game's card inspector.
    [HarmonyPrefix, HarmonyPatch(typeof(NCardGrid), "OnHolderPressed")]
    private static bool Card(NCardGrid __instance, NCardHolder holder)
    {
        if (!Arena.Active || _visit is not { } visit || !ReferenceEquals(__instance, visit.Grid) ||
            visit.Selection == Mode.View || !visit.Top) return true;
        if (!ArenaUi.Modal && !holder.IsQueuedForDeletion() && holder.CardModel is { } card)
        {
            var action = visit.Selection == Mode.Upgrade && Input.IsKeyPressed(Key.Shift)
                ? Mode.Downgrade : visit.Selection;
            visit.Edit(action, card);
        }
        return false;
    }

    private sealed class Visit(NDeckViewScreen screen, TrainingItems items, Player player)
    {
        private readonly NButton _back = screen.GetNode<NButton>("BackButton");
        internal readonly NCardGrid Grid = screen.GetNode<NCardGrid>("CardGrid");
        internal Mode Selection { get; private set; }
        private Control _tools = null!;
        private Label _status = null!;
        private readonly Dictionary<Mode, (Button Button, string Title, string Verb)> _modes = new();
        private readonly Dictionary<NGridCardHolder, (Color Original, bool Lit)> _marks = new();
        private readonly Dictionary<NGridCardHolder, Label> _numbers = new();
        private Button _clearOrder = null!;
        private Control? _picker;
        private NOverlayStack? _overlays;

        internal bool Top => ReferenceEquals(_visit, this) && items.Current &&
            GodotObject.IsInstanceValid(screen) && screen.IsVisibleInTree() && _back.IsEnabled &&
            NCapstoneContainer.Instance?.CurrentCapstoneScreen == screen;

        internal void Mount()
        {
            _tools = new Control
            {
                Name = "TrainingDeckEditing", Theme = ArenaUi.Theme,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            screen.AddChild(_tools);
            _status = ArenaUi.Text(_tools, "", 0, 0, 160, 65, 18, ArenaUi.Cream);
            _status.HorizontalAlignment = HorizontalAlignment.Center;
            _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            const int height = 50, gap = 8;
            int y = 66;
            ModeButton(Mode.Upgrade, Lang.Text("升级卡牌"), Lang.Text("升级"), Lang.Text("点牌升级，按住 Shift 点牌降一级。"));
            AddButton(Lang.Text("我已神话"), () => Edit(Mode.UpgradeAll))
                .TooltipText = Lang.Text("将牌组中所有可升级的牌各升一级。");
            ModeButton(Mode.Downgrade, Lang.Text("降级卡牌"), Lang.Text("降级"), Lang.Text("点牌降一级，保留原有附魔。"));
            ModeButton(Mode.Enchant, Lang.Text("卡牌附魔"), Lang.Text("附魔"), Lang.Text("点牌选择附魔、调整数值或移除附魔。"));
            ModeButton(Mode.Copy, Lang.Text("复制卡牌"), Lang.Text("复制"), Lang.Text("保留升级和附魔，加入牌组和手牌。手牌已满时进入弃牌堆。"));
            ModeButton(Mode.Remove, Lang.Text("删除卡牌"), Lang.Text("删除"), Lang.Text("从牌组和本场战斗中删除选中的这张牌。"));
            ModeButton(Mode.Order, Lang.Text("自定义牌序"), Lang.Text("排序"), Lang.Text("依次点牌设置下场的起手和后续抽牌，再点取消。编号优先于先天和沉底，未选的牌照常洗牌。"));
            AddButton(Lang.Text("重置卡组"), () => Edit(Mode.Reset))
                .TooltipText = Lang.Text("立即恢复当前角色和难度的起始牌组，保留本场战斗、遗物和药水。");
            _tools.Size = new Vector2(160, y - gap);
            _clearOrder = ArenaUi.ActionButton(_tools, Lang.Text("清空牌序"), 6, -48, 148, 43, () =>
            {
                if (!Top || Arena.Editing || ArenaUi.Modal || Selection != Mode.Order) return;
                items.SetOrder(null, Lang.Text("清空牌序"));
                RefreshMarks(false);
            });
            _clearOrder.TooltipText = Lang.Text("取消所有编号，下场恢复正常洗牌。按 Ctrl + Z 可撤销。");
            _clearOrder.Hide();
            if (TrainingItems.HasDeckUndo) _status.Text = Lang.Text("Ctrl + Z 撤销");

            Button AddButton(string title, Action clicked)
            {
                var button = ArenaUi.ActionButton(_tools, title, 6, y, 148, height, clicked);
                y += height + gap;
                return button;
            }

            void ModeButton(Mode mode, string title, string verb, string tip)
            {
                var button = AddButton(title, () => Toggle(mode));
                button.TooltipText = tip + Lang.Text("再次点击此按钮退出。");
                _modes.Add(mode, (button, title, verb));
            }

            screen.TreeExiting += Detach;
            _back.ItemRectChanged += Place;
            _overlays = NOverlayStack.Instance;
            if (_overlays != null) _overlays.Changed += OverlayChanged;
            Place();
        }

        private void Place()
        {
            // The back arrow animates horizontally and adjusts its own height
            // on resize. Stay in the 175 px gutter reserved by the card grid.
            float bottom = _back.Position.Y - 22;
            float scale = Math.Clamp((bottom - 90) / (_tools.Size.Y + (Selection == Mode.Order ? 48 : 0)), .5f, 1f);
            _tools.Scale = Vector2.One * scale;
            _tools.Position = new Vector2(8, bottom - _tools.Size.Y * scale);
        }

        private void Toggle(Mode mode)
        {
            if (!Top || Arena.Editing || ArenaUi.Modal) return;
            Select(Selection == mode ? Mode.View : mode);
        }

        private void Select(Mode mode)
        {
            Selection = mode;
            _clearOrder.Visible = mode == Mode.Order;
            Place();
            foreach (var (key, (button, title, verb)) in _modes)
            {
                bool active = mode == key;
                button.Text = active ? Lang.Text("退出") + verb : title;
                button.AddThemeColorOverride("font_color", active ? ArenaUi.Gold : ArenaUi.Cream);
                button.AddThemeStyleboxOverride("normal", ArenaStyle.ButtonFace(active));
            }
            _status.Text = mode == Mode.View ? (TrainingItems.HasDeckUndo ? Lang.Text("Ctrl + Z 撤销") : "") : Lang.Text("左键点牌") + _modes[mode].Verb +
                (mode == Mode.Upgrade ? Lang.Text("\nShift + 左键降级") : Lang.Text("\n右键查看详情"));
            RefreshMarks(Input.IsKeyPressed(Key.Shift));
        }

        private void ShowOrder(IEnumerable<NGridCardHolder> holders)
        {
            var picks = OpeningOrder.Selected(player);
            int hand = OpeningOrder.HandSize(player) ?? 0;
            _status.Text = picks.Length == 0 ? Lang.Text("依次点牌排序\n重新挑战生效") : Lang.Fmt($"已排 {picks.Length} 张\n再点取消编号");
            _clearOrder.Disabled = picks.Length == 0;
            foreach (var holder in holders)
            {
                if (_numbers.Remove(holder, out var previous)) ClearNumber(previous);
                if (!GodotObject.IsInstanceValid(holder) || !holder.Visible || holder.CardModel is not { } card ||
                    holder.Hitbox == null) continue;
                int index = Array.IndexOf(picks, card);
                if (index < 0) continue;
                bool first = index < hand;
                int width = first ? 108 : 68;
                var label = ArenaUi.Text(holder, first ? Lang.Fmt($"起手 {index + 1}") : (index + 1).ToString(),
                    0, 0, width, 46, 25, first ? ArenaUi.Gold : ArenaUi.Cream);
                label.ZIndex = 3;
                label.Theme = ArenaUi.Theme;
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.AddThemeStyleboxOverride("normal", first ? ArenaUi.Box("3c2b14", "e1bc61", 12, 3) :
                    ArenaUi.Box("163b43", "74c6d1", 12, 3));
                label.Position = holder.Hitbox.GetTransform() *
                    (holder.Hitbox.Size * new Vector2(1, .5f) - new Vector2(width + 12, 96));
                _numbers.Add(holder, label);
            }
        }

        private static void ClearNumber(Label label)
        {
            if (!GodotObject.IsInstanceValid(label)) return;
            label.Hide();
            label.QueueFree();
        }

        internal void RefreshMarks(bool shift, IEnumerable<NGridCardHolder>? row = null)
        {
            if (row == null) ClearMarks();
            if (Selection == Mode.Order && items.Current && GodotObject.IsInstanceValid(Grid))
            {
                ShowOrder(row ?? Grid.CurrentlyDisplayedCardHolders);
                return;
            }
            if (Selection is not (Mode.Upgrade or Mode.Downgrade or Mode.Enchant) ||
                !items.Current || !GodotObject.IsInstanceValid(Grid)) return;
            var choices = Selection == Mode.Enchant ? TrainingItems.Enchantments : null;
            foreach (var holder in row ?? Grid.CurrentlyDisplayedCardHolders)
            {
                if (_marks.Remove(holder, out var mark)) Unmark(holder, mark);
                if (!GodotObject.IsInstanceValid(holder) || !holder.Visible || holder.CardNode?.CardHighlight == null ||
                    holder.CardModel is not { } card) continue;
                bool lit = CanHighlight(Selection, card, shift, choices);
                var original = holder.Modulate;
                _marks.Add(holder, (original, lit));
                if (lit) holder.CardNode.CardHighlight.AnimShow();
                else holder.Modulate = original * new Color(.62f, .62f, .62f);
            }
        }

        internal void ClearMarks()
        {
            foreach (var number in _numbers.Values) ClearNumber(number);
            _numbers.Clear();
            foreach (var (holder, mark) in _marks) Unmark(holder, mark);
            _marks.Clear();
        }

        private static void Unmark(NGridCardHolder holder, (Color Original, bool Lit) mark)
        {
            if (!GodotObject.IsInstanceValid(holder)) return;
            if (mark.Lit) holder.CardNode?.CardHighlight?.AnimHideInstantly();
            else holder.Modulate = new Color(mark.Original, holder.Modulate.A);
        }

        internal bool ClosePicker()
        {
            if (!ArenaUi.IsPanel(_picker)) return false;
            _picker = null;
            ArenaUi.ClosePanel();
            return true;
        }

        internal async void Edit(Mode action, CardModel? card = null, EnchantmentModel? enchantment = null, int amount = 0)
        {
            if (!Top || Arena.Busy || Arena.Editing || ArenaUi.Modal) return;
            if (action == Mode.Order && card != null)
            {
                items.ToggleOrder(card);
                RefreshMarks(false);
                return;
            }
            _pending = items;
            try
            {
                // ContentsChanged rebuilds holders. Let the current release
                // finish before replacing the node that emitted the signal.
                var tree = screen.GetTree();
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                if (!Top || ArenaUi.Modal) return;
                if (!items.CanEdit)
                {
                    _status.Text = Lang.Text("请等到自己的\n出牌阶段再编辑");
                    return;
                }
                if (action == Mode.Enchant)
                {
                    _picker = DeckEnchantUi.Open(card!, (choice, value) =>
                    {
                        if (ClosePicker()) Edit(Mode.Apply, card, choice, value);
                    });
                    return;
                }
                if (card == null && action != Mode.Undo) Select(Mode.View);
                _status.Text = Lang.Text("正在修改牌组");
                var scroll = Grid.GetNodeOrNull<Control>("%ScrollContainer");
                float y = scroll?.Position.Y ?? 0;
                var beforeEdit = TrainingItems.LastDeckEdit;
                string result = action switch
                {
                    Mode.Upgrade => await items.ChangeCard(card!, 1),
                    Mode.Downgrade => await items.ChangeCard(card!, -1),
                    Mode.UpgradeAll => items.UpgradeAll(),
                    Mode.Apply => items.SetEnchantment(card!, enchantment, amount),
                    Mode.Copy => await items.CopyCard(card!),
                    Mode.Remove => await items.ChangeCard(card!, 0),
                    Mode.Reset => items.ResetDeck(),
                    Mode.Undo => items.UndoCardEdit(),
                    _ => throw new InvalidOperationException()
                };
                if (!Top) return;
                if (action == Mode.Undo && Selection == Mode.Order) RefreshMarks(false);
                if (!ReferenceEquals(beforeEdit, TrainingItems.LastDeckEdit) && TrainingItems.HasDeckUndo)
                {
                    if (action == Mode.Copy && result.Contains(Lang.Text("弃牌堆（手牌已满）"))) result = Lang.Text("已复制到弃牌堆");
                    if (action == Mode.Reset) result = Lang.Text("已重置卡组");
                    result += Lang.Text("\nCtrl + Z 撤销");
                }
                _status.Text = result;
                if (action != Mode.Reset && y < 0 && scroll != null && scroll.Position.Y == 0)
                    Callable.From(() => RestoreScroll(scroll, y)).CallDeferred();
            }
            catch (Exception e)
            {
                if (action == Mode.Enchant) ArenaUi.ClosePanel();
                Plugin.Log.Error("训练牌组编辑失败 " + e);
                if (Top) _status.Text = Lang.Text("编辑中断\n请检查牌组");
            }
            finally
            {
                if (ReferenceEquals(_pending, items)) _pending = null;
            }
        }

        private void RestoreScroll(Control scroll, float y)
        {
            // SetCards resets the virtual grid to its first row and defers its
            // content size update. Restore both the offset and visible holders.
            if (!Top || !GodotObject.IsInstanceValid(scroll) || scroll.Position.Y != 0 ||
                Grid.GetTopRowOfCardNodes() == null) return;
            float bottom = Grid.Size.Y - scroll.Size.Y;
            if (bottom >= 0) return;
            y = Math.Max(bottom, y);
            Grid.SetScrollPosition(y);
            Grid.Call(NCardGrid.MethodName.ReallocateAll);
            Grid.GetNodeOrNull<NScrollbar>("Scrollbar")?.SetValueWithoutAnimation(100f * y / bottom);
        }

        private void OverlayChanged()
        {
            // A modded removal hook can require a choice behind the deck.
            if (ReferenceEquals(_pending, items) && Top && _overlays?.ScreenCount > 0)
                NCapstoneContainer.Instance?.Close();
        }

        internal void Detach()
        {
            if (!ReferenceEquals(_visit, this)) return;
            ClearMarks();
            ClosePicker();
            _visit = null;
            if (GodotObject.IsInstanceValid(screen)) screen.TreeExiting -= Detach;
            if (GodotObject.IsInstanceValid(_back)) _back.ItemRectChanged -= Place;
            if (_overlays != null && GodotObject.IsInstanceValid(_overlays)) _overlays.Changed -= OverlayChanged;
            if (!GodotObject.IsInstanceValid(_tools)) return;
            _tools.Hide();
            _tools.QueueFree();
        }
    }
}
