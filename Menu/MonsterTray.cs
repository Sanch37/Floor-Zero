using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using Row = TrainingGround.MonsterCatalog.Row;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal sealed partial class MonsterShelf
{
    // This is the user's unfinished queue. Arena.Lineup is a separate snapshot
    // of the last fight and never shares this list, even after a solo preview.
    private static readonly List<Row> Draft = new();
    private const int TraySpan = 906, TrayHeight = 190;
    private const int TileSide = 92, TileStep = 141, TileHeight = 119;
    private const int StripSpan = (BattleRules.MaxPicks - 1) * TileStep + TileSide;
    private Panel? _tray;
    private Action? _fillTray;
    private Label? _pickCount;

    internal static void ClearDraft()
    {
        Draft.Clear();
        _lastVisit = null;
    }

    private static bool TryAddPick(Row row)
    {
        if (Draft.Count >= BattleRules.MaxPicks) return false;
        Draft.Add(row);
        return true;
    }

    private void AddPick(Row row)
    {
        if (TryAddPick(row)) BuildTray(true);
        else if (_pickCount != null) _pickCount.Text = Lang.Text("编队已满，请先移除一位");
    }

    internal static void MovePick(List<Row> picks, int from, int to)
    {
        if (from == to || (uint)from >= picks.Count || (uint)to >= picks.Count) return;
        var pick = picks[from];
        picks.RemoveAt(from);
        picks.Insert(to, pick);
    }

    private void LayoutTray(Vector2 viewport)
    {
        if (_tray == null || viewport.X <= 0 || viewport.Y <= 0) return;
        // Keep the native back/stats controls on the left and the list on the
        // right reachable, including when Godot uses a narrower content area.
        float right = viewport.X - (_sidebar == null ? SidebarWidth : 442) - 20;
        float left = Math.Min(300, viewport.X * .17f);
        float scale = Math.Min(1f, Math.Min(viewport.Y / 1080f, Math.Max(.1f, (right - left) / TraySpan)));
        float span = TraySpan * scale;
        float x = Math.Min((viewport.X - span) * .5f, right - span);
        _tray.Scale = Vector2.One * scale;
        _tray.Position = new Vector2(MathF.Round(Math.Max(0, x)), MathF.Round(viewport.Y - (TrayHeight + 30) * scale));
    }

    private static StyleBoxFlat TrayFrame(string fill, string rim, int cut)
    {
        var style = Box(fill, rim, cut, 2);
        style.CornerDetail = 1;
        style.ShadowColor = new Color("000000a6");
        style.ShadowSize = 5;
        style.ShadowOffset = new Vector2(0, 3);
        return style;
    }

    private static string ShortName(string name)
    {
        // Some multi-part encounters differ only by the last one or two glyphs.
        int[] cuts = StringInfo.ParseCombiningCharacters(name);
        int keep = name.All(c => c <= 127) ? 4 : 2;
        return cuts.Length <= 2 * keep + 1 ? name : name[..cuts[keep]] + "…" + name[cuts[^keep]..];
    }

    private static void StyleTrayAction(Button button, Texture2D? face, bool primary)
    {
        if (face == null) return;
        // Use the image from bestiary_mode_button.tscn without its navigation.
        Color tint = primary ? new Color(.72f, 1.24f, .86f) : new Color(.77f, .66f, .63f);
        foreach (var (state, value) in new[] { ("normal", 1f), ("hover", 1.2f), ("pressed", .85f) })
            button.AddThemeStyleboxOverride(state, new StyleBoxTexture
            {
                Texture = face, ModulateColor = new Color(tint.R * value, tint.G * value, tint.B * value)
            });
        button.AddThemeColorOverride("font_color", primary ? Cream : new Color("e2d5b5"));
        button.AddThemeColorOverride("font_outline_color", new Color("102327"));
        button.AddThemeFontSizeOverride("font_size", primary ? 24 : 20);
    }

    private void BuildTray(bool append = false)
    {
        // Only an append leaves every existing slot and its click index intact.
        if (append && _fillTray != null) { _fillTray(); return; }
        _fillTray = null;
        _pickCount = null;
        _pendingThumbnails.Clear();
        if (_tray != null) { _tray.Hide(); _tray.QueueFree(); }
        _tray = null;
        if (Draft.Count == 0) { Layout(); return; }

        var panel = _tray = Place(_host, new Panel
        {
            Name = "TrainingLineup", MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        }, 0, 0, TraySpan, TrayHeight);
        Layout();
        panel.AddThemeStyleboxOverride("panel", TrayFrame("0d1417f5", "a28a56", 18));
        Text(panel, Lang.Text("自由编队"), 32, 5, 176, 40, 26, Gold);
        var instruction = Text(panel, Lang.Text("拖动排序　右键移除"), 208, 8, 355, 37, 18, Cream);
        _pickCount = Text(panel, "", 568, 8, 308, 37, 18, Gold);
        _pickCount.HorizontalAlignment = HorizontalAlignment.Right;
        var deck = Place(panel, new Control { MouseFilter = Control.MouseFilterEnum.Pass },
            36, 52, StripSpan, 130);
        var frames = new List<Panel>(Draft.Count);
        var normal = TrayFrame("191512", "a68f65", 14);
        var over = TrayFrame("282119", "f4d88e", 14);
        var drop = TrayFrame("275352", "ffe389", 14);
        int dropIndex = -1;
        void FillTray()
        {
            _pickCount.Text = Lang.Fmt($"已选 {Draft.Count}/{BattleRules.MaxPicks}");
            for (int index = frames.Count; index < Draft.Count; ++index) AddTile(index);
            _ = RefreshThumbnails();
        }
        _fillTray = FillTray;
        FillTray();

        const string facePath = "res://images/ui/reward_screen/reward_skip_button.png";
        var face = ResourceLoader.Exists(facePath) ? ResourceLoader.Load<Texture2D>(facePath) : null;
        var clear = ActionButton(panel, Lang.Text("清空编队"), 725, 43, 157, 45, () =>
        {
            Draft.Clear();
            BuildTray();
        });
        clear.TooltipText = Lang.Text("清空待选的怪物，当前战斗不变。");
        var train = ActionButton(panel, Lang.Text("开始训练"), 715, 101, 177, 54, () => Start(Draft.ToArray()), true);
        train.TooltipText = Lang.Text("按编队开始新战斗，保留牌组、遗物和剩余药水。必需的同伴会自动加入。");
        StyleTrayAction(clear, face, false);
        StyleTrayAction(train, face, true);

        void AddTile(int i)
        {
            var monster = Draft[i].Monster;
            string name = Draft[i].Title;
            bool group = BattleRules.IsGroup(monster);
            var tile = ActionButton(deck, "", i * TileStep, 0, TileSide, TileHeight, () => { });
            tile.Flat = true;
            tile.MouseForcePassScrollEvents = false;
            foreach (var state in new[] { "normal", "pressed", "hover", "hover_pressed" })
                tile.AddThemeStyleboxOverride(state, new StyleBoxEmpty());
            tile.TooltipText = Lang.Fmt($"第 {i + 1} 位　{name}") + (group ? Lang.Text("（含同伴）") : "") +
                Lang.Text("\n单击预览，按住左键拖动调整顺序，右键移除这一位。");
            var frame = Place(tile, new Panel { MouseFilter = Control.MouseFilterEnum.Ignore },
                0, 0, TileSide, TileSide);
            frames.Add(frame);
            frame.AddThemeStyleboxOverride("panel", normal);
            tile.MouseEntered += () => { if (dropIndex != i) frame.AddThemeStyleboxOverride("panel", over); };
            tile.MouseExited += () => { if (dropIndex != i) frame.AddThemeStyleboxOverride("panel", normal); };
            var icon = MonsterCatalog.Portrait(monster);
            string resource = icon?.ResourcePath ?? "";
            bool generic = group || !resource.Contains("/run_history/", StringComparison.Ordinal) ||
                resource.EndsWith("/monster.png", StringComparison.Ordinal) ||
                resource.EndsWith("/elite.png", StringComparison.Ordinal) ||
                resource.EndsWith("/event.png", StringComparison.Ordinal);
            var picture = Place(tile, new TextureRect
            {
                Texture = icon, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, MouseFilter = Control.MouseFilterEnum.Ignore
            }, 5, 5, TileSide - 10, generic ? 56 : TileSide - 10);
            if (generic)
            {
                var caption = Text(tile, ShortName(name), 4, icon == null ? 31 : 59, TileSide - 8, 27, 16, Cream);
                caption.HorizontalAlignment = HorizontalAlignment.Center;
                _pendingThumbnails[i] = new(monster, picture, caption);
            }
            Text(tile, (i + 1).ToString(), 0, TileSide, TileSide, TileHeight - TileSide, 20, Gold)
                .HorizontalAlignment = HorizontalAlignment.Center;

            bool pressed = false, dragged = false;
            int target = i;
            Vector2 down = default;
            tile.GuiInput += ev =>
            {
                if (!Live || _starting || _tray != panel || !tile.IsVisibleInTree()) return;
                if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Right } right)
                {
                    tile.AcceptEvent();
                    if (!right.Pressed) return;
                    Draft.RemoveAt(i);
                    BuildTray();
                }
                else if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left } left)
                {
                    if (left.Pressed)
                    {
                        down = left.Position;
                        pressed = true;
                        dragged = false;
                        target = i;
                        return;
                    }
                    if (!pressed) return;
                    pressed = false;
                    if (dragged)
                    {
                        if (new Rect2(Vector2.Zero, deck.Size).HasPoint(deck.GetLocalMousePosition()))
                            MovePick(Draft, i, target);
                        BuildTray();
                    }
                    else if (new Rect2(Vector2.Zero, tile.Size).HasPoint(left.Position)) Select(Draft[i]);
                }
                else if (ev is InputEventMouseMotion motion && pressed && (dragged || motion.Position.DistanceTo(down) > 6))
                {
                    dragged = true;
                    frames[target].AddThemeStyleboxOverride("panel", normal);
                    target = Math.Clamp((int)((deck.GetLocalMousePosition().X + (TileStep - TileSide) * .5f) / TileStep),
                        0, frames.Count - 1);
                    dropIndex = target;
                    frames[target].AddThemeStyleboxOverride("panel", drop);
                    instruction.Text = Lang.Fmt($"第 {i + 1} 位  →  第 {target + 1} 位");
                }
            };
        }
    }
}
