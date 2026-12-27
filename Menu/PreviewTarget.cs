using System;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Combat;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static partial class Behaviors
{
    internal static int NextTargetIndex(int total, int current, int direction, Func<int, bool> live)
    {
        for (int n = 1; n <= total; n++)
        {
            int index = (current + direction * n + total) % total;
            if (live(index)) return index;
        }
        return -1;
    }

    internal static bool PickPreviewTarget(InputEvent input) =>
        input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } &&
        _preview != null && !Presentation.Hidden && Arena.Ready && !GameBlocked && _preview.PickTarget();

    private sealed partial class PreviewPlayer
    {
        // Index the live bodies in display order. Two copies of a monster have
        // the same model ID but can have different skins and hitbox offsets.
        private NCreature[] _foes = [];
        private int _foe;
        private Panel? _targets;
        private Label? _targetLabel;
        private Polygon2D? _pointer;
        private ulong _pointerUntil;

        private void InitTargets()
        {
            _foes = _actors.Where(a => a.Entity.IsEnemy).ToArray();
            _foe = Math.Max(0, Array.FindIndex(_foes, n => n.Entity.Monster?.Id == Arena.Opponent?.Id));
            if (_foes.Length < 2) return;
            _targets = Place(_bar, new Panel { MouseFilter = Control.MouseFilterEnum.Stop },
                (Width - 484) / 2, -61, 484, 56);
            _targets.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
            _targets.TooltipText = Lang.Text("左键点怪物指定受击目标。重叠时用箭头切换，不会造成伤害。");
            Arrow(8, 6, -1, () => CycleTarget(-1), _targets).TooltipText = Lang.Text("上一只");
            Arrow(433, 6, 1, () => CycleTarget(1), _targets).TooltipText = Lang.Text("下一只");
            _targetLabel = Text(_targets, "", 56, 3, 372, 50, 21, Gold);
            _targetLabel.HorizontalAlignment = HorizontalAlignment.Center;
            _pointer = new Polygon2D
            {
                Polygon = [new(-12, -15), new(12, -15), new(0, 0)], Color = Gold, Visible = false
            };
            Surface.AddChild(_pointer);
        }

        private NCreature? Opponent()
        {
            if (Actor.Entity.IsEnemy)
                return _actors.FirstOrDefault(n => Live(n) && n.Entity == Arena.Player?.Creature);
            return _foe >= 0 && _foe < _foes.Length && Live(_foes[_foe]) ? _foes[_foe] : null;
        }

        private void UpdateTargetLabel()
        {
            if (_targets == null) return;
            _pointer!.Visible = false;
            _targets.Visible = !Actor.Entity.IsEnemy && _foe >= 0;
            if (!_targets.Visible || !Live(_foes[_foe])) return;
            string name = _foes[_foe].Entity.Monster is { } model ? SelectionUi.NameOf(model) : Lang.Text("怪物");
            _targetLabel!.Text = Lang.Fmt($"受击目标  {_foe + 1}/{_foes.Length}  {name}");
        }

        private void SelectTarget(int index)
        {
            _foe = index;
            UpdateTargetLabel();
            if (_track != null) _effects.Retarget(Opponent());
            if (_targets is { Visible: true }) _pointerUntil = Time.GetTicksMsec() + 850;
        }

        private void CycleTarget(int direction)
        {
            SelectTarget(NextTargetIndex(_foes.Length, _foe, direction, index => Live(_foes[index])));
        }

        private Rect2 Bounds(NCreature body)
        {
            if (!GodotObject.IsInstanceValid(body.Hitbox)) return default;
            var local = Surface.GetGlobalTransformWithCanvas().AffineInverse() * body.Hitbox.GetGlobalTransformWithCanvas();
            return local * new Rect2(Vector2.Zero, body.Hitbox.Size);
        }

        internal bool PickTarget()
        {
            if (_targets is not { Visible: true } || !Surface.IsVisibleInTree() ||
                Surface.GetViewport().GuiGetHoveredControl() != Surface || PointerOverTip()) return false;
            var mouse = Surface.GetLocalMousePosition();
            // A tentacle or a small ally can sit inside a boss-sized hitbox.
            int best = -1;
            float area = float.PositiveInfinity;
            for (int i = 0; i < _foes.Length; i++)
            {
                if (!Live(_foes[i])) continue;
                var rect = Bounds(_foes[i]);
                if (rect.HasPoint(mouse) && rect.Area < area) { best = i; area = rect.Area; }
            }
            if (best < 0) return false;
            SelectTarget(best);
            return true;
        }

        private void TickTarget()
        {
            if (_targets == null || _foe < 0) return;
            if (!Live(_foes[_foe])) CycleTarget(1);
            if (_foe < 0) return;
            if (Presentation.Hidden || !_targets.Visible || Time.GetTicksMsec() >= _pointerUntil)
            {
                if (_pointer!.Visible) _pointer.Hide();
                return;
            }
            var rect = Bounds(_foes[_foe]);
            _pointer!.Visible = rect.HasArea();
            _pointer.Position = new Vector2(rect.GetCenter().X, Math.Max(20, rect.Position.Y - 4));
        }
    }
}
