using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.PotionLab;
using MegaCrit.Sts2.Core.Nodes.Screens.RelicCollection;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

namespace TrainingGround;

// A submenu is cached by the run, so its type alone never authorizes an edit.
[HarmonyPatch]
internal static class ItemCompendium
{
    private static Visit? _visit;
    private static TrainingItems? _pending;
    internal static bool Busy => _pending?.Current == true;
    internal static bool CardPage => _visit?.IsCardPage == true;
    internal static void ReportUndo(string message)
    {
        if (_visit?.IsCardPage == true) _visit.Report(message);
        else Arena.Notify(message);
    }

    internal static void Open(string category, Player player, TrainingItems items, CardModel? replacing = null)
    {
        if (!items.Current || _visit != null || NRun.Instance?.GlobalUi?.SubmenuStack is not { } menus ||
            NCapstoneContainer.Instance is not { InUse: false } container) return;
        try
        {
            var index = menus.Stack.GetSubmenuType<NCompendiumSubmenu>();
            index.Initialize(player.RunState);
            menus.ShowScreen(CapstoneSubmenuType.Compendium);
            NSubmenu page = category switch
            {
                "card" => menus.Stack.GetSubmenuType<NCardLibrary>(),
                "relic" => menus.Stack.GetSubmenuType<NRelicCollection>(),
                "potion" => menus.Stack.GetSubmenuType<NPotionLab>(),
                _ => throw new ArgumentOutOfRangeException(nameof(category))
            };
            _visit = new Visit(menus, page, items, replacing);
            _visit.Show(player);
        }
        catch (Exception e)
        {
            Plugin.Log.Error("训练图鉴打开失败 " + e);
            _visit?.Detach();
            if (container.CurrentCapstoneScreen == menus) container.Close();
            Arena.Notify(Lang.Text("未能载入图鉴，请查看游戏日志"));
        }
    }

    internal static void Close() => _visit?.Close();

    // Only intercept the primary click. The native secondary click still opens card inspection.
    [HarmonyPrefix, HarmonyPatch(typeof(NCardGrid), "OnHolderPressed")]
    private static bool Card(NCardGrid __instance, NCardHolder holder)
    {
        if (__instance is not NCardLibraryGrid grid || _visit is not { } visit || !visit.Owns(grid)) return true;
        if (holder.CardModel is { } card) visit.Take(card, grid.IsShowingUpgrades);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NRelicCollectionCategory), "OnRelicEntryPressed")]
    private static bool Relic(NRelicCollectionEntry entry)
    {
        if (_visit is not { } visit || !visit.Owns(entry)) return true;
        visit.Take(entry.relic);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NCardLibraryGrid), "GetCardVisibility")]
    private static bool CardVisibility(NCardLibraryGrid __instance, ref ModelVisibility __result)
    {
        if (_visit?.Owns(__instance) != true) return true;
        __result = ModelVisibility.Visible;
        return false;
    }

    // The native collections build these two sets locally for this opening.
    [HarmonyPrefix, HarmonyPatch(typeof(NRelicCollectionCategory), nameof(NRelicCollectionCategory.LoadRelics))]
    private static void Relics(NRelicCollectionCategory __instance, HashSet<RelicModel> seenRelics,
        HashSet<RelicModel> allUnlockedRelics, ref UnlockState unlockState)
    {
        if (_visit?.Owns(__instance) != true) return;
        unlockState = UnlockState.all;
        seenRelics.UnionWith(ModelDb.AllRelics);
        allUnlockedRelics.UnionWith(seenRelics);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NPotionLabCategory), nameof(NPotionLabCategory.LoadPotions))]
    private static void Potions(NPotionLabCategory __instance, HashSet<PotionModel> seenPotions,
        HashSet<PotionModel> allUnlockedPotions)
    {
        if (_visit?.Owns(__instance) != true) return;
        seenPotions.UnionWith(ModelDb.AllPotions);
        allUnlockedPotions.UnionWith(seenPotions);
    }

    private sealed class Visit(NCapstoneSubmenuStack menus, NSubmenu page, TrainingItems items, CardModel? replacing)
    {
        private readonly List<ModelId> _revealed = new();
        private readonly List<Control> _hiddenFilters = new();
        private HashSet<ModelId>? _seen;
        private Action? _restorePool;
        private NOverlayStack? _overlays;
        private Label? _message;
        internal bool IsCardPage => replacing == null && items.Current && Top && page is NCardLibrary && !ArenaUi.Modal;

        private bool Top => GodotObject.IsInstanceValid(menus) && NCapstoneContainer.Instance?.CurrentCapstoneScreen == menus &&
            ReferenceEquals(menus.Stack.Peek(), page);

        internal bool Owns(Control control) => ReferenceEquals(_visit, this) && items.Current && Top &&
            page.IsAncestorOf(control);

        internal void Show(Player player)
        {
            page.SubmenuClosed += OnClosed;
            page.TreeExiting += Detach;
            _overlays = NOverlayStack.Instance;
            if (_overlays != null) _overlays.Changed += OverlayChanged;
            if (page is NCardLibrary library) PrepareLibrary(library, player);
            menus.Stack.Push(page);
            if (page is NPotionLab) BindBottles();
            string hint = page switch
            {
                NCardLibrary when replacing != null => Lang.Fmt($"左键替换手牌「{ItemInfo.TitleOf(replacing)}」 · 仅本场生效 · 返回取消"),
                NCardLibrary => Lang.Text("左键加入牌组和手牌 · 右键看牌 · Ctrl + Z 撤销"),
                NRelicCollection => Lang.Text("左键获得遗物 · 重开触发开战效果"),
                _ => Lang.Text("左键放入药水栏")
            };
            _message = ArenaUi.Text(page, hint, 0, 0, 684, 46, 20, ArenaUi.Cream);
            _message.Theme = ArenaUi.Theme;
            _message.HorizontalAlignment = HorizontalAlignment.Center;
            _message.AddThemeStyleboxOverride("normal", ArenaUi.Box("122027ed", "ad9260", 12));
            _message.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
            _message.OffsetLeft = -342;
            _message.OffsetRight = 342;
            _message.OffsetTop = -58;
            _message.OffsetBottom = -12;
        }

        private void PrepareLibrary(NCardLibrary library, Player player)
        {
            // Native text search and right-click inspection both consult DiscoveredCards
            // continuously. Only expand the detached training copy for this visit.
            _seen = SaveManager.Instance.Progress.DiscoveredCards as HashSet<ModelId>;
            if (_seen != null)
                foreach (var card in ModelDb.AllCards)
                    if (ItemInfo.Selectable(card) && _seen.Add(card.Id)) _revealed.Add(card.Id);

            // Vanilla indexes this map directly in OnSubmenuOpened. A modded character
            // may have a card pool without having registered a library filter.
            var filters = AccessTools.Field(typeof(NCardLibrary), "_cardPoolFilters")?.GetValue(library)
                as Dictionary<CharacterModel, NCardPoolFilter>;
            var character = player.Character;
            if (filters != null && !filters.ContainsKey(character) &&
                library.GetNodeOrNull<NCardPoolFilter>("%MiscPool") is { } misc &&
                AccessTools.Field(typeof(NCardLibrary), "_poolFilters")?.GetValue(library)
                    is Dictionary<NCardPoolFilter, Func<CardModel, bool>> pools &&
                pools.TryGetValue(misc, out var original))
            {
                var pool = character.CardPool;
                Func<CardModel, bool> includePool = c => c.Pool == pool || original(c);
                _restorePool = () =>
                {
                    if (filters.GetValueOrDefault(character) == misc) filters.Remove(character);
                    if (pools.GetValueOrDefault(misc) == includePool) pools[misc] = original;
                };
                filters.Add(character, misc);
                pools[misc] = includePool;
            }
            library.Initialize(filters?.ContainsKey(character) == true ? player.RunState : null!);
            if (filters == null) return;
            foreach (var filter in filters.Values)
            {
                if (filter.Visible) continue;
                _hiddenFilters.Add(filter);
                filter.Show();
            }
        }

        private void BindBottles()
        {
            // Lab holders are passive hover targets, not buttons. They are populated
            // before LoadPotions' first await and freed by NPotionLab.OnSubmenuClosed.
            foreach (var holder in page.FindChildren("*", "Control", recursive: true, owned: false).OfType<NLabPotionHolder>())
            {
                var bottle = holder.GetNodeOrNull<Control>("PotionHolder")?.GetChildren().OfType<NPotion>().FirstOrDefault();
                if (bottle?.Model is not { } potion) continue;
                holder.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
                Vector2? pressed = null;
                holder.GuiInput += e =>
                {
                    if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left } mouse || !Owns(holder)) return;
                    if (mouse.Pressed) { pressed = mouse.GlobalPosition; return; }
                    var start = pressed;
                    pressed = null;
                    if (start == null || start.Value.DistanceTo(mouse.GlobalPosition) > 12 ||
                        !new Rect2(Vector2.Zero, holder.Size).HasPoint(mouse.Position)) return;
                    holder.AcceptEvent();
                    Take(potion);
                };
            }
        }

        internal async void Take(AbstractModel model, bool upgrade = false)
        {
            if (!ReferenceEquals(_visit, this) || !Top || !items.Current || Arena.Busy || Arena.Editing || ArenaUi.Modal) return;
            if (!ItemInfo.Selectable(model)) { Report(Lang.Text("该条目无法添加")); return; }
            if (!items.CanEdit) { Report(Lang.Text("请等到自己的出牌阶段再添加")); return; }
            _pending = items;
            try
            {
                if (replacing != null && model is CardModel replacement)
                {
                    Close();
                    await items.SwapHand(replacing, replacement, upgrade);
                    return;
                }
                string name = ItemInfo.TitleOf(model);
                Report(Lang.Text("正在添加  ") + name);
                string result = model switch
                {
                    CardModel card => await items.GiveCard(card, upgrade),
                    RelicModel relic => await items.GiveRelic(relic),
                    PotionModel potion => await items.GivePotion(potion),
                    _ => Lang.Text("该条目无法添加")
                };
                if (result.Length > 0 && items.Current && Arena.Player is { } player)
                {
                    var count = model switch
                    {
                        CardModel => Lang.Fmt($"牌组 {player.Deck.Cards.Count(c => c.Id == model.Id)} 张"),
                        PotionModel => Lang.Fmt($"药水 {player.Potions.Count()} / {player.MaxPotionCount}"),
                        _ => ""
                    };
                    Report(name + "  ·  " + result + (count.Length > 0 ? "  ·  " + count : ""));
                }
            }
            catch (Exception e)
            {
                Plugin.Log.Error("训练场添加物品失败 " + e);
                Report(Lang.Text("操作中断，请检查牌组或物品栏"));
            }
            finally { if (ReferenceEquals(_pending, items)) _pending = null; }
        }

        internal void Report(string message)
        {
            if (!items.Current) return;
            if (ReferenceEquals(_visit, this) && _message != null && GodotObject.IsInstanceValid(_message))
                _message.Text = message;
            else Arena.Notify(message);
        }

        private void OverlayChanged()
        {
            // Obtaining a relic can require a card choice. A capstone hides such
            // overlays and pauses combat until closed.
            if (Top && _overlays?.ScreenCount > 0) Close();
        }

        internal void Close()
        {
            bool top = Top;
            Detach();
            if (top) NCapstoneContainer.Instance?.Close();
        }

        private void OnClosed()
        {
            Detach();
            // Back popped our page. Wait for Pop to finish showing its parent.
            if (NCapstoneContainer.Instance is not { } container || container.CurrentCapstoneScreen != menus ||
                menus.Stack.Peek() is not NCompendiumSubmenu index) return;
            Callable.From(() =>
            {
                if (Arena.Active && GodotObject.IsInstanceValid(container) && container.CurrentCapstoneScreen == menus &&
                    ReferenceEquals(menus.Stack.Peek(), index)) container.Close();
            }).CallDeferred();
        }

        internal void Detach()
        {
            if (!ReferenceEquals(_visit, this)) return;
            _visit = null;
            _seen?.ExceptWith(_revealed);
            _restorePool?.Invoke();
            foreach (var filter in _hiddenFilters)
                if (GodotObject.IsInstanceValid(filter)) filter.Hide();
            if (GodotObject.IsInstanceValid(page))
            {
                page.SubmenuClosed -= OnClosed;
                page.TreeExiting -= Detach;
            }
            if (_overlays != null && GodotObject.IsInstanceValid(_overlays)) _overlays.Changed -= OverlayChanged;
            if (_message != null && GodotObject.IsInstanceValid(_message))
            {
                _message.Hide();
                _message.QueueFree();
            }
        }
    }
}
