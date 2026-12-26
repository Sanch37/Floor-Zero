using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Bestiary;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace TrainingGround;

[HarmonyPatch]
internal static class BestiaryPicker
{
    private static NBestiary? _book;
    private static readonly Dictionary<ModelId, NBestiaryEntry> Entries = new();
    private static MonsterShelf? _current;
    private static bool _arrowVisible;
    private static NBestiaryEntry? _failedPreview;
    private static Control? _shelf;
    private static bool _opening, _closing, _preferredActions;

    internal static void Open()
    {
        if (!Arena.Active || Arena.Busy || Arena.Editing || _book != null ||
            Arena.Player is not { } player || NRun.Instance?.GlobalUi?.SubmenuStack is not { } menus ||
            NCapstoneContainer.Instance is not { InUse: false } container) return;
        try
        {
            // Use the run's own menu stack for pause, controller focus, animations and skins.
            var index = menus.Stack.GetSubmenuType<NCompendiumSubmenu>();
            index.Initialize(player.RunState);
            menus.ShowScreen(CapstoneSubmenuType.Compendium);
            _book = menus.Stack.GetSubmenuType<NBestiary>();
            _book.SubmenuClosed += OnClosed;
            var prefs = SaveManager.Instance.PrefsSave;
            _preferredActions = prefs.IsBestiaryActionsPreferred;
            _opening = true;
            try
            {
                // Start with move previews while keeping the ordinary bestiary preference.
                prefs.IsBestiaryActionsPreferred = true;
                WithAllActs(SaveManager.Instance.Progress, () => index.OpenBestiary());
            }
            finally
            {
                _opening = false;
                prefs.IsBestiaryActionsPreferred = _preferredActions;
            }
            Mount(_book);
        }
        catch (Exception e)
        {
            Plugin.Log.Error("无法打开训练图鉴 " + e);
            try
            {
                if (container.CurrentCapstoneScreen == menus) container.Close();
            }
            finally { Detach(); }
            Arena.Notify(Lang.Text("图鉴载入失败，已打开可搜索的对手列表"));
            MonsterShelf.OpenFallback();
        }
    }

    // CreateEntries filters whole acts before constructing any rows. Only expand
    // the detached training progress during this synchronous call, never statistics.
    internal static void WithAllActs(ProgressState progress, Action populate)
    {
        var acts = progress.DiscoveredActs as HashSet<ModelId>;
        var added = new List<ModelId>();
        try
        {
            if (acts != null)
                foreach (var act in ModelDb.Acts)
                    if (acts.Add(act.Id)) added.Add(act.Id);
            populate();
        }
        finally { acts?.ExceptWith(added); }
    }

    private static void Mount(NBestiary book)
    {
        // Only the arrow needs to move with collapsing rows. Preserve all
        // native dividers, entries, font sizes and scroll geometry.
        var pointer = book.GetNode<TextureRect>("%SelectionArrow");
        _arrowVisible = pointer.Visible;
        pointer.Hide();
        _shelf = new Control { Name = "TrainingBestiary", MouseFilter = Control.MouseFilterEnum.Ignore, Theme = ArenaUi.Theme };
        book.AddChild(_shelf);
        _shelf.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _current = new MonsterShelf(_shelf, Preview, Choose, book);
        var overlay = book.GetChildren().OfType<Control>().FirstOrDefault(c =>
            c.Name.ToString() is "MonsterSkinPriorityOverlay" or "MonsterPresetOverlay");
        if (overlay != null && overlay.GetIndex() < _shelf.GetIndex()) book.MoveChild(_shelf, overlay.GetIndex());
    }

    // Share the shelf's snapshot. Favorites need the original encounter
    // metadata before the shelf inserts any additional rows.
    internal static void IndexEntries(IEnumerable<Control> originals)
    {
        foreach (var entry in originals.OfType<NBestiaryEntry>())
        {
            if (entry.Entry.monsterModel is { } monster) Entries.TryAdd(monster.Id, entry);
            else if (entry.Entry.encounterModel is { } encounter)
                foreach (var member in encounter.AllPossibleMonsters) Entries.TryAdd(member.Id, entry);
        }
    }

    // Keep the native entry's encounter metadata (especially grouped bosses),
    // but give the visible row its own mouse handling, without OnMonsterClicked.
    internal static NBestiaryEntry MakeRow(MonsterModel monster)
    {
        if (Entries.TryGetValue(monster.Id, out var original))
            return NBestiaryEntry.Create(original.Entry, true);
        var encounter = BattleRules.EncounterFor(monster);
        var data = BestiaryEntry.FromMonster(monster, encounter, encounter.RoomType);
        return NBestiaryEntry.Create(data, true);
    }

    // The original entries already emit Released. Route mouse clicks via the
    // shelf so dragging or bookmarking cannot accidentally change the preview.
    [HarmonyPrefix, HarmonyPatch(typeof(NBestiary), "OnMonsterClicked")]
    private static bool OriginalClick(NBestiary __instance, NBestiaryEntry entry)
    {
        if (!Arena.Active || !ReferenceEquals(_book, __instance) || _current == null) return true;
        if (MegaCrit.Sts2.Core.Nodes.CommonUi.NControllerManager.Instance?.IsUsingDirectionalNavigation == true)
            _current.PreviewEntry(entry);
        return false;
    }

    private static bool Preview(MonsterModel monster, NBestiaryEntry? source)
    {
        if (_book is not { } book || !ReferenceEquals(NBestiary.Instance, book)) return false;
        var entry = source;
        if (entry == null) Entries.TryGetValue(monster.Id, out entry);
        try
        {
            if (entry == null)
            {
                // A summon or a mod encounter may have no standalone row.
                entry = MakeRow(monster);
                entry.Hide();
                book.GetNode<Control>("%BestiaryList").AddChild(entry);
                Entries.Add(monster.Id, entry);
            }
            // SelectMonster records the row before initializing the model. A
            // second click on a failed row would otherwise appear to succeed.
            if (ReferenceEquals(entry, _failedPreview)) return false;
            AccessTools.Method(typeof(NBestiary), "SelectMonster").Invoke(book, [entry]);
            _failedPreview = null;
            return true;
        }
        catch (Exception ex)
        {
            _failedPreview = entry;
            Plugin.Log.Warn($"图鉴无法预览 {monster.Id} {ex.GetBaseException().Message}");
            return false;
        }
    }

    internal static MonsterModel? Resolve(BestiaryEntry entry)
    {
        if (entry.monsterModel is { } monster)
            return BattleRules.FindMonster(monster.Id);
        // The Decimillipede is one bestiary entry for the entire formation.
        if (entry.encounterModel is not { } encounter) return null;
        foreach (var member in encounter.AllPossibleMonsters)
            if (BattleRules.FindMonster(member.Id) is { } match) return match;
        return null;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NBestiaryEntry), nameof(NBestiaryEntry.Create))]
    private static void DiscoverForPreview(ref bool isDiscovered)
    {
        if (_opening && Arena.Active && ReferenceEquals(NBestiary.Instance, _book))
            isDiscovered = true;
    }

    private static void Choose(MonsterCatalog.Row[] picks)
    {
        if (_book == null || picks.Length == 0 || Arena.Editing || Arena.Busy ||
            NCapstoneContainer.Instance is not { CurrentCapstoneScreen: NCapstoneSubmenuStack menus } container ||
            !ReferenceEquals(menus.Stack.Peek(), _book)) return;
        container.Close();
        _ = Arena.ChooseFromBook(picks);
    }

    // Do not persist this temporary screen's Stats/Actions preference. Leave its native
    // cleanup (including animation and SkinChanger hooks) and other preference saves intact.
    [HarmonyPrefix, HarmonyPatch(typeof(NBestiary), nameof(NBestiary.OnSubmenuClosed))]
    private static void ClosingBook(NBestiary __instance)
    {
        if (!Arena.Active || !ReferenceEquals(_book, __instance)) return;
        _closing = true;
        // Vanilla frees all native rows during OnSubmenuClosed.
        _current?.Remember();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SavePrefsFile))]
    private static bool SavePreferences(SaveManager __instance)
    {
        if (!Arena.Active || !_closing) return true;
        _closing = false;
        __instance.PrefsSave.IsBestiaryActionsPreferred = _preferredActions;
        return false;
    }

    private static void OnClosed()
    {
        Detach();
        // Native Back pops the book to its parent. Close that parent after Pop has
        // finished, only if it is still our screen. Close() already clears Current.
        if (NCapstoneContainer.Instance is { CurrentCapstoneScreen: NCapstoneSubmenuStack menus } container &&
            menus.Stack.Peek() is NCompendiumSubmenu index)
        {
            Callable.From(() =>
            {
                if (Arena.Active && GodotObject.IsInstanceValid(container) &&
                    container.CurrentCapstoneScreen == menus && ReferenceEquals(menus.Stack.Peek(), index))
                    container.Close();
            }).CallDeferred();
        }
    }

    internal static void Detach()
    {
        if (_book != null && GodotObject.IsInstanceValid(_book)) _book.SubmenuClosed -= OnClosed;
        if (_shelf != null && GodotObject.IsInstanceValid(_shelf))
        {
            _shelf.Hide();
            _shelf.QueueFree();
        }
        if (_book != null && GodotObject.IsInstanceValid(_book) && _shelf != null &&
            _book.GetNodeOrNull<TextureRect>("%SelectionArrow") is { } pointer) pointer.Visible = _arrowVisible;
        _current = null;
        Entries.Clear();
        _failedPreview = null;
        _book = null;
        _shelf = null;
        _opening = _closing = false;
    }
}
