using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

// A fresh set of picks owns new positions, even if its IDs happen to match.
// Retrying keeps the same lineup object. Only explicit training presets export positions.
internal sealed class FormationEditor
{
    private sealed class Plan
    {
        internal ulong Room;
        internal readonly Dictionary<BattleRules.Seat, Vector2> Positions = new();
        internal readonly Dictionary<int, Vector2> CrabOffsets = new();
    }

    private sealed class Placement(NCreature body)
    {
        internal readonly BattleRules.Seat? Seat = BattleRules.InitialSeat(body.Entity);
        internal Vector2 Home = body.Position;
        internal Vector2? Pinned;
    }

    private static readonly ConditionalWeakTable<IReadOnlyList<MonsterModel>, Plan> Plans = new();
    private static readonly ConditionalWeakTable<NCreature, Placement> Places = new();
    private sealed class Origin(Node2D controller) { internal Vector2 Home = controller.Position; }
    private static readonly ConditionalWeakTable<Node2D, Origin> CrabOrigins = new();
    private static FormationEditor? _editor;

    private static Placement PlaceOf(NCreature body) => Places.GetValue(body, static c => new Placement(c));

    // A mixed formation is repacked after changes to its size or membership.
    // Keep the new automatic position as the reset target, including after summons.
    internal static void AfterPlacement(NCreature body)
    {
        if (!Places.TryGetValue(body, out var place)) return;
        place.Home = body.Position;
        if (place.Pinned is { } point) body.Position = point;
    }

    // Both invisible claw holders live under the enemy container. Their shared
    // controller can live on another canvas. Translate the whole rig together.
    private static void PlaceCrab(Node2D rig, IReadOnlyList<NCreature> claws, Vector2 offset)
    {
        if (claws.Count == 0) return;
        var parent = claws[0].GetParent<CanvasItem>().GetGlobalTransformWithCanvas();
        var rigParent = rig.GetGlobalTransformWithCanvas() * rig.GetTransform().AffineInverse();
        var home = CrabOrigins.GetValue(rig, static n => new Origin(n));
        rig.Position = home.Home + rigParent.AffineInverse().BasisXform(parent.BasisXform(offset));
        for (int i = 0; i < claws.Count; ++i)
            claws[i].Position = PlaceOf(claws[i]).Home + offset;
    }

    internal static void AfterCrabPlacement(Node2D rig, List<NCreature> claws)
    {
        if (claws.Count == 0 || !Plans.TryGetValue(Arena.Lineup, out var plan)) return;
        if (CrabOrigins.TryGetValue(rig, out var origin)) origin.Home = rig.Position;
        foreach (var claw in claws) AfterPlacement(claw);
        if (PlaceOf(claws[0]).Seat is { } seat && plan.CrabOffsets.TryGetValue(seat.Pick, out var offset))
            PlaceCrab(rig, claws, offset);
    }

    internal static Presets.FieldEntry[]? CaptureField()
    {
        if (NCombatRoom.Instance is not { } room) return null;
        var entries = new List<Presets.FieldEntry>();
        var crabs = new HashSet<int>();
        Plans.TryGetValue(Arena.Lineup, out var plan);
        foreach (var body in room.CreatureNodes)
        {
            if (!VisibleEnemy(body) || BattleRules.InitialSeat(body.Entity) is not { } seat) continue;
            var monster = body.Entity.Monster!;
            Presets.FieldPoint? point = null;
            if (plan != null)
            {
                if (plan.Positions.TryGetValue(seat, out var pos))
                    point = new(pos.X, pos.Y);
                else if (plan.CrabOffsets.TryGetValue(seat.Pick, out var offset) &&
                    BattleRules.CrabController(room, body) != null && crabs.Add(seat.Pick))
                    point = new(offset.X, offset.Y, true);
            }
            var health = Behaviors.SavedHealth(monster);
            var cycle = Behaviors.SavedCycle(monster);
            if (point != null || health != null || cycle != null)
                entries.Add(new(seat, point, health, cycle));
        }
        return entries.Count == 0 ? null : entries.ToArray();
    }

    internal static string? ApplyField(NCombatRoom room, Presets.FieldEntry[] entries)
    {
        var targets = new Dictionary<BattleRules.Seat, NCreature>();
        foreach (var body in room.CreatureNodes)
            if (VisibleEnemy(body) && BattleRules.InitialSeat(body.Entity) is { } seat)
                targets.TryAdd(seat, body);
        int skipped = 0;
        string? firstIssue = null;
        foreach (var entry in entries)
        {
            if (!targets.TryGetValue(entry.Seat, out var body))
            {
                firstIssue ??= Lang.Fmt($"编队位置未找到 {entry.Seat.Monster}");
                skipped++;
                continue;
            }
            var monster = body.Entity.Monster!;
            string? issue = null;
            try
            {
                if (entry.Position is { } pos)
                {
                    var plan = Plans.GetValue(Arena.Lineup, static _ => new Plan());
                    if (pos.CrabOffset && BattleRules.CrabController(room, body) != null)
                        plan.CrabOffsets[entry.Seat.Pick] = new(pos.X, pos.Y);
                    else if (!pos.CrabOffset && !BattleRules.SceneControlsPosition(body.Entity))
                        plan.Positions[entry.Seat] = new(pos.X, pos.Y);
                    else issue = Lang.Text("站位受场景控制");
                    plan.Room = 0;
                }
                if (entry.Health is { } hp && !Behaviors.SetHealth(monster, hp.Current, hp.Maximum))
                    issue ??= Lang.Text("当前阶段无法调整生命");
                if (entry.Cycle is { } steps && !Behaviors.RestoreCycle(monster, steps))
                    issue ??= Lang.Text("开场阶段无法使用所选意图");
            }
            catch (Exception ex)
            {
                issue ??= Lang.Text("部分配置不可用");
                Plugin.Log.Warn($"无法完全恢复预设中的 {entry.Seat.Monster} {ex.GetBaseException().Message}");
            }
            if (issue != null)
            {
                firstIssue ??= $"{entry.Seat.Monster} {issue}";
                skipped++;
            }
        }
        return skipped > 1 ? Lang.Fmt($"{firstIssue}，共 {skipped} 个目标未完全恢复") : firstIssue;
    }

    internal static void Tick()
    {
        var room = NCombatRoom.Instance;
        if (room != null && Arena.Ready) Presets.ApplyQueuedField(room);
        if (_editor is { } view)
        {
            if (!IsPanel(view._surface)) _editor = null;
            else if (!Arena.Ready || GameBlocked || Arena.Editing || room != view._room ||
                !view.ActorsLive())
            {
                ClosePanel();
                _editor = null;
            }
            else view.SyncOutline();
        }
        if (!Arena.Ready || room == null || !Plans.TryGetValue(Arena.Lineup, out var plan) ||
            plan.Room == room.GetInstanceId()) return;
        plan.Room = room.GetInstanceId();
        if (plan.CrabOffsets.Count > 0) RestoreCrabPositions(room, plan);
        if (plan.Positions.Count == 0 && plan.CrabOffsets.Count == 0) return;
        foreach (var node in room.CreatureNodes)
        {
            if (!VisibleEnemy(node) || BattleRules.SceneControlsPosition(node.Entity)) continue;
            var place = PlaceOf(node);
            if (place.Seat is not { } key || !plan.Positions.TryGetValue(key, out var point)) continue;
            node.Position = point;
            place.Pinned = point;
        }
        room.UpdateCreatureNavigation();
    }

    // Capture the room only when restoring an actual crab formation, not in Tick.
    private static void RestoreCrabPositions(NCombatRoom room, Plan plan)
    {
        foreach (var group in room.CreatureNodes.Where(VisibleEnemy).GroupBy(n => BattleRules.CrabController(room, n)))
            if (group.Key is { } rig && PlaceOf(group.First()).Seat is { } seat &&
                plan.CrabOffsets.TryGetValue(seat.Pick, out var offset))
                PlaceCrab(rig, group.ToArray(), offset);
    }

    private static bool VisibleEnemy(NCreature body) =>
        GodotObject.IsInstanceValid(body) && body.IsInsideTree() && body.IsVisibleInTree() &&
        body.Entity.IsEnemy && body.Entity.Monster != null && body.Entity.IsAlive &&
        !body.IsPlayingDeathAnimation;

    private static bool Live(NCreature body) => VisibleEnemy(body) &&
        NCombatRoom.Instance?.GetCreatureNode(body.Entity) == body;

    // GetCreatureNode is a linear lookup. Check all retained references against
    // one snapshot, including replacements that do not change the total count.
    private bool ActorsLive()
    {
        _members.Clear();
        if (_room.CreatureNodes is List<NCreature> nodes)
        {
            foreach (var node in nodes) _members.Add(node);
        }
        else _members.UnionWith(_room.CreatureNodes);
        foreach (var actor in _actors)
            if (!_members.Contains(actor) || !VisibleEnemy(actor)) return false;
        return true;
    }

    internal static void Open(NCreature selected)
    {
        if (!Arena.Ready || GameBlocked || !Live(selected) || NCombatRoom.Instance is not { } room) return;
        var plan = Plans.GetValue(Arena.Lineup, static _ => new Plan());
        Tick();
        var editor = new FormationEditor(room, selected, plan);
        OpenPanel(editor._surface);
        _editor = editor;
        editor._surface.TreeExiting += () => { if (_editor == editor) _editor = null; };
        editor.Layout();
        editor.Select(selected);
    }

    private readonly NCombatRoom _room;
    private readonly NCreature[] _actors;
    private readonly HashSet<NCreature> _members = new(ReferenceEqualityComparer.Instance);
    private readonly Plan _plan;
    private readonly Control _surface;
    private readonly Panel _bar;
    private readonly Label _name, _hint;
    private readonly Button _reset;
    private NCreature _selected;
    private NCreature? _drag, _right;
    private Node2D? _dragRig;
    private NCreature[] _dragClaws = [];
    private Vector2 _anchor, _origin;
    private Rect2 _outline;
    private bool _changed;

    private FormationEditor(NCombatRoom room, NCreature selected, Plan plan)
    {
        _room = room;
        _actors = room.CreatureNodes.Where(VisibleEnemy).ToArray();
        _selected = selected;
        _plan = plan;
        _surface = new Control
        {
            Name = "TrainingFormationEditor", MouseFilter = Control.MouseFilterEnum.Stop,
            MouseForcePassScrollEvents = false
        };
        _bar = Place(_surface, new Panel { MouseFilter = Control.MouseFilterEnum.Stop }, 0, 0, 1088, 132);
        _bar.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(_bar, Lang.Text("编队站位"), 24, 12, 128, 41, 26, Gold);
        _hint = Text(_bar, "", 158, 14, 902, 39, 20, Muted);
        ActionButton(_bar, Lang.Text("上一只"), 24, 63, 110, 48, () => Cycle(-1)).Disabled = _actors.Length < 2;
        _name = Text(_bar, "", 140, 63, 254, 48, 22, Gold);
        _name.HorizontalAlignment = HorizontalAlignment.Center;
        ActionButton(_bar, Lang.Text("下一只"), 400, 63, 110, 48, () => Cycle(1)).Disabled = _actors.Length < 2;
        ActionButton(_bar, Lang.Text("更换外观"), 532, 63, 130, 48, ChangeSkin);
        _reset = ActionButton(_bar, Lang.Text("单只复位"), 674, 63, 130, 48, () => Reset(false));
        ActionButton(_bar, Lang.Text("全部复位"), 816, 63, 130, 48, () => Reset(true));
        ActionButton(_bar, Lang.Text("完成"), 958, 63, 106, 48, ClosePanel, true);
        _surface.Resized += Layout;
        _surface.GuiInput += OnInput;
        _surface.Draw += DrawSelection;
    }

    private void Layout() => Center(_bar, _surface.Size, .965f);

    private void Cycle(int direction) =>
        Select(_actors[(Array.IndexOf(_actors, _selected) + direction + _actors.Length) % _actors.Length]);

    private void Select(NCreature node)
    {
        _selected = node;
        int index = Array.IndexOf(_actors, node);
        _name.Text = $"{index + 1}/{_actors.Length}  {SelectionUi.NameOf(node.Entity.Monster!)}";
        bool crab = BattleRules.CrabController(_room, node) != null;
        _reset.Disabled = !crab && BattleRules.SceneControlsPosition(node.Entity);
        _reset.Text = crab ? Lang.Text("整只复位") : Lang.Text("单只复位");
        _hint.Text = _reset.Disabled
            ? Lang.Text("该部位由场景控制，无法单独移动。可切换到其他怪物。")
            : crab ? Lang.Text("拖动任一只钳子，整只帝王蟹和两处点击区域一起移动。")
            : PlaceOf(node).Seat == null
                ? Lang.Text("左键拖动，右键更换外观。召唤物的站位仅在本次战斗生效。")
                : Lang.Text("左键拖动，右键更换外观。重叠时可切换目标，重新挑战保留站位。");
        SyncOutline();
    }

    // The edit layer is a different canvas. Use the actual hitbox and each
    // creature's parent transform, including zoom and the skin's own offsets.
    private Rect2 Bounds(NCreature body) =>
        (_surface.GetGlobalTransformWithCanvas().AffineInverse() * body.Hitbox.GetGlobalTransformWithCanvas())
        * new Rect2(Vector2.Zero, body.Hitbox.Size);

    private void SyncOutline()
    {
        var rect = Bounds(_selected).Grow(5);
        if (_outline == rect) return;
        _outline = rect;
        _surface.QueueRedraw();
    }

    private void DrawSelection()
    {
        if (!_outline.HasArea()) return;
        _surface.DrawRect(_outline, new Color("efc85110"));
        _surface.DrawRect(_outline, new Color("efc851bd"), false, 2);
    }

    private NCreature? Hit(Vector2 at)
    {
        if (Bounds(_selected).HasPoint(at)) return _selected;
        for (int i = _actors.Length - 1; i >= 0; --i)
            if (Bounds(_actors[i]).HasPoint(at)) return _actors[i];
        return null;
    }

    private Vector2 LocalPoint(NCreature body, Vector2 at) =>
        body.GetParent<CanvasItem>().GetGlobalTransformWithCanvas().AffineInverse()
        * (_surface.GetGlobalTransformWithCanvas() * at);

    private void OnInput(InputEvent input)
    {
        if (!IsPanel(_surface) || !Arena.Ready || GameBlocked || NCombatRoom.Instance != _room) return;
        if (input is InputEventMouseMotion motion)
        {
            if (_drag == null || (motion.ButtonMask & MouseButtonMask.Left) == 0)
            {
                _drag = null;
                return;
            }
            if (!_changed && motion.Position.DistanceSquaredTo(_origin) < 9) return;
            if (!VisibleEnemy(_drag)) return;
            var mouse = motion.Position.Clamp(Vector2.One * 8, _surface.Size - Vector2.One * 8);
            var point = LocalPoint(_drag, mouse) - _anchor;
            if (!point.IsFinite()) return;
            var place = PlaceOf(_drag);
            if (_dragRig is { } rig)
            {
                if (!GodotObject.IsInstanceValid(rig)) return;
                foreach (var claw in _dragClaws)
                    if (claw != _drag && !VisibleEnemy(claw)) return;
                var offset = point - place.Home;
                PlaceCrab(rig, _dragClaws, offset);
                if (place.Seat is { } key) _plan.CrabOffsets[key.Pick] = offset;
                _changed = true;
                SyncOutline();
                return;
            }
            _drag.Position = point;
            place.Pinned = point;
            if (place.Seat is { } seat) _plan.Positions[seat] = point;
            _changed = true;
            SyncOutline();
            return;
        }
        if (input is not InputEventMouseButton click ||
            click.ButtonIndex is not (MouseButton.Left or MouseButton.Right) || !ActorsLive()) return;
        _surface.AcceptEvent();
        if (!click.Pressed)
        {
            if (click.ButtonIndex == MouseButton.Left)
            {
                if (_changed) _room.UpdateCreatureNavigation();
                _drag = null;
                _changed = false;
            }
            else
            {
                var pressed = _right;
                _right = null;
                if (pressed != null && Hit(click.Position) == pressed &&
                    click.Position.DistanceSquaredTo(_origin) <= 144) ChangeSkin();
            }
            return;
        }
        if (_drag != null || _right != null || Hit(click.Position) is not { } node) return;
        Select(node);
        _origin = click.Position;
        if (click.ButtonIndex == MouseButton.Right) _right = node;
        else if (!_reset.Disabled)
        {
            _drag = node;
            _dragRig = BattleRules.CrabController(_room, node);
            _dragClaws = _dragRig == null ? [] :
                _actors.Where(n => BattleRules.CrabController(_room, n) == _dragRig).ToArray();
            _anchor = LocalPoint(node, click.Position) - node.Position;
        }
    }

    private void ChangeSkin()
    {
        var body = _selected;
        ClosePanel();
        Callable.From(() =>
        {
            if (Arena.Ready && !Blocked && NCombatRoom.Instance == _room && Live(body))
                SkinBridge.Open(body);
        }).CallDeferred();
    }

    private void Reset(bool all)
    {
        if (!ActorsLive()) return;
        if (all) _plan.Positions.Clear();
        if (all) _plan.CrabOffsets.Clear();
        foreach (var group in _actors.GroupBy(n => BattleRules.CrabController(_room, n)))
        {
            if (group.Key is not { } rig || (!all && !group.Contains(_selected))) continue;
            if (PlaceOf(group.First()).Seat is { } seat) _plan.CrabOffsets.Remove(seat.Pick);
            PlaceCrab(rig, group.ToArray(), Vector2.Zero);
        }
        foreach (var body in _actors)
        {
            if (!all && body != _selected || !Places.TryGetValue(body, out var place)) continue;
            if (place.Seat is { } seat) _plan.Positions.Remove(seat);
            if (place.Pinned == null) continue;
            place.Pinned = null;
            body.Position = place.Home;
        }
        _room.UpdateCreatureNavigation();
        SyncOutline();
    }
}
