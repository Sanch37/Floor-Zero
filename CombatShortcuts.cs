using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using static TrainingGround.ArenaUi;
using Tool = TrainingGround.PlayerTools.Tool;

namespace TrainingGround;

internal static class CombatShortcuts
{
    private static Controls? _controls;
    private static bool _loggedError;

    internal static void Tick(bool visible)
    {
        try
        {
            if (!visible || !Available() || Arena.Player is not { } player ||
                NCombatRoom.Instance is not { } room)
            {
                _controls?.Hide();
                return;
            }
            if (_controls == null || _controls.Room != room)
            {
                Detach();
                _controls = new Controls(room);
            }
            _controls.Update(player);
        }
        catch (Exception error)
        {
            // A skin switch can replace controls while combat is open. Never break the
            // rest of the training drawer if this frame has no usable native anchors.
            _controls?.Hide();
            if (_loggedError) return;
            _loggedError = true;
            Plugin.Log.Error("训练场快捷按钮暂时不可用 " + error);
        }
    }

    private static bool Available() =>
        Arena.Ready && !Modal && Arena.Player?.PlayerCombatState?.Phase == PlayerTurnPhase.Play &&
        NCombatRoom.Instance is { Ui: { Hand: { InCardPlay: false, IsInCardSelection: false } } ui } room &&
        Shown(ui) && ActiveScreenContext.Instance.IsCurrent(room) &&
        NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection != true;

    private static bool Shown(Control? node) => node != null && GodotObject.IsInstanceValid(node) &&
        !node.IsQueuedForDeletion() && node.IsVisibleInTree() && node.Modulate.A > .05f;

    internal static void Detach()
    {
        _loggedError = false;
        _controls?.Dispose();
        _controls = null;
    }

    // Reserve the whole column so two resource counters never split the three keys.
    internal static Rect2 Column(Rect2 anchor, float scale, bool right, float offset)
    {
        var size = new Vector2(40, 130) * scale;
        float x = right ? anchor.End.X + 8 * scale : anchor.Position.X - size.X - 8 * scale;
        return new Rect2(new Vector2(x, anchor.GetCenter().Y - size.Y * .5f + offset * scale), size);
    }

    private const int DrawWidth = 60, DrawHeight = 40, DrawStep = DrawHeight + 6;

    internal static Rect2 DrawKeys(Rect2 pile, float scale, Rect2 viewport, float offset)
    {
        var size = new Vector2(DrawWidth, DrawStep + DrawHeight) * scale;
        // Leave room for the active Top's glow even when the pile hugs the bottom edge.
        float y = Math.Min(pile.GetCenter().Y - size.Y * .5f + offset * scale, viewport.End.Y - size.Y - 8 * scale);
        return new Rect2(new Vector2(pile.End.X + 9 * scale, y), size);
    }

    private static bool FitsInHud(Rect2 rect, Rect2 viewport, List<Rect2> obstacles)
    {
        if (!viewport.Encloses(rect)) return false;
        foreach (var blocked in obstacles)
            if (blocked.Grow(3).Intersects(rect)) return false;
        return true;
    }

    internal static Rect2 FindDrawColumn(Rect2 pile, float scale, Rect2 viewport, List<Rect2> obstacles)
    {
        if (!pile.HasArea()) return default;
        // Check both directions, including the gap below the Regent's star counter.
        foreach (float factor in (ReadOnlySpan<float>)[1, .86f, .78f])
        {
            foreach (float offset in (ReadOnlySpan<float>)[0, -10, 10, -20, 20, -40, 40, -60, 60])
            {
                var rect = DrawKeys(pile, scale * factor, viewport, offset);
                if (FitsInHud(rect, viewport, obstacles)) return rect;
            }
        }
        return default;
    }

    internal static Rect2 HealthColumn(Rect2 hp, Rect2 gold)
    {
        // Use only the gap between the two native controls, even with a long HP label.
        float gap = gold.Position.X - hp.End.X;
        if (!hp.HasArea() || !gold.HasArea() || gap < 16 || gap > hp.Size.Y * 2) return default;
        float diameter = Math.Min(gap, hp.Size.Y * .425f);
        var center = new Vector2(hp.End.X + gap / 2, hp.GetCenter().Y);
        var size = new Vector2(diameter, diameter * 2.16f);
        return new Rect2(center - size / 2, size);
    }

    private sealed class Controls
    {
        private const float Diameter = 40f;
        private readonly Control _host;
        private readonly Button _draw, _top, _hurt, _heal;
        private bool? _topOn;
        private readonly Buttons _energyKeys, _starKeys, _arrowKeys;
        private readonly List<Rect2> _obstacles = new(24);
        private readonly NCombatUi _ui;
        private readonly Control? _drawIcon, _drawCount, _arrows;
        private readonly SceneTree _tree;
        private readonly List<Control> _candidates = new();
        private ulong _retryCountersAt;
        private readonly List<Extra> _extras = new();
        private NEnergyCounter? _energy;
        private Control? _stars, _energyAnchor;
        private Transform2D _fromCanvas;
        private Rect2 _viewport;
        internal readonly NCombatRoom Room;

        internal Controls(NCombatRoom room)
        {
            Room = room;
            _ui = room.Ui;
            _drawIcon = _ui.DrawPile.GetNodeOrNull<Control>("Icon");
            _drawCount = _ui.DrawPile.GetNodeOrNull<Control>("CountContainer/Count");
            _host = new Control
            {
                Name = "TrainingShortcuts", Theme = ArenaUi.Theme, MouseFilter = Control.MouseFilterEnum.Ignore
            };
            // The hand and previews draw after these buttons and get the first
            // chance to handle clicks. Hovering a card must never move the keys.
            _ui.AddChild(_host);
            _ui.MoveChild(_host, _ui.CardPreviewContainer.GetIndex());
            _host.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            _energyKeys = Native(Tool.Energy, Lang.Text("能量"));
            _starKeys = Native(Tool.Stars, Lang.Text("特殊资源"));
            _arrowKeys = MakeGroup("Arrows", Lang.Text("箭矢"), null, direction =>
            {
                if (Arena.Player is { } player) ArrowSupply.Click(player, direction, Input.IsKeyPressed(Key.Shift));
                if (direction == 0) TrainingPreferences.Changed();
            });
            _draw = DrawButton("+1", () => PlayerTools.Quick(Tool.Draw));
            _draw.Name = "Draw";
            _draw.TooltipText = Lang.Text("抽 1 张牌");
            _top = DrawButton("", () => { TopMode.Toggle(); TrainingPreferences.Changed(); });
            _top.Name = "UnceasingTop";
            _top.Draw += DrawTopOutline;
            _hurt = Make("Hurt", Lang.Text("无视格挡自伤 1 点，按住 Shift 自伤 5 点"), Tool.Hurt, -1,
                () => PlayerTools.Quick(Tool.Hurt, true));
            _heal = Make("Heal", Lang.Text("回复 1 点生命，按住 Shift 回复 5 点"), Tool.Heal, 1,
                () => PlayerTools.Quick(Tool.Heal));
            _arrows = _ui.GetNodeOrNull<Control>("%FoolCombatUi")?.GetNodeOrNull<Control>("%ArrowContainer");
            _tree = room.GetTree();
            foreach (var node in _ui.FindChildren("*", "Control", recursive: true, owned: false))
                Watch(node);
            _tree.NodeAdded += Watch;
        }

        private void Watch(Node node)
        {
            if (node is Control counter && ExtraResource.IsCounter(node.GetType()) &&
                GodotObject.IsInstanceValid(_ui) && _ui.IsAncestorOf(node) && !_candidates.Contains(counter) &&
                !_extras.Exists(item => item.Anchor == counter))
            {
                _candidates.Add(counter);
                _retryCountersAt = 0;
            }
        }

        internal void Hide()
        {
            if (GodotObject.IsInstanceValid(_host)) _host.Visible = false;
            if (GodotObject.IsInstanceValid(_heal)) _heal.Visible = false;
            if (GodotObject.IsInstanceValid(_hurt)) _hurt.Visible = false;
        }

        internal void Dispose()
        {
            if (GodotObject.IsInstanceValid(_tree)) _tree.NodeAdded -= Watch;
            Hide();
            if (GodotObject.IsInstanceValid(_host)) _host.QueueFree();
            if (GodotObject.IsInstanceValid(_heal)) _heal.QueueFree();
            if (GodotObject.IsInstanceValid(_hurt)) _hurt.QueueFree();
        }

        internal void Update(Player player)
        {
            var state = player.PlayerCombatState!;
            var hero = player.Creature;
            // Brief damage and card-resolution locks block input in CanClick(). Only
            // persistent limits should change a shortcut's color or enabled style.
            _energyKeys.Sync(state.Energy, 0, PlayerTools.MaxValue, ResourceRules.Infinite(state, Tool.Energy));
            _starKeys.Sync(state.Stars, 0, PlayerTools.MaxValue, ResourceRules.Infinite(state, Tool.Stars));
            Disable(_heal, hero.CurrentHp >= hero.MaxHp);
            Disable(_hurt, BattleRules.LockPlayer && hero.CurrentHp <= 1);
            SyncTop();
            Disable(_draw, state.Hand.Cards.Count >= CardPile.MaxCardsInHand ||
                (state.DrawPile.Cards.Count == 0 && state.DiscardPile.Cards.Count == 0));

            _host.Visible = true;
            _fromCanvas = _host.GetGlobalTransformWithCanvas().AffineInverse();
            _viewport = new Rect2(Vector2.Zero, _host.Size).Grow(-3f);
            _obstacles.Clear();

            // The game recreates its energy counter for each character. A skin can also
            // replace just that node without changing the room or the player.
            var container = _ui.EnergyCounterContainer;
            if (!Shown(_energy) || _energy!.GetParent() != container)
            {
                _energy = Child<NEnergyCounter>(container);
                _energyAnchor = _energy?.GetNodeOrNull<Control>("Label");
                _stars = _energy == null ? null : Child<NStarCounter>(_energy, includeHidden: true);
            }
            var star = Bounds(_stars);
            if (star.HasArea()) _obstacles.Add(star);
            var arrows = Shown(_arrows) && _arrows!.GetChildCount() > 0 ? Bounds(_arrows) : default;
            if (arrows.HasArea()) _obstacles.Add(arrows);
            var orb = Shown(container) ? Bounds(_energy) : default;
            // Some skins use a zero-size root. The fixed label box then supplies
            // the anchor, without measuring the text or reacting to hover tips.
            if (!orb.HasArea() && Shown(container) && Shown(_energy)) orb = Bounds(_energyAnchor);
            CollectExtras(player, orb);
            var pile = Bounds(_ui.DrawPile);
            if (Shown(_ui.DrawPile) && Shown(_ui.DrawPile.GetParent() as Control))
                pile = Union(Union(pile, Bounds(_drawIcon)), Bounds(_drawCount));
            else pile = default;
            if (orb.HasArea()) _obstacles.Add(orb);
            if (pile.HasArea()) _obstacles.Add(pile);
            PlaceColumn(_energyKeys, orb, ScaleOf(_energy) * .93f, true);
            PlaceColumn(_starKeys, star, ScaleOf(_stars), false);
            if (arrows.HasArea() && state.Arrows.Count > 0)
            {
                int available = state.AvailableArrowCount;
                _arrowKeys.Sync(available, 0, available + (ArrowSupply.CanAdd(state) ? 1 : 0),
                    ArrowSupply.Infinite(player));
                PlaceColumn(_arrowKeys, arrows, .88f, true);
            }
            else _arrowKeys.Hide();
            foreach (var extra in _extras)
                PlaceColumn(extra.Keys, extra.Bounds, .83f, true);
            PlaceDrawPair(pile, ScaleOf(_ui.DrawPile));

            var bar = NRun.Instance?.GlobalUi?.TopBar;
            // The top bar has its own opaque background above the combat UI.
            // Health keys share the toolbar's coordinates, below native tips.
            var hudSpace = Hud.GetGlobalTransformWithCanvas().AffineInverse();
            var health = HealthColumn(Bounds(bar?.Hp, hudSpace), Bounds(bar?.Gold, hudSpace));
            if (health.HasArea() && new Rect2(Vector2.Zero, Hud.Size).Encloses(health))
            {
                float scale = health.Size.X / Diameter;
                Show(_heal, health.Position, scale);
                Show(_hurt, new Vector2(health.Position.X, health.End.Y - health.Size.X), scale);
            }
            else _heal.Visible = _hurt.Visible = false;
        }

        private sealed class Extra(ExtraResource resource, Buttons keys)
        {
            internal Control? Anchor;
            internal Func<bool>? Attached;
            internal Label? Badge;
            internal int? Displayed;
            internal readonly ExtraResource Resource = resource;
            internal readonly Buttons Keys = keys;
            internal Rect2 Bounds;
        }

        private Extra Group(ExtraResource resource)
        {
            foreach (var item in _extras)
                if (item.Resource == resource) return item;
            var keys = MakeGroup("Resource" + _extras.Count, Lang.Fmt($"特殊资源（{resource.Name}）"), null,
                direction => resource.Click(direction, Input.IsKeyPressed(Key.Shift)));
            var group = new Extra(resource, keys);
            _extras.Add(group);
            return group;
        }

        private void BindCounters(Player player)
        {
            // A mod can mount the display before binding its owner or resource.
            // Retry incomplete counters without polling their fields every frame.
            var now = Time.GetTicksMsec();
            if (now < _retryCountersAt) return;
            _retryCountersAt = now + 200;
            for (int i = _candidates.Count - 1; i >= 0; --i)
            {
                var node = _candidates[i];
                if (GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion())
                {
                    if (!Shown(node)) continue;
                    try
                    {
                        var resource = ExtraResource.Bind(node, player, out var attached);
                        if (resource == null) continue;
                        var group = Group(resource);
                        group.Anchor = node;
                        group.Attached = attached;
                    }
                    catch (Exception e) { Plugin.Log.Error("训练场特殊资源未接入 " + e.GetBaseException().Message); }
                }
                _candidates.RemoveAt(i);
            }
        }

        private void CollectExtras(Player player, Rect2 orb)
        {
            var resources = SpecialResources.For(player);
            if (_candidates.Count > 0) BindCounters(player);
            var choices = resources.Choices;
            for (int index = 0; index < choices.Count; index++)
                if (choices[index].Usable) Group(choices[index]);

            int missing = 0;
            for (int i = _extras.Count - 1; i >= 0; --i)
            {
                var item = _extras[i];
                var resource = item.Resource;
                try
                {
                    if (resource.Usable)
                    {
                        if (item.Attached?.Invoke() == false)
                        {
                            var old = item.Anchor;
                            item.Anchor = null;
                            item.Attached = null;
                            if (GodotObject.IsInstanceValid(old) && !old!.IsQueuedForDeletion()) Watch(old);
                        }
                        if (resource.Infinite && CanClick()) resource.Refill();
                        int amount = resource.Amount;
                        item.Keys.Sync(amount, resource.Minimum,
                            resource.Maximum, resource.Infinite);
                        item.Bounds = Bounds(item.Anchor);
                        bool needsBadge = false;
                        if (!item.Bounds.HasArea() && orb.HasArea())
                        {
                            // Some frameworks create the native counter only after the first gain.
                            var rect = new Rect2(orb.GetCenter().X - 72, orb.Position.Y - 92 - 116 * missing++, 144, 38);
                            if (Fits(rect))
                            {
                                var badge = item.Badge ??= Text(_host, "", 0, 0, 144, 38, 18, Gold);
                                badge.HorizontalAlignment = HorizontalAlignment.Center;
                                if (item.Displayed != amount)
                                {
                                    badge.Text = $"{amount}  {resource.Name}";
                                    item.Displayed = amount;
                                }
                                badge.Position = rect.Position;
                                needsBadge = true;
                                item.Bounds = rect;
                            }
                        }
                        if (item.Badge != null) item.Badge.Visible = needsBadge;
                        if (item.Bounds.HasArea()) _obstacles.Add(item.Bounds);
                        continue;
                    }
                }
                catch (Exception e) { Plugin.Log.Error("训练场特殊资源已停用 " + e.GetBaseException().Message); }
                item.Keys.Dispose();
                item.Badge?.QueueFree();
                _extras.RemoveAt(i);
            }
        }

        private static void Disable(Button button, bool disabled)
        {
            if (button.Disabled == disabled) return;
            button.Disabled = disabled;
            button.Modulate = disabled ? new Color("bac0cdcf") : Colors.White;
        }

        private static T? Child<T>(Control parent, bool includeHidden = false) where T : Control
        {
            for (int i = parent.GetChildCount() - 1; i >= 0; --i)
                if (parent.GetChild(i) is T child && (includeHidden || Shown(child))) return child;
            return null;
        }

        // Each native control may live in a different CanvasLayer. Map the full local
        // rectangle (including pivots, rotation and parent scales) into our host space.
        private Rect2 Bounds(Control? node) => Bounds(node, _fromCanvas);

        private static Rect2 Bounds(Control? node, Transform2D fromCanvas) => Shown(node)
            ? (fromCanvas * node!.GetGlobalTransformWithCanvas()) * new Rect2(Vector2.Zero, node.Size)
            : default;

        private float ScaleOf(Control? node) => Shown(node)
            ? Math.Clamp((_fromCanvas * node!.GetGlobalTransformWithCanvas()).Y.Length(), .75f, 1.4f)
            : 1f;

        private static Rect2 Union(Rect2 a, Rect2 b) =>
            !a.HasArea() ? b : !b.HasArea() ? a : a.Merge(b);

        private bool Fits(Rect2 rect) => FitsInHud(rect, _viewport, _obstacles);

        private sealed class Buttons(Button up, Button down, Button forever, string name)
        {
            private bool? _on;
            private readonly StyleBoxFlat _active = Box("16524e", "84f0d0", 20, 2);
            private readonly StyleBox _normal = forever.GetThemeStylebox("normal");

            internal void Sync(int amount, int min, int max, bool infinite)
            {
                Disable(up, amount >= max);
                Disable(down, amount <= min);
                if (_on == infinite) return;
                _on = infinite;
                forever.TooltipText = (infinite ? Lang.Text("关闭无限") : Lang.Text("开启无限")) + name;
                forever.AddThemeStyleboxOverride("normal", infinite ? _active : _normal);
                forever.AddThemeStyleboxOverride("hover", infinite ? Box("20645b", "c4ffed", 20, 2) :
                    Box("363648", "ffe6ab", 20, 2));
            }

            internal void PlaceAt(Vector2 origin, float s)
            {
                Show(up, origin, s);
                Show(down, origin + Vector2.Down * 45 * s, s);
                Show(forever, origin + Vector2.Down * 90 * s, s);
            }

            internal void Hide() => up.Visible = down.Visible = forever.Visible = false;
            internal void Dispose()
            {
                Hide();
                up.QueueFree();
                down.QueueFree();
                forever.QueueFree();
            }
        }

        private Buttons Native(Tool tool, string label) => MakeGroup(tool.ToString(), label, tool, direction =>
        {
            if (direction != 0) PlayerTools.Quick(tool, direction < 0);
            else if (Arena.Player?.PlayerCombatState is { } state)
            {
                ResourceRules.Toggle(state, tool);
                TrainingPreferences.Changed();
            }
        });

        private Buttons MakeGroup(string id, string name, Tool? tool, Action<int> click) => new(
            Make(id + "Up", name + Lang.Text("增加 1，按住 Shift 增加 5"), tool, 1, () => click(1)),
            Make(id + "Down", name + Lang.Text("减少 1，按住 Shift 减少 5"), tool, -1, () => click(-1)),
            Make(id + "Infinite", Lang.Text("开启无限") + name, tool, 0, () => click(0)), name);

        private void PlaceColumn(Buttons keys, Rect2 anchor, float scale, bool preferRight)
        {
            if (anchor.HasArea())
            {
                // Only fixed counters, other keys and screen edges affect placement.
                for (int attempt = 0; attempt < 4; ++attempt)
                {
                    bool right = (attempt & 1) == 0 ? preferRight : !preferRight;
                    float s = attempt < 2 ? scale : scale * .8f;
                    foreach (float offset in (ReadOnlySpan<float>)[0, -22, 22, -44, 44, -68, 68])
                    {
                        var group = Column(anchor, s, right, offset);
                        if (!Fits(group)) continue;
                        keys.PlaceAt(group.Position, s);
                        _obstacles.Add(group);
                        return;
                    }
                }
            }
            keys.Hide();
        }

        private void PlaceDrawPair(Rect2 pile, float scale)
        {
            var rect = FindDrawColumn(pile, scale, _viewport, _obstacles);
            if (!rect.HasArea())
            {
                _draw.Visible = _top.Visible = false;
                return;
            }
            float s = rect.Size.X / DrawWidth;
            Show(_draw, rect.Position, s);
            Show(_top, rect.Position + Vector2.Down * (DrawStep * s), s);
        }

        private bool CanClick() => Available() && Room == NCombatRoom.Instance && !Arena.Editing && !Presentation.Capturing &&
            !CombatManager.Instance.PlayerActionsDisabled && Arena.Player is { } player &&
            !CombatManager.Instance.IsExecutingCardOrPotionEffect(player);

        private Button DrawButton(string text, Action action)
        {
            var button = ActionButton(_host, text, 0, 0, DrawWidth, DrawHeight, () => { if (CanClick()) action(); });
            button.AddThemeFontSizeOverride("font_size", 22);
            button.AddThemeColorOverride("font_color", Gold);
            button.AddThemeConstantOverride("outline_size", 4);
            button.AddThemeColorOverride("font_outline_color", new Color("17232d"));
            button.AddThemeStyleboxOverride("normal", DrawFace(false, false));
            button.AddThemeStyleboxOverride("hover", DrawFace(false, true));
            button.AddThemeStyleboxOverride("pressed", Box("11232a", "f4ce70", 15, 2));
            button.AddThemeStyleboxOverride("disabled", Box("152731", "586768", 15, 2));
            return button;
        }

        private static StyleBoxFlat DrawFace(bool active, bool hover)
        {
            var style = Box(active ? "19594d" : "1e3039",
                active ? (hover ? "d7ffcd" : "90f4b0") : (hover ? "ffe6ab" : "c4a158"), 15, 2);
            style.ShadowColor = new Color(active ? "86ffe878" : "060912c4");
            style.ShadowSize = active ? 7 : 3;
            style.ShadowOffset = new Vector2(0, active ? 0 : 2);
            return style;
        }

        // Variant B from design/top-six.html. Keep the two gaps between the
        // spindle and the bowl open even when the button is scaled down.
        private static Vector2[] TraceTop(Vector2 start, params (Vector2 C1, Vector2 C2, Vector2 End)[] arcs)
        {
            static Vector2 Local(Vector2 p) => p.Rotated(Mathf.DegToRad(-36)) * .5f;
            var points = new List<Vector2> { Local(start) };
            foreach (var (c1, c2, end) in arcs)
            {
                int steps = Math.Max(4, Mathf.CeilToInt(start.DistanceTo(end) / 3f));
                for (int i = 1; i <= steps; i++)
                    points.Add(Local(start.BezierInterpolate(c1, c2, end, (float)i / steps)));
                start = end;
            }
            return points.ToArray();
        }

        private static readonly Vector2[] TopSpindle = TraceTop(new(-3, -35),
            (new(-2.73333f, -37), new(-1.73333f, -38), new(0, -38)),
            (new(1.66667f, -38), new(2.66667f, -37), new(3, -35)),
            (new(5.7f, -16), new(8, -9), new(15, -1)),
            (new(5, 2.8f), new(-5, 2.8f), new(-15, -1)),
            (new(-8, -9), new(-5.7f, -16), new(-3, -35)));

        private static readonly Vector2[] TopOutline = TraceTop(new(-15, -9.5f),
            (new(-31, -6.6f), new(-38.6f, 0), new(-33.6f, 7.5f)),
            (new(-29.7f, 13.2f), new(-20, 14), new(-13, 19.5f)),
            (new(-8, 23.5f), new(-5.5f, 29), new(-2.5f, 34)),
            (new(-.83333f, 36.66667f), new(.83333f, 36.66667f), new(2.5f, 34)),
            (new(6, 28), new(8, 23), new(13, 19.5f)),
            (new(21, 13.6f), new(30, 13), new(33.5f, 7.5f)),
            (new(38.6f, 0), new(31, -6.6f), new(15, -9.5f)));

        private static readonly Vector2[] TopRim = TraceTop(new(-34.3f, 3),
            (new(-30, 12), new(29, 12.5f), new(34.3f, 3)));

        private void DrawTopOutline()
        {
            Color ink = _topOn == true ? new Color("bcffd1") : Gold;
            _top.DrawSetTransform(_top.Size * .5f);
            _top.DrawPolyline(TopSpindle, ink, 1.8f, antialiased: true);
            _top.DrawPolyline(TopOutline, ink, 1.75f, antialiased: true);
            _top.DrawCircle(TopOutline[0], .875f, ink, antialiased: true);
            _top.DrawCircle(TopOutline[^1], .875f, ink, antialiased: true);
            _top.DrawPolyline(TopRim, ink, 1.6f, antialiased: true);
            _top.DrawSetTransform(Vector2.Zero);
        }

        private void SyncTop()
        {
            bool active = TopMode.Enabled;
            if (_topOn == active) return;
            _topOn = active;
            _top.TooltipText = active ? Lang.Text("不休陀螺已开启，点击关闭") : Lang.Text("开启不休陀螺，手牌为空时自动抽 1 张牌");
            _top.AddThemeStyleboxOverride("normal", DrawFace(active, false));
            _top.AddThemeStyleboxOverride("hover", DrawFace(active, true));
            _top.QueueRedraw();
        }

        private static void Show(Button button, Vector2 position, float scale)
        {
            if (button.Scale != Vector2.One * scale) button.Scale = Vector2.One * scale;
            var rounded = position.Round();
            if (button.Position != rounded) button.Position = rounded;
            button.Visible = true;
        }

        private Button Make(string id, string tip, Tool? tool, int direction, Action click)
        {
            var (fill, border, ink) = tool switch
            {
                Tool.Stars => ("302540", "c69ce2", "f0c3ff"),
                null => ("183442", "76b5ca", "a3e9ff"),
                Tool.Hurt => ("44272f", "ba7865", "ff9992"),
                Tool.Heal => ("1d3938", "78ad99", "9be5c8"),
                _ => ("1e3039", "c4a158", "f4ce70")
            };
            var parent = tool is Tool.Hurt or Tool.Heal ? Hud : _host;
            var button = ActionButton(parent, "", 0, 0, (int)Diameter, (int)Diameter,
                () => { if (CanClick()) click(); });
            if (parent == Hud) Hud.MoveChild(button, 0);
            button.Name = id;
            button.TooltipText = tip;
            button.AddThemeFontSizeOverride("font_size", 20);
            button.AddThemeColorOverride("font_color", new Color(ink));
            button.AddThemeStyleboxOverride("normal", Surface(fill, border));
            button.AddThemeStyleboxOverride("hover", Surface(fill, "ffe6ab"));
            button.AddThemeStyleboxOverride("pressed", Surface("131b28", ink));
            button.AddThemeStyleboxOverride("disabled", Surface("151b25", "505662"));
            if (direction == 0)
            {
                // Draw a continuous infinity sign independent of the selected language font.
                var curve = new Vector2[49];
                for (int i = 0; i < curve.Length; i++)
                {
                    float t = Mathf.Tau * i / (curve.Length - 1);
                    curve[i] = new Vector2(20 + 12 * Mathf.Sin(t), 20 + 6 * Mathf.Sin(2 * t));
                }
                button.Draw += () => button.DrawPolyline(curve, new Color(ink), 3.3f, antialiased: true);
            }
            else
            {
                // Geometric signs stay centered across the game's language-specific fonts.
                Bar(11, 18, 18, 4);
                if (direction > 0) Bar(18, 11, 4, 18);
            }
            return button;

            void Bar(int x, int y, int width, int height) =>
                Place(button, new ColorRect { Color = new Color(ink), MouseFilter = Control.MouseFilterEnum.Ignore },
                    x, y, width, height);

            StyleBoxFlat Surface(string color, string rim)
            {
                var style = Box(color, rim, 20, 2);
                style.ShadowColor = new Color("060912b0");
                style.ShadowSize = 3;
                style.ShadowOffset = new Vector2(0, 2);
                return style;
            }
        }
    }
}
