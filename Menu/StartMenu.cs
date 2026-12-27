using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using static TrainingGround.ArenaUi;
using static TrainingGround.Presets;
using static TrainingGround.SelectionUi;

namespace TrainingGround;

// The main menu has no NRun. Keep its nodes and input lifetime separate from
// the combat HUD, without going through the game's Continue or campaign saves.
internal sealed class StartMenu(NMainMenu menu, NMainMenuTextButton entry)
{
    private static StartMenu? _active;
    private Control? _tip, _dialog;
    private MenuModal? _modal;
    private readonly record struct TipStamp(long Modified, long Length, string? Language);
    private TipStamp? _tipStamp;
    private StartConfig _draft = null!;
    private StartConfig? _original;
    private StartEdits _edits;
    private readonly Button[] _tabs = new Button[4];
    private readonly record struct Choice(string Name, string Search, Action Apply, BuildRow? Saved = null);
    private readonly List<Choice> _choices = [];
    private readonly List<int> _filtered = [];
    private readonly Dictionary<int, Button> _rows = [];
    private BuildRow[]? _builds;
    private CancellationTokenSource? _reader;
    private const int RowHeight = 56, ListHeight = 365;
    private ScrollContainer _scroll = null!;
    private Control _list = null!;
    private LineEdit _search = null!;
    private Label _hint = null!, _heading = null!, _empty = null!;
    private int _tab;
    private static string[] Titles => [Lang.Text("角色"), Lang.Text("难度"), Lang.Text("对手"), Lang.Text("构筑")];

    internal static bool Editing => _active != null || SettingsWindow.Opened;
    internal static bool Escape()
    {
        if (SettingsWindow.Opened) { SettingsWindow.Close(); return true; }
        if (_active == null) return false;
        _active.Close();
        return true;
    }

    internal static void Bind(NMainMenu menu, NMainMenuTextButton entry)
    {
        var ui = new StartMenu(menu, entry);
        entry.Released += sender => { if (!Editing) { ui.DropTip(); _ = Arena.Start(); } };
        entry.Focused += _ => ui.ShowTip();
        entry.Unfocused += _ => ui.HideTip();
        entry.GuiInput += ev =>
        {
            if (ev is not InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true } ||
                !entry.IsEnabled || Editing || Arena.Active || Arena.Busy) return;
            entry.AcceptEvent();
            try { ui.Open(); }
            catch (Exception ex) { ui.Close(); Plugin.Log.Error("无法打开默认开场设置 " + ex); }
        };
        entry.TreeExiting += () =>
        {
            if (_active == ui) ui.Close();
            ui.DropTip();
        };
    }

    private void HideTip()
    {
        if (GodotObject.IsInstanceValid(_tip)) _tip!.Hide();
    }

    private void DropTip()
    {
        if (GodotObject.IsInstanceValid(_tip)) { _tip!.Hide(); _tip.QueueFree(); }
        _tip = null;
        _tipStamp = null;
    }

    private static string Level(int level) => level == Difficulty.Dread ? Lang.Text("恐惧") : Lang.Text("进阶 ") + level;

    private void ShowTip()
    {
        if (Editing || Arena.Active || Arena.Busy || !entry.IsEnabled || !entry.IsVisibleInTree()) return;
        try
        {
            // Configuration is a standalone snapshot. Only read it again
            // when it changes, the UI language changes or the dialog opens.
            var file = new System.IO.FileInfo(StartFile);
            var stamp = new TipStamp(file.Exists ? file.LastWriteTimeUtc.Ticks : 0,
                file.Exists ? file.Length : -1, LocManager.Instance?.Language);
            if (_tipStamp != stamp || !GodotObject.IsInstanceValid(_tip))
            {
                DropTip();
                using var stream = file.Exists ? file.OpenRead() : null;
                BuildTip(StartPreview.Read(stream));
                _tipStamp = stamp;
            }
            var label = entry.GetChild<Label>(0);
            var edge = menu.GetGlobalTransformWithCanvas().AffineInverse() *
                (label.GetGlobalTransformWithCanvas() * new Vector2(label.Size.X, 0));
            _tip!.Position = new Vector2(Math.Min(menu.Size.X - 440, edge.X + 76),
                Math.Clamp(edge.Y - 8, 8, Math.Max(8, menu.Size.Y - 205)));
            _tip.Show();
        }
        catch (Exception e) { DropTip(); Plugin.Log.Warn("无法显示开场信息 " + e.Message); }
    }

    private void BuildTip(StartPreview start)
    {
        var tip = new Panel { Name = "FloorZeroInfo", Theme = ArenaStyle.CreateTheme(),
            MouseFilter = Control.MouseFilterEnum.Ignore, ZIndex = 17, Size = new(430, 195) };
        _tip = tip;
        tip.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        menu.AddChild(tip);
        Text(tip, Lang.Text("默认开场"), 26, 12, 200, 40, 24, Gold);
        Text(tip, Level(start.Level), 254, 12, 149, 40, 22, new Color("ffb257")).HorizontalAlignment = HorizontalAlignment.Right;
        var hero = start.Character;
        Place(tip, new TextureRect { Texture = Portrait(hero), MouseFilter = Control.MouseFilterEnum.Ignore,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered },
            26, 57, 34, 34);
        Text(tip, NameOf(hero) + "　·　" + (start.BuildName ?? Lang.Text("初始构筑")), 68, 53, 337, 41, 21, Cream);
        Text(tip, start.Detail, 26, 93, 378, 38, 21, Cream);
        Text(tip, Lang.Text("右键进行默认开场设置"), 26, 138, 378, 39, 21, Aqua);
    }

    private static Button Choose(Control host, string text, int x, int y, int w, int h, Action click, bool accent = false)
    {
        var b = new Button { Text = text, ClipText = true, FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        ArenaStyle.StyleButton(b, accent, w, h);
        b.Pressed += () =>
        {
            if (_active is not { } ui || SettingsWindow.Opened || !b.IsVisibleInTree() || b.IsQueuedForDeletion()) return;
            try { click(); }
            catch (Exception ex) { ui._hint.Text = ex.GetBaseException().Message; Plugin.Log.Warn("开场设置 " + ex.Message); }
        };
        return Place(host, b, x, y, w, h);
    }

    private void Open()
    {
        PatchSetup.EnsureInput();
        DropTip();
        _draft = StartConfig.LoadForEdit(out var warning, out _original);
        _edits = StartEdits.None;
        if (warning != null && _original != null) warning = Lang.Text("未修改的缺失内容会保留。") + " " + warning;
        _active = this;
        var shade = new ColorRect { Name = "FloorZeroStart", Theme = ArenaStyle.CreateTheme(),
            Color = new Color("00070dc5"), MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false,
            ZIndex = 22 };
        _dialog = shade;
        menu.AddChild(shade);
        shade.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = Place(shade, new Panel { MouseFilter = Control.MouseFilterEnum.Stop }, 0, 0, 984, 664);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(panel, Lang.Text("默认开场设置"), 40, 22, 390, 62, 34, Gold);
        Text(panel, Lang.Text("左键点击「第零层」时使用"), 42, 88, 354, 43, 21, Muted);
        _heading = Text(panel, "", 437, 30, 480, 48, 25, Gold);
        _search = Place(panel, new LineEdit { PlaceholderText = Lang.Text("输入名称或 ID 搜索"), MaxLength = 80, ClearButtonEnabled = true },
            435, 91, 507, 48);
        _search.AddThemeStyleboxOverride("normal", Box("091923", "436573"));
        _search.AddThemeStyleboxOverride("focus", Box("091923", "e2be72"));
        _scroll = Place(panel, new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, FollowFocus = true },
            435, 155, 507, ListHeight);
        _list = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _scroll.AddChild(_list);
        _empty = Text(_list, Lang.Text("没有匹配的选项"), 10, 15, 450, 43, 21, Muted);
        _search.TextChanged += _ => Render();
        _scroll.GetVScrollBar().ValueChanged += _ => RenderRows();
        for (int i = 0; i < 4; i++)
        {
            int tab = i, y = 152 + i * 92;
            Text(panel, Titles[i], 41, y, 72, 56, 22, Cream);
            _tabs[i] = Choose(panel, "", 106, y, 293, 56, () => SelectTab(tab));
        }
        _hint = Text(panel, warning ?? Lang.Text("选择构筑会同步角色。对手和难度可单独设置。"), 42, 523, 894, 46, 19, Muted);
        _hint.MouseFilter = Control.MouseFilterEnum.Pass;
        _hint.MouseEntered += () => _hint.TooltipText = _hint.Text;
        Choose(panel, Lang.Text("恢复默认"), 40, 580, 172, 54, () =>
        {
            _draft = StartConfig.Default(forMenu: true);
            _edits = StartEdits.All;
            SelectTab(0);
            _hint.Text = Lang.Text("已恢复默认选项，点击「保存设置」后生效。");
        });
        Choose(panel, Lang.Text("训练设置"), 221, 580, 177, 54, SettingsWindow.Open);
        Choose(panel, Lang.Text("取消"), 578, 580, 160, 54, Close);
        Choose(panel, Lang.Text("保存设置"), 744, 580, 198, 54, () => { _draft.Store(_original, _edits); Close(); }, true);
        shade.Resized += () => Center(panel, shade.Size);
        Center(panel, shade.Size);
        SelectTab(0);
        _modal = MenuModal.Open(menu, shade, _tabs[0]);
    }

    private void Close()
    {
        if (_active == this)
        {
            SettingsWindow.Close();
            _active = null;
        }
        _modal?.Close();
        _modal = null;
        if (GodotObject.IsInstanceValid(_dialog)) { _dialog!.Hide(); _dialog.QueueFree(); }
        _dialog = null;
        _reader?.Cancel();
        _reader = null;
        _choices.Clear();
        _filtered.Clear();
        _rows.Clear();
        _builds = null;
        _original = null;
        Array.Clear(_tabs);
        _draft = null!;
        _scroll = null!;
        _search = null!;
        _list = null!;
        _heading = _hint = _empty = null!;
    }

    private void Refresh()
    {
        string[] values = [NameOf(_draft.Character), Level(_draft.Level), _draft.EnemyTitle(), _draft.Build?.Name ?? Lang.Text("初始构筑")];
        for (int i = 0; i < _tabs.Length; i++)
        {
            _tabs[i].Text = values[i];
            _tabs[i].AddThemeColorOverride("font_color", i == _tab ? Gold : Cream);
            _tabs[i].AddThemeStyleboxOverride("normal", ArenaStyle.ButtonFace(i == _tab));
        }
    }

    private async Task ReadChoices()
    {
        using var reader = new CancellationTokenSource();
        _reader = reader;
        BuildRow[] rows;
        Exception? failure = null;
        try
        {
            rows = await ReadBuildIndex(reader.Token);
        }
        catch (OperationCanceledException) when (reader.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            rows = [];
            failure = e;
        }
        if (_reader != reader) return;
        _reader = null;
        if (_active != this || !GodotObject.IsInstanceValid(_dialog)) return;
        _builds = rows;
        if (failure != null) Plugin.Log.Warn("无法列出训练预设 " + failure.Message);
        if (_tab is not (2 or 3)) return;
        if (failure != null) _hint.Text = Lang.Text("无法列出训练预设");
        SelectTab(_tab, keepQuery: true);
    }

    private void SelectTab(int tab, bool keepQuery = false)
    {
        // This continuation runs outside Choose's synchronous error handler.
        // A failing third-party model must not leave an unobserved task or an
        // actionable half-filled list while the user is editing other tabs.
        try { PopulateTab(tab, keepQuery); }
        catch (Exception e)
        {
            Plugin.Log.Warn("无法显示开场选项 " + e.Message);
            _choices.Clear();
            _empty.Text = _hint.Text = tab == 0 ? Lang.Text("角色列表加载失败，请查看游戏日志")
                : Lang.Text("无法列出训练预设");
            Render();
        }
    }

    private void PopulateTab(int tab, bool keepQuery)
    {
        _tab = tab;
        _heading.Text = Lang.Text("选择") + Titles[tab];
        _choices.Clear();
        if (!keepQuery) _search.Text = "";
        bool reading = tab is 2 or 3 && _builds == null;
        _empty.Text = reading ? Lang.Text("正在读取预设…") : Lang.Text("没有匹配的选项");
        if (reading)
        {
            Refresh();
            Render();
            if (_reader == null) _ = ReadChoices();
            return;
        }
        switch (tab)
        {
            case 0:
                foreach (var hero in Arena.Heroes)
                    _choices.Add(new(NameOf(hero), hero.Id.Entry, () =>
                    {
                        if (_draft.Hero == hero.Id.Entry) return;
                        _draft = _draft with { Hero = hero.Id.Entry, Build = null };
                    }));
                break;
            case 1:
                for (int i = Difficulty.Dread; i >= 0; i--)
                {
                    int value = i;
                    _choices.Add(new(Level(i), "A" + i, () => _draft = _draft with { Level = value, Dominions = null }));
                }
                break;
            case 2:
                foreach (var row in _builds!)
                {
                    if (row.Picks <= 1) continue;
                    _choices.Add(new(Lang.Text("编队　") + row.Name +
                        (row.Picks > BattleRules.MaxPicks ? Lang.Fmt($"（前 {BattleRules.MaxPicks} 位）") : ""), "", () =>
                    {
                        var playable = ForBattle(row.Load());
                        _ = ResolveLineup(playable);
                        _draft = _draft with { Enemies = playable.Lineup ?? [playable.Enemy] };
                    }, row));
                }
                foreach (var enemy in BattleRules.Monsters)
                    _choices.Add(new(NameOf(enemy), enemy.Id.Entry, () => _draft = _draft with { Enemies = [enemy.Id.Entry] }));
                break;
            case 3:
                _choices.Add(new(Lang.Text("初始构筑"), "", () => _draft = _draft with { Build = null }));
                foreach (var row in _builds!)
                    _choices.Add(new(row.Name, "", () =>
                    {
                        var data = row.Load();
                        _draft = _draft with { Build = data, Hero = OwnerOf(data).Id.Entry };
                    }, row));
                if (!keepQuery || _builds.Length > 0)
                    _hint.Text = Lang.Text("这里可以选择「构筑对比」的 A、B 槽和「训练预设」保存的构筑。");
                break;
        }
        Refresh();
        Render();
    }

    private void ApplyChoice(int index)
    {
        if ((uint)index >= (uint)_choices.Count) return;
        string previous = _draft.Hero;
        _choices[index].Apply();
        _edits |= _tab switch
        {
            1 => StartEdits.Level,
            2 => StartEdits.Opponents,
            0 when previous == _draft.Hero && _original?.Hero == previous => StartEdits.None,
            _ => StartEdits.Build
        };
        Refresh();
        _hint.Text = SelectionHint(_tab, previous != _draft.Hero, _tabs[_tab].Text);
    }

    private static string SelectionHint(int tab, bool heroChanged, string value) =>
        tab == 0 && heroChanged ? Lang.Text("已切换角色，使用该角色的初始构筑。")
            : Lang.Text("已选择") + Titles[tab] + "　" + value;

    private static bool Matches(string name, string extra, string query) =>
        query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        extra.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (query.Contains(' ') && (name + " " + extra).Contains(query, StringComparison.OrdinalIgnoreCase));

    private void Render()
    {
        if (_active != this || _dialog == null) return;
        foreach (var row in _rows.Values) { row.Hide(); row.QueueFree(); }
        _rows.Clear();
        _filtered.Clear();
        string query = _search.Text.Trim();
        for (int i = 0; i < _choices.Count; ++i)
        {
            var choice = _choices[i];
            if (query.Length == 0 || Matches(choice.Name, choice.Saved?.LocalSummary() ?? choice.Search, query))
                _filtered.Add(i);
        }
        _empty.Visible = _filtered.Count == 0;
        _list.CustomMinimumSize = new Vector2(477, Math.Max(58, _filtered.Count * RowHeight));
        _scroll.ScrollVertical = 0;
        RenderRows();
    }

    // Keep one focusable neighbor on either side for controller navigation.
    // Existing buttons retain their actual choice and focus while scrolling.
    private static (int First, int End) RowWindow(int count, int scroll)
    {
        int start = Math.Clamp(scroll, 0, Math.Max(0, count * RowHeight - ListHeight));
        int end = (start + ListHeight + RowHeight - 1) / RowHeight;
        return (Math.Max(0, start / RowHeight - 1), Math.Min(count, end + 1));
    }

    private void RenderRows()
    {
        if (_active != this || _dialog == null) return;
        var (first, end) = RowWindow(_filtered.Count, _scroll.ScrollVertical);
        if (_rows.Count == end - first && (_rows.Count == 0 || _rows.ContainsKey(first) && _rows.ContainsKey(end - 1))) return;
        foreach (var position in _rows.Keys.ToArray())
        {
            if (position >= first && position < end) continue;
            var row = _rows[position];
            _rows.Remove(position);
            row.Hide();
            row.QueueFree();
        }
        for (int i = first; i < end; ++i)
        {
            if (_rows.ContainsKey(i)) continue;
            int index = _filtered[i];
            var choice = _choices[index];
            var title = _tab == 3 && choice.Saved is { } saved
                ? choice.Name + "　·　" + saved.LocalSummary() : choice.Name;
            var row = Choose(_list, title, 0, i * RowHeight, 478, 50, () => ApplyChoice(index));
            row.TooltipText = title;
            _rows.Add(i, row);
            _list.MoveChild(row, i - first + 1);
        }
    }
}
