using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Bestiary;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Models;
using static TrainingGround.ArenaUi;
using Row = TrainingGround.MonsterCatalog.Row;

namespace TrainingGround;

// Training controls attach to the book's own rows, including rows added by mods.
// No nodes or model instances from the preview are ever passed to combat.
internal sealed partial class MonsterShelf
{
    private const int FilterWidth = 768, SidebarWidth = 456;
    private static string Starred => Lang.Text("我的收藏");
    private const int SkinTab = 4;
    private static readonly string[] TypeKeys = ["全部", "普通", "精英", "BOSS", "外观"];
    private static string[] Types => Array.ConvertAll(TypeKeys, Lang.Text);
    private static string Hint => Lang.Text("单击预览　双击设为对手　右键加入编队");
    private sealed record Item(Row Row, Control Node);
    private sealed record Section(string Name, Control Header, TextureRect Arrow, List<Item> Items);
    // Store plain browsing state only. Room instance IDs change on a rematch,
    // even when both the opponent and the lineup array stay the same.
    private sealed record Visit(ulong Room, bool Native, string? Language, int Tab, string Search,
        MapFolds Folds, float Scroll, ModelId? Monster, string? Group, bool Favorite);
    private static Visit? _lastVisit;
    private readonly ulong _room;
    private readonly Control _host, _filters;
    private readonly NScrollableContainer? _sidebar;
    private readonly ScrollContainer? _fallback;
    private readonly VBoxContainer _list;
    private readonly TextureRect? _template;
    private readonly Node2D _selection = new() { Name = "TrainingSelection", Visible = false };
    private readonly LineEdit _search;
    private readonly Button[] _tabs = new Button[TypeKeys.Length];
    private readonly Label _hint;
    private string? _status, _filterStatus;
    private readonly Func<MonsterModel, NBestiaryEntry?, bool> _preview;
    private readonly Action<Row[]> _start;
    private readonly MapFolds _folds;
    private readonly HashSet<string> _stars = new(StringComparer.Ordinal);
    private readonly List<Section> _sections = new();
    private readonly List<Item> _visible = new();
    private HashSet<ModelId>? _installedSkins;
    private Row? _selected;
    private Control? _selectedNode, _lastClick;
    private int _type, _paintedTab = -1;
    private bool _starting;

    internal MonsterShelf(Control host, Func<MonsterModel, NBestiaryEntry?, bool> preview, Action<Row[]> start, NBestiary? book = null)
    {
        _host = host;
        _preview = preview;
        _start = start;
        _room = NCombatRoom.Instance is { } room && GodotObject.IsInstanceValid(room) ? room.GetInstanceId() : 0;
        var visit = PreviousVisit(_room, book != null, LocManager.Instance?.Language);
        _folds = visit?.Folds ?? new MapFolds();
        _type = visit?.Tab ?? 0;
        if (_type == SkinTab) ReadSkins();
        ReadStars();
        if (book != null)
        {
            _sidebar = book.GetNode<NScrollableContainer>("%Sidebar");
            _list = book.GetNode<VBoxContainer>("%BestiaryList");
            _template = book.GetNode<TextureRect>("%SelectionArrow");
        }
        else
        {
            _fallback = Place(host, new ScrollContainer
            {
                HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, MouseForcePassScrollEvents = false
            }, 0, 0, SidebarWidth, 650);
            var inset = new MarginContainer();
            inset.AddThemeConstantOverride("margin_left", SidebarWidth - 400);
            _fallback.AddChild(inset);
            inset.AddChild(_list = new VBoxContainer());
            _list.AddThemeConstantOverride("separation", 0);
            host.VisibilityChanged += () => { if (!host.Visible) Remember(); };
        }
        _filters = Place(host, new Control
        {
            Name = "TrainingMonsterFilters", MouseFilter = Control.MouseFilterEnum.Stop, ZIndex = 11
        }, 0, 0, FilterWidth, 46);
        var types = Types;
        for (int i = 0; i < types.Length; i++)
        {
            int kind = i;
            var tab = _tabs[i] = ActionButton(_filters, types[i], 86 * i, 0, 86, 46, () =>
            {
                if (_type == kind && kind != SkinTab) return;
                // A workshop install may have changed the live catalog. Read
                // once per visit to the tab, never on every search keystroke.
                if (kind == SkinTab) ReadSkins();
                _type = kind;
                Refresh(true);
            });
            tab.AddThemeColorOverride("font_outline_color", new Color("070a12"));
            tab.AddThemeConstantOverride("outline_size", 4);
            tab.AddThemeFontSizeOverride("font_size", 24);
            foreach (string state in new[] { "normal", "pressed", "hover", "focus" })
                tab.AddThemeStyleboxOverride(state, new StyleBoxEmpty());
        }
        _search = Place(_filters, new LineEdit
        {
            PlaceholderText = Lang.Text("搜索怪物名称或 ID"), ClearButtonEnabled = true, MaxLength = 90
        }, 452, 3, 316, 40);
        foreach (var key in new[] { "normal", "focus" })
        {
            var style = key == "normal" ? Box("050a0fc9", "70858aab", 7, 2) : Box("070e19db", "c8a466", 7, 2);
            style.ContentMarginLeft = 39;
            style.ContentMarginRight = 10;
            _search.AddThemeStyleboxOverride(key, style);
        }
        var lens = new Line2D { Width = 2, DefaultColor = new Color("a0b1b5"), Antialiased = true };
        for (int i = 0; i <= 24; i++)
            lens.AddPoint(new Vector2(17, 17) + Vector2.Right.Rotated(Mathf.Pi / 4 + i * Mathf.Tau / 24) * 6.5f);
        lens.AddPoint(new Vector2(29, 29));
        _search.AddChild(lens);
        _search.AddThemeColorOverride("font_color", Cream);
        _search.AddThemeColorOverride("font_placeholder_color", Muted);
        _search.AddThemeFontSizeOverride("font_size", 19);
        if (visit != null) _search.Text = visit.Search;
        _search.TextChanged += text =>
        {
            string before = _folds.Query;
            _folds.SetQuery(text);
            if (_folds.Query != before) Refresh(true);
        };
        _hint = Text(host, Hint, 0, 0, FilterWidth, 38, 17, Cream);
        _hint.HorizontalAlignment = HorizontalAlignment.Center;
        _host.AddChild(_selection);
        Pointer(_selection, -1);
        host.Resized += Layout;
        var catalog = MonsterCatalog.Rows;
        var originals = _list.GetChildren().OfType<Control>().ToArray();
        if (book != null) BestiaryPicker.IndexEntries(originals);
        var favorites = AddSection(Starred);
        _list.MoveChild(favorites.Header, 0);
        if (visit == null && _stars.Count > 0) _folds.Expand(Starred);
        if (_stars.Count > 0)
            foreach (var r in catalog.Where(r => _stars.Contains(r.Monster.Id.Entry))) AddRow(favorites, r);
        if (book != null) BindNativeRows(originals, catalog);
        else foreach (var group in catalog.GroupBy(r => r.Group))
        {
            var section = AddSection(group.Key);
            foreach (var row in group) AddRow(section, row);
        }
        Item? initial = null;
        if (visit?.Monster is { } id)
        {
            if (visit.Favorite) initial = FindRow(favorites.Items, id, visit.Group);
            initial ??= FindRow(MapRows, id, visit.Group);
        }
        if (initial == null && Arena.Opponent is { } opponent)
            initial = FindRow(MapRows, opponent.Id, Arena.LineupMap is { } map ? MonsterCatalog.ActName(map) : null);
        initial ??= MapRows.FirstOrDefault();
        if (visit == null && initial != null) _folds.Expand(initial.Row.Group);
        Refresh(true);
        BuildTray();
        if (initial != null)
        {
            Select(initial.Row, initial.Node);
            Callable.From(() =>
            {
                if (!Live) return;
                if (visit != null) RestoreScroll(visit.Scroll);
                else if (_selection.Visible && _selection.GetParent() is Control row) Reveal(row);
            }).CallDeferred();
        }
    }

    private static Visit? PreviousVisit(ulong room, bool native, string? language) =>
        room != 0 && _lastVisit is { } visit && visit.Room == room && visit.Native == native &&
        visit.Language == language ? visit : null;

    internal void Remember()
    {
        if (!Arena.Active || _room == 0 || _sections.Count == 0 || !GodotObject.IsInstanceValid(_search) ||
            !GodotObject.IsInstanceValid(_list)) return;
        try
        {
            _lastVisit = new Visit(_room, _sidebar != null, LocManager.Instance?.Language, _type,
                _search.Text, _folds, ScrollY, _selected?.Monster.Id, _selected?.Group,
                _sections[0].Items.Any(i => i.Node == _selectedNode));
        }
        catch (Exception ex)
        {
            // An earlier hook may already have detached the list. Always let vanilla close.
            _lastVisit = null;
            Plugin.Log.Warn("无法记录图鉴位置 " + ex.Message);
        }
    }

    private void ReadSkins() =>
        _installedSkins = MonsterSkins.Available ? MonsterCatalog.Rows
            .Where(r => MonsterSkins.HasSkin(r.Monster)).Select(r => r.Monster.Id).ToHashSet() : null;

    // The first section is a list of favorites. A matching ID there (or on
    // another map) must not replace the actual encounter chosen in the book.
    private IEnumerable<Item> MapRows => _sections.Skip(1).SelectMany(s => s.Items);

    private static Item? FindRow(IEnumerable<Item> rows, ModelId id, string? group)
    {
        Item? first = null;
        foreach (var item in rows)
        {
            if (item.Row.Monster.Id != id) continue;
            if (group == null || item.Row.Group == group) return item;
            first ??= item;
        }
        return first;
    }

    // Use the snapshot made inside NBestiary.CreateEntries. Some mods only
    // inject their complete act rosters during that call. An ID may legally
    // occur under several maps and must keep each of its encounter contexts.
    private void BindNativeRows(Control[] originals, IReadOnlyList<Row> catalog)
    {
        var byId = MonsterCatalog.ById;
        var present = new HashSet<ModelId>();
        var encounters = new Dictionary<ModelId, Section>();
        var eventTitle = MonsterCatalog.EventGroup;
        Section? section = null;
        foreach (var child in originals)
        {
            if (child is NBestiaryLabelDivider divider)
            {
                section = AddSection(divider.GetNode<MegaRichTextLabel>("Label").Text, divider);
                continue;
            }
            if (child is not NBestiaryEntry entry || section == null) continue;
            var monster = BestiaryPicker.Resolve(entry.Entry);
            if (monster == null || !byId.TryGetValue(monster.Id, out var row))
            {
                entry.Hide();
                continue;
            }
            int kind = section.Name == eventTitle ? 4 : entry.Entry.roomType switch
            {
                RoomType.Elite => 2, RoomType.Boss => 3, _ => 1
            };
            var label = entry.GetNode<MegaRichTextLabel>("%Label");
            AddRow(section, row with { Group = section.Name, Kind = kind, Title = label.Text }, entry);
            present.Add(monster.Id);
            encounters.TryAdd(entry.Entry.encounterModel.Id, section);
            // The three segments share one native encounter and one row.
            if (entry.Entry.monsterModel == null)
                foreach (var member in entry.Entry.encounterModel.AllPossibleMonsters) present.Add(member.Id);
        }
        foreach (var row in catalog.Where(r => !present.Contains(r.Monster.Id)))
        {
            if (!encounters.TryGetValue(BattleRules.EncounterFor(row.Monster).Id, out var group))
            {
                string title = MonsterCatalog.SupplementGroup(row.Monster);
                group = _sections.FirstOrDefault(s => s.Name == title) ?? AddSection(title);
            }
            AddRow(group, row with { Group = group.Name, Kind = group.Name == eventTitle ? 4 : row.Kind });
        }
    }

    internal static Vector2 FilterPosition(Vector2 viewport) => new(Mathf.Round((viewport.X - FilterWidth) * .5f), 10f);

    private void Layout()
    {
        var size = _host.Size;
        _filters.Position = FilterPosition(size);
        if (_fallback != null)
        {
            _fallback.Position = new Vector2(size.X - SidebarWidth, 88);
            _fallback.Size = new Vector2(SidebarWidth, Math.Max(64, size.Y - 132));
        }
        LayoutTray(size);
        _hint.Position = HintPosition(size, _tray?.Position.Y);
        _hint.Visible = _tray == null || _status != null;
    }

    internal static Vector2 HintPosition(Vector2 viewport, float? trayTop) =>
        new((viewport.X - FilterWidth) * .5f, trayTop.HasValue ? trayTop.Value - 44f : viewport.Y - 52f);

    private void ShowStatus(string? message = null)
    {
        _status = message ?? _filterStatus;
        _hint.Text = _status ?? Hint;
        _hint.Visible = _tray == null || _status != null;
    }

    private float ScrollY => _sidebar != null ? -_list.GetParent<Control>().Position.Y : _fallback!.ScrollVertical;

    private void RestoreScroll(float scroll)
    {
        if (_sidebar == null) { _fallback!.ScrollVertical = (int)scroll; return; }
        var content = _list.GetParent<Control>();
        float limit = Math.Max(0, content.Size.Y - content.GetParent<Control>().Size.Y);
        float offset = Math.Clamp(scroll, 0, limit);
        if (HarmonyLib.AccessTools.Field(typeof(NScrollableContainer), "_targetDragPosY") is not { } target) return;
        target.SetValue(_sidebar, -offset);
        content.Position = new Vector2(content.Position.X, -offset);
        _sidebar.Scrollbar.SetValueWithoutAnimation(limit > 0 ? 100d * offset / limit : 0);
    }

    private void Reveal(Control row)
    {
        if (_sidebar == null) { _fallback!.EnsureControlVisible(row); return; }
        var content = _list.GetParent<Control>();
        var y = _list.Position.Y + row.Position.Y;
        if (y >= ScrollY && y + row.Size.Y <= ScrollY + _sidebar.Size.Y) return;
        float offset = Math.Clamp(y - _sidebar.Size.Y * .45f, 0f, Math.Max(0, content.Size.Y - _sidebar.Size.Y));
        HarmonyLib.AccessTools.Field(typeof(NScrollableContainer), "_targetDragPosY")?.SetValue(_sidebar, -offset);
    }

    internal static void OpenFallback()
    {
        var shade = new ColorRect { Name = "TrainingOpponentFallback", Color = new Color("020811bb"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false };
        OpenPanel(shade);
        ActionButton(shade, Lang.Text("返回战斗"), 40, 50, 160, 52, ClosePanel);
        var title = Text(shade, "", 40, 138, 540, 60, 31, Gold);
        Text(shade, Lang.Text("原版预览不可用，仍可选择对手或编辑编队"), 40, 206, 540, 40, 21, Cream);
        new MonsterShelf(shade, (m, _) => { title.Text = SelectionUi.NameOf(m); return true; },
            picks => { ClosePanel(); _ = Arena.ChooseFromBook(picks); });
    }

    private bool Live => Arena.Active && !Arena.Busy && GodotObject.IsInstanceValid(_host)
        && !_host.IsQueuedForDeletion() && _host.IsVisibleInTree();

    // The same texture, tint, pivot and horizontal offset as the pointer beside
    // a monster. The source starts its fade at alpha zero, so copy only RGB.
    private TextureRect Pointer(Node parent, float y)
    {
        var tint = _template?.Modulate ?? Gold;
        var arrow = new TextureRect
        {
            Texture = _template?.Texture ?? ResourceLoader.Load<Texture2D>("res://images/packed/common_ui/bestiary_pointer.png"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Modulate = new Color(tint.R, tint.G, tint.B, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Size = new Vector2(36, 36), PivotOffset = new Vector2(18, 18),
            Position = new Vector2(-42, y)
        };
        parent.AddChild(arrow);
        return arrow;
    }

    private Section AddSection(string title, NBestiaryLabelDivider? existing = null)
    {
        Control header;
        if (existing != null) header = existing;
        else if (_sidebar != null)
        {
            header = NBestiaryLabelDivider.Create(new LocString("bestiary", "EVENTS.title"));
            _list.AddChild(header);
            header.GetNode<MegaRichTextLabel>("Label").Text = title;
        }
        else
        {
            header = Text(_list, title, 0, 0, 280, 64, 32, new Color("87ceeb"));
            header.CustomMinimumSize = new Vector2(280, 64);
            ((Label)header).VerticalAlignment = VerticalAlignment.Bottom;
        }
        var pointer = Pointer(header, 24);
        var section = new Section(title, header, pointer, new());
        _sections.Add(section);
        // Include the pointer in the hit area, even though it lies outside
        // the text column. Let left drags and wheel input reach the sidebar.
        var hit = Place(header, new Control
        {
            MouseFilter = Control.MouseFilterEnum.Pass,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand
        }, -50, 16, 330, 48);
        Listen(hit, (_, _, _) =>
        {
            _folds.Toggle(title);
            Refresh(false);
        }, header: true);
        return section;
    }

    private void AddRow(Section section, Row row, NBestiaryEntry? existing = null)
    {
        Control node;
        if (existing != null) node = existing;
        else if (_sidebar != null)
        {
            var entry = BestiaryPicker.MakeRow(row.Monster);
            // A newly mounted label can shrink to its minimum glyph width
            // before the list has finished its first layout. Give auto-sizing
            // the width of the row, including when it starts out folded.
            var label = entry.GetNode<MegaRichTextLabel>("%Label");
            label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _list.AddChild(entry);
            if (entry.Entry.monsterModel == null || row.Monster.Id.Entry.StartsWith("DECIMILLIPEDE_SEGMENT_", StringComparison.Ordinal))
                label.Text = row.Title;
            node = entry;
        }
        else
        {
            node = Text(_list, row.Title, 0, 0, 280, 36, 24, Cream);
            node.CustomMinimumSize = new Vector2(280, 36);
        }
        if (existing == null)
        {
            int after = section.Items.Count == 0 ? section.Header.GetIndex() : section.Items[^1].Node.GetIndex();
            if (node.GetIndex() != after + 1) _list.MoveChild(node, after + 1);
        }
        section.Items.Add(new Item(row, node));
        node.MouseFilter = Control.MouseFilterEnum.Pass;
        node.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        // Most monsters stay folded. Resolve the localized title and hints
        // only on first hover, before TrainingTips captures the text.
        void PrepareHint()
        {
            node.TooltipText = SelectionUi.OpponentHint(row.Monster) + "\n" + KindLabel(row) + Lang.Text("　·　Ctrl + 左键收藏或取消收藏");
            node.MouseEntered -= PrepareHint;
        }
        node.MouseEntered += PrepareHint;
        TrainingTips.Attach(node);
        Listen(node, (button, twice, bookmark) =>
        {
            if (button == MouseButton.Right) AddPick(row);
            else if (bookmark) ToggleStar(row.Monster);
            else if (twice) Start([row]);
            else Select(row, node);
        });
    }

    private void Listen(Control node, Action<MouseButton, bool, bool> click, bool header = false)
    {
        MouseButton? held = null;
        bool twice = false, bookmark = false;
        float offset = 0;
        Vector2 origin = default;
        node.GuiInput += e =>
        {
            if (!Live || _starting || !node.IsVisibleInTree()) return;
            if (e is InputEventMouseMotion motion && motion.GlobalPosition.DistanceTo(origin) > 9) held = null;
            if (e is not InputEventMouseButton mouse) return;
            if (mouse.ButtonIndex is not (MouseButton.Left or MouseButton.Right)) { _lastClick = null; return; }
            if (mouse.ButtonIndex == MouseButton.Right)
            {
                if (header) return;
                node.AcceptEvent();
            }
            if (mouse.Pressed)
            {
                held = mouse.ButtonIndex;
                origin = mouse.GlobalPosition;
                offset = ScrollY;
                twice = mouse.DoubleClick && _lastClick == node;
                bookmark = mouse.CtrlPressed;
                return;
            }
            bool clicked = held == mouse.ButtonIndex && Math.Abs(offset - ScrollY) < 3 &&
                new Rect2(Vector2.Zero, node.Size).HasPoint(mouse.Position);
            held = null;
            _lastClick = clicked && !header && !twice && !bookmark && mouse.ButtonIndex == MouseButton.Left ? node : null;
            if (clicked) click(mouse.ButtonIndex, twice, bookmark);
        };
    }

    // Type tabs only affect which rows match. Text searches have temporary
    // folds of their own, retained across tabs until the query changes.
    internal sealed class MapFolds
    {
        private readonly HashSet<string> _expanded = new(), _foldedMatches = new();
        internal string Query { get; private set; } = "";
        internal void Expand(string group) => _expanded.Add(group);
        internal void SetQuery(string text)
        {
            string query = text.Trim();
            if (string.Equals(Query, query, StringComparison.OrdinalIgnoreCase)) return;
            Query = query;
            _foldedMatches.Clear();
        }
        internal void Toggle(string group)
        {
            var changed = Query.Length > 0 ? _foldedMatches : _expanded;
            if (!changed.Remove(group)) changed.Add(group);
        }
        internal (bool Open, float Rotation) State(string group)
        {
            bool open = Query.Length > 0 ? !_foldedMatches.Contains(group) : _expanded.Contains(group);
            return (open, open ? 90f : 0f);
        }
    }

    // Event is still an encounter type and section, even though the fifth
    // filter now selects appearances across every encounter type.
    internal static string KindLabel(Row row) => row.Kind == 4 ? MonsterCatalog.EventGroup : Lang.Text(TypeKeys[row.Kind]);

    internal static bool Matches(Row row, string query, int type, IReadOnlySet<ModelId>? installed) =>
        (type == SkinTab ? installed?.Contains(row.Monster.Id) == true : type == 0 || row.Kind == type) &&
        (row.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
         row.Monster.Id.Entry.Contains(query, StringComparison.OrdinalIgnoreCase));

    private void Refresh(bool reset)
    {
        _lastClick = null;
        if (reset)
        {
            _sidebar?.InstantlyScrollToTop();
            if (_fallback != null) _fallback.ScrollVertical = 0;
        }
        if (_paintedTab != _type)
        {
            for (int i = 0; i < _tabs.Length; ++i)
                _tabs[i].AddThemeColorOverride("font_color", _type == i ? Gold : Cream);
            _paintedTab = _type;
        }
        string query = _folds.Query;
        string starred = Starred;
        bool any = false;
        _visible.Clear();
        foreach (var section in _sections)
        {
            var (open, rotation) = _folds.State(section.Name);
            bool found = false;
            bool favorites = section.Name == starred;
            foreach (var item in section.Items)
            {
                bool match = (!favorites || _stars.Contains(item.Row.Monster.Id.Entry)) &&
                    Matches(item.Row, query, _type, _installedSkins);
                found |= match;
                item.Node.Visible = match && open;
                if (match && open) _visible.Add(item);
            }
            section.Header.Visible = found;
            section.Arrow.RotationDegrees = rotation;
            any |= found;
        }
        Mark();
        _filterStatus = any ? null
            : _type == SkinTab && _installedSkins == null ? Lang.Text("未检测到可用的皮肤切换器")
            : _type == SkinTab && _installedSkins!.Count == 0 ? Lang.Text("未找到已安装的怪物外观")
            : Lang.Text("未找到匹配的怪物");
        ShowStatus();
    }

    private void Mark()
    {
        if (_selected is not { } selected) { _selection.Hide(); return; }
        var target = _visible.FirstOrDefault(i => i.Node == _selectedNode)
            ?? _visible.FirstOrDefault(i => i.Row.Monster.Id == selected.Monster.Id && i.Row.Group == selected.Group);
        _selection.Visible = target != null;
        // The entry is an HBoxContainer. A Node2D anchor follows it on every
        // fold/scroll without the arrow ever taking up space in the text row.
        if (target != null && _selection.GetParent() != target.Node) _selection.Reparent(target.Node, false);
    }

    internal void PreviewEntry(NBestiaryEntry entry)
    {
        if (_visible.FirstOrDefault(i => i.Node == entry) is { } item) Select(item.Row, entry);
    }

    private void Select(Row row, Control? preferred = null)
    {
        // Drafts survive closing the book. Resolve a fresh node from this visit.
        if (preferred == null && FindRow(MapRows, row.Monster.Id, row.Group) is { } match)
        {
            row = match.Row;
            preferred = match.Node;
        }
        _selected = row;
        _selectedNode = preferred;
        Mark();
        ShowStatus(_preview(row.Monster, preferred as NBestiaryEntry) ? null : Lang.Text("该怪物无法预览，仍可双击或右键加入编队"));
    }

    private void Start(Row[] picks)
    {
        if (!Live || _starting || Arena.Editing || picks.Length == 0) return;
        _starting = true;
        // Let the input event finish before removing the native submenu.
        Callable.From(() =>
        {
            try { if (Live && !Arena.Editing) _start(picks); }
            finally { _starting = false; }
        }).CallDeferred();
    }

    private static string StarsPath => ProjectSettings.GlobalizePath("user://TrainingGround/monsters.txt");
    private void ReadStars()
    {
        try { if (File.Exists(StarsPath)) _stars.UnionWith(File.ReadAllLines(StarsPath)); }
        catch (Exception e) { Plugin.Log.Warn("无法读取怪物收藏 " + e.Message); }
    }

    private void ToggleStar(MonsterModel monster)
    {
        string id = monster.Id.Entry;
        bool added = _stars.Add(id);
        if (added)
        {
            _folds.Expand(Starred);
            var favorites = _sections[0];
            if (favorites.Items.All(i => i.Row.Monster.Id != monster.Id))
                AddRow(favorites, MonsterCatalog.ById[monster.Id]);
        }
        else _stars.Remove(id);
        Refresh(false);
        try
        {
            string path = StarsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path + ".tmp", _stars);
            File.Move(path + ".tmp", path, true);
            ShowStatus((added ? Lang.Text("已收藏　") : Lang.Text("已取消收藏　")) + SelectionUi.NameOf(monster));
        }
        catch (Exception e)
        {
            Plugin.Log.Warn("无法保存怪物收藏 " + e.Message);
            ShowStatus(Lang.Text("无法写入怪物收藏文件，本次更改仅在当前页面生效"));
        }
    }
}
