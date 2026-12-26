using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Orbs;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Nodes.Vfx.Ui;
using MegaCrit.Sts2.Core.Nodes.Vfx.Utilities;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

// Apply the view to the same combat scene the encounter positions and shakes.
// Neither the global canvas nor the player's hand is part of this transform.
[HarmonyPatch]
internal static class StageView
{
    [Flags]
    private enum Part { Damage = 1, Intent = 2, Health = 4, Powers = 8, Particles = 16 }
    private readonly record struct MaskState(uint Layer, Control.MouseBehaviorRecursiveEnum? Mouse);
    private static readonly Dictionary<CanvasItem, MaskState> Masked = new();
    private static bool _creatureUiChanged;
    private static int _maskedCreatureCount;
    private static Part _hidden;
    internal static int HiddenParts { get => (int)_hidden; set => SetHidden((Part)(value & 31)); }
    private static SceneTree? _tree;
    private static NCombatRoom? _room;
    private static bool _free;
    private static MouseButton _drag;
    private static float _zoom = 1;
    private static Vector2 _offset, _last;
    internal static bool IntentsVisible => !_hidden.HasFlag(Part.Intent);

    internal static void Open()
    {
        if (!Arena.Ready || Blocked || Arena.Editing || NCombatRoom.Instance is not { } room) return;
        Bind(room);
        var shade = new ColorRect { Color = new Color("0208116a"), MouseFilter = Control.MouseFilterEnum.Stop,
            MouseForcePassScrollEvents = false };
        var panel = Place(shade, new Panel { MouseForcePassScrollEvents = false }, 0, 0, 574, 576);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(panel, Lang.Text("镜头与特效"), 32, 20, 370, 54, 32, Gold);
        ActionButton(panel, Lang.Text("返回"), 422, 24, 120, 48, ClosePanel);
        Button camera = null!;
        camera = ActionButton(panel, "", 30, 87, 334, 56, () =>
        {
            _free = !_free;
            if (!_free) Recenter();
            UpdateCamera();
        });
        void UpdateCamera() => ArenaStyle.TickBox(camera, Lang.Fmt($"自由镜头  {_zoom:P0}"), _free);
        UpdateCamera();
        camera.TooltipText = Lang.Text("开启后返回战斗，用滚轮在指针处缩放至 45% 至 400%，按住中键拖动。");
        ActionButton(panel, Lang.Text("镜头回正"), 380, 88, 162, 53, () => { Recenter(); UpdateCamera(); });
        Text(panel, Lang.Text("滚轮缩放，中键拖动或左键拖动空白处。"), 36, 149, 517, 33, 19, Cream);
        Text(panel, Lang.Text("双击中键回正，战斗中按 Esc 退出自由镜头。"), 36, 180, 517, 33, 19, Muted);
        Text(panel, Lang.Text("显示内容"), 35, 225, 200, 43, 24, Gold);
        var options = new Dictionary<Part, (Button Button, string Label)>();
        Option(Part.Damage, Lang.Text("伤害数字"), 30, 276);
        Option(Part.Intent, Lang.Text("行动意图"), 291, 276);
        Option(Part.Health, Lang.Text("生命条"), 30, 337);
        Option(Part.Powers, Lang.Text("状态图标"), 291, 337);
        Option(Part.Particles, Lang.Text("战斗粒子"), 30, 398);
        ActionButton(panel, Lang.Text("全部显示"), 304, 401, 231, 49, () => { SetHidden(0); TrainingPreferences.Changed(); Render(); });
        Text(panel, Lang.Text("仅改变显示效果，伤害、状态和行动照常结算。"), 36, 471, 513, 35, 18, Muted);
        Text(panel, Lang.Text("隐藏意图后，可从工具栏的「怪物调整」进入。"), 36, 506, 513, 35, 18, Muted);
        Render();
        shade.Resized += () => Center(panel, shade.Size);
        shade.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) ClosePanel();
        };
        OpenPanel(shade);
        Center(panel, shade.Size);

        void Option(Part part, string label, int x, int y)
        {
            var button = ActionButton(panel, "", x, y, 252, 56, () => { SetHidden(_hidden ^ part); TrainingPreferences.Changed(); Render(); });
            button.TooltipText = part switch
            {
                Part.Damage => Lang.Text("控制受伤时跳出的数字，不影响治疗数字。"),
                Part.Particles => Lang.Text("显示或隐藏战场上的粒子，不改变角色动画和命中效果的结算。"),
                Part.Intent => Lang.Text("隐藏意图后，仍可从工具栏调整怪物。"),
                Part.Health => Lang.Text("控制战斗单位的原版生命条，保留顶栏生命显示。"),
                _ => Lang.Text("控制单位身边的状态图标，已有增益和减益仍会生效。")
            };
            options.Add(part, (button, label));
        }

        void Render()
        {
            foreach (var (part, option) in options)
                ArenaStyle.TickBox(option.Button, option.Label, (_hidden & part) == 0);
        }
    }

    internal static float ZoomAfter(float current, float steps) =>
        Math.Clamp(current * MathF.Pow(1.12f, steps), .45f, 4f);

    internal static Vector2 ZoomOffset(Vector2 anchor, Vector2 pivot, float ratio) =>
        (anchor - pivot) * (1 - ratio);

    internal static bool Handle(InputEvent input)
    {
        if (!_free) return false;
        if (input is InputEventMouseButton { Pressed: false } release && _drag != 0 && release.ButtonIndex == _drag)
        {
            _drag = 0;
            return true;
        }
        if (!Arena.Ready || Arena.Editing || GameBlocked || Modal && !Behaviors.Previewing ||
            NCombatRoom.Instance is not { } room || room != _room || room.Ui.Hand.InCardPlay ||
            room.Ui.Hand.IsInCardSelection || NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection == true)
        {
            _drag = 0;
            return false;
        }
        if (!Behaviors.Previewing && input is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            _free = false;
            Recenter();
            return true;
        }
        if (input is not InputEventMouse mouse) return false;
        var scene = room.SceneContainer;
        var parent = scene.GetParent() as CanvasItem;
        var point = parent == null ? mouse.Position : parent.GetGlobalTransformWithCanvas().AffineInverse() * mouse.Position;
        if (_drag != 0 && input is InputEventMouseMotion)
        {
            if (!Input.IsMouseButtonPressed(_drag)) { _drag = 0; return false; }
            Move(scene, point - _last);
            _last = point;
            return true;
        }
        if (input is not InputEventMouseButton { Pressed: true } click) return false;
        var hovered = scene.GetViewport().GuiGetHoveredControl();
        bool shield = hovered != null && (hovered.Name == "TrainingPreview" || hovered.Name == "TrainingInputGuard");
        if (hovered != null && !shield && (Hud.IsAncestorOf(hovered) || Root.IsAncestorOf(hovered) ||
            room.Ui.IsAncestorOf(hovered) || NRun.Instance?.GlobalUi?.IsAncestorOf(hovered) == true))
            return false;
        switch (click.ButtonIndex)
        {
            case MouseButton.WheelUp:
            case MouseButton.WheelDown:
                float factor = click.Factor > 0 ? click.Factor : 1f;
                float next = ZoomAfter(_zoom, click.ButtonIndex == MouseButton.WheelUp ? factor : -factor);
                Move(scene, ZoomOffset(point, scene.Position + scene.PivotOffset, next / _zoom));
                scene.Scale *= next / _zoom;
                _zoom = next;
                return true;
            case MouseButton.Middle when click.DoubleClick:
                Recenter();
                return true;
            case MouseButton.Middle:
            case MouseButton.Left when shield || hovered == null || hovered == scene || hovered == room:
                _drag = click.ButtonIndex;
                _last = point;
                return true;
            default: return false;
        }
    }

    private static void Move(Control scene, Vector2 delta)
    {
        var limit = scene.GetViewportRect().Size * 3;
        var offset = (_offset + delta).Clamp(-limit, limit);
        Shift(scene, offset - _offset);
        _offset = offset;
    }

    private static void Shift(Control scene, Vector2 delta)
    {
        // NScreenShake writes the position every frame, even with zero shake.
        // Move its resting point by the same delta, never baking the shake into it.
        if (NGame.Instance?.GetNodeOrNull<NScreenShake>("ScreenShake") is { } shake && shake.ShakeTarget == scene)
        {
            var origin = NScreenShake.PropertyName._originalTargetPosition;
            shake.Set(origin, shake.Get(origin).AsVector2() + delta);
        }
        scene.Position += delta;
    }

    // The encounter lays out allies and enemies against the unzoomed room.
    [HarmonyPrefix, HarmonyPatch(typeof(NCombatRoom), "AdjustCreatureScaleForAspectRatio")]
    private static void BeforeLayout(NCombatRoom __instance, out bool __state)
    {
        __state = _free && Arena.Active && __instance == _room;
        if (!__state) return;
        __instance.SceneContainer.Position -= _offset;
        __instance.SceneContainer.Scale /= _zoom;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCombatRoom), "AdjustCreatureScaleForAspectRatio")]
    private static void AfterLayout(NCombatRoom __instance, bool __state)
    {
        if (!__state) return;
        __instance.SceneContainer.Position += _offset;
        __instance.SceneContainer.Scale *= _zoom;
    }

    private static void Recenter()
    {
        _drag = 0;
        if (GodotObject.IsInstanceValid(_room) && _room!.SceneContainer is { } scene &&
            GodotObject.IsInstanceValid(scene) && (_zoom != 1 || _offset != Vector2.Zero))
        {
            Shift(scene, -_offset);
            scene.Scale /= _zoom;
        }
        _offset = Vector2.Zero;
        _zoom = 1;
    }

    // Visibility layers leave the game's own Visible flag, tweens, processing
    // and node lifetime untouched. Restore the exact layers a skin supplied.
    private static void Mask(CanvasItem? node)
    {
        if (node == null || !GodotObject.IsInstanceValid(node) || node.IsQueuedForDeletion()) return;
        if (Masked.ContainsKey(node)) return;
        var control = node as Control;
        Masked.Add(node, new MaskState(node.VisibilityLayer, control?.MouseBehaviorRecursive));
        node.VisibilityLayer = 0;
        if (control != null) control.MouseBehaviorRecursive = Control.MouseBehaviorRecursiveEnum.Disabled;
    }

    private static void Unmask(CanvasItem node, MaskState state)
    {
        if (!GodotObject.IsInstanceValid(node)) return;
        if (node.VisibilityLayer == 0) node.VisibilityLayer = state.Layer;
        if (state.Mouse is { } mouse && node is Control control &&
            control.MouseBehaviorRecursive == Control.MouseBehaviorRecursiveEnum.Disabled)
            control.MouseBehaviorRecursive = mouse;
    }

    private static void Restore()
    {
        foreach (var (node, state) in Masked) Unmask(node, state);
        Masked.Clear();
    }

    private static void SetHidden(Part value)
    {
        Restore();
        _hidden = value;
        if (!GodotObject.IsInstanceValid(_room)) return;
        if (Presentation.Hidden)
        {
            // Banners and overlays can belong to NGame or their own canvas,
            // outside both the combat room and the top bar. Scan once on entry,
            // then use NodeAdded for new effects until the recording ends.
            var game = NGame.Instance;
            var run = NRun.Instance;
            Mask(_room!.Ui);
            Mask(run?.GlobalUi);
            Mask(game?.HoverTipsContainer as CanvasItem);
            Mask(game?.RemoteCursorContainer);
            Mask(game?.ReactionWheel);
            Mask(game?.ReactionContainer);
            Scan(_room.GetTree().Root);
        }
        else if ((_hidden & (Part.Damage | Part.Particles)) != 0) Scan(_room!);
        MaskCreatures(_room!);
    }

    // Restore and reapply the existing view choices on both edges. Recording
    // never changes which effects the player selected in the camera menu.
    internal static void RefreshPresentation(NCombatRoom? room)
    {
        if (room != null && _room != room) Bind(room);
        else SetHidden(_hidden);
    }

    private static void Scan(Node node)
    {
        OnAdded(node);
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++) Scan(node.GetChild(i));
    }

    private static void OnAdded(Node node)
    {
        // A skin can replace a bar without replacing its creature.
        if (node is Control) _creatureUiChanged = true;
        // Resolve these in the native manager's own scene. BaseLib also
        // appends the model hash to the same modded warning label.
        if (Presentation.Hidden && node is NDebugInfoLabelManager debug)
        {
            Mask(debug.GetNodeOrNull<Control>("%ReleaseInfo"));
            Mask(debug.GetNodeOrNull<Control>("%DebugSeed"));
            Mask(debug.GetNodeOrNull<Control>("%ModdedWarning"));
            Mask(debug.GetNodeOrNull<Control>("%ModWarningContainer"));
            return;
        }
        if (node is not CanvasItem item) return;
        if (Presentation.Hidden)
        {
            if (item is NDamageNumVfx or NHealNumVfx or NDamageBlockedVfx or NStunnedVfx or
                NPowerAppliedVfx or NPowerRemovedVfx or NFullscreenTextVfx or NSpeechBubbleVfx or
                NThoughtBubbleVfx or NCombatStartBanner or NEnemyTurnBanner or NPlayerTurnBanner or
                NLowHpBorderVfx or NSelectionReticle or NHoverTipSet or NHoverTipCardContainer ||
                // Only recognize the metrics windows. Hiding an entire unknown
                // mod canvas could also hide custom skins and backgrounds.
                item is PanelContainer && item.GetType().FullName is
                    "STS2RitsuMetrics.Ui.DashboardWindow" or "STS2RitsuMetrics.Ui.DashboardTooltipCard")
            {
                Mask(item);
                return;
            }
            if (item is NOrb) Mask(item.GetNodeOrNull<Control>("%LabelContainer"));
        }
        if (!(item is NDamageNumVfx && (_hidden & Part.Damage) != 0 ||
              item is GpuParticles2D or CpuParticles2D && (_hidden & Part.Particles) != 0)) return;
        if (GodotObject.IsInstanceValid(_room) && _room!.IsAncestorOf(item) && !_room.Ui.IsAncestorOf(item))
            Mask(item);
    }

    private static void OnRemoved(Node node)
    {
        if (node is CanvasItem item && Masked.Remove(item, out var state))
        {
            _creatureUiChanged = true;
            Unmask(item, state);
        }
    }

    private static void MaskCreatures(NCombatRoom room)
    {
        _creatureUiChanged = false;
        _maskedCreatureCount = 0;
        if (!Presentation.Hidden && (_hidden & (Part.Health | Part.Powers | Part.Intent)) == 0) return;
        foreach (var creature in room.CreatureNodes)
        {
            ++_maskedCreatureCount;
            if (!GodotObject.IsInstanceValid(creature)) continue;
            if (!creature.IsNodeReady()) { _creatureUiChanged = true; continue; }
            if (Presentation.Hidden || (_hidden & Part.Intent) != 0) Mask(creature.IntentContainer);
            if (Presentation.Hidden)
            {
                Mask(creature.GetNodeOrNull<Control>("%HealthBar"));
                continue;
            }
            if ((_hidden & (Part.Powers | Part.Health)) == 0) continue;
            var state = creature.GetNodeOrNull<Control>("%HealthBar");
            if ((_hidden & Part.Health) != 0)
            {
                Mask(state?.GetNodeOrNull<Control>("%HealthBar"));
                Mask(state?.GetNodeOrNull<Control>("%HpBarHitbox"));
            }
            if ((_hidden & Part.Powers) != 0) Mask(state?.GetNodeOrNull<Control>("%PowerContainer"));
        }
    }

    internal static void Tick()
    {
        if ((_hidden == 0 && !Presentation.Hidden) || !Arena.Ready || NCombatRoom.Instance is not { } room) return;
        if (_room != room) Bind(room);
        else if ((Presentation.Hidden || (_hidden & (Part.Health | Part.Powers | Part.Intent)) != 0) &&
                 (_creatureUiChanged || room.CreatureNodes is not IReadOnlyCollection<NCreature> nodes ||
                  nodes.Count != _maskedCreatureCount))
            MaskCreatures(room);
    }

    private static void Bind(NCombatRoom room)
    {
        if (_room == room) return;
        ReleaseRoom();
        _room = room;
        _tree = room.GetTree();
        _tree.NodeAdded += OnAdded;
        _tree.NodeRemoved += OnRemoved;
        SetHidden(_hidden);
    }

    internal static void ReleaseRoom()
    {
        if (_tree != null)
        {
            _tree.NodeAdded -= OnAdded;
            _tree.NodeRemoved -= OnRemoved;
        }
        _tree = null;
        _free = false;
        Recenter();
        Restore();
        _room = null;
    }

    internal static void Detach()
    {
        ReleaseRoom();
        _hidden = 0;
    }
}
