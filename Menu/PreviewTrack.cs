using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace TrainingGround;

// Relative frame durations from SpriteFrames can differ even at a fixed FPS.
internal sealed class FrameSchedule
{
    private readonly double[] _edges;
    internal double Duration => _edges[^1];
    internal FrameSchedule(double[] durations)
    {
        if (durations.Length == 0) throw new ArgumentException(Lang.Text("没有可用帧"));
        _edges = new double[durations.Length + 1];
        for (int i = 0; i < durations.Length; i++)
        {
            if (!double.IsFinite(durations[i]) || durations[i] <= 0)
                throw new ArgumentException(Lang.Text("帧时长无效"));
            _edges[i + 1] = _edges[i] + durations[i];
        }
    }

    internal int Index(double time)
    {
        int index = Array.BinarySearch(_edges, time);
        return Math.Clamp(index < 0 ? ~index - 1 : index, 0, _edges.Length - 2);
    }

    internal float Progress(int i, double time) =>
        (float)Math.Clamp((time - _edges[i]) / (_edges[i+1] - _edges[i]), 0, 1);

    internal double Step(double time, int direction) =>
        _edges[Math.Clamp(Index(time) + Math.Sign(direction), 0, _edges.Length - 1)];
}

internal static partial class Behaviors
{
    private abstract class PreviewTrack(NCreature actor, string clip) : IDisposable
    {
        internal PreviewClock Clock { get; private protected set; } = null!;
        internal string Clip => clip;
        internal virtual PreviewTiming? Timing => null;
        protected NCreature Actor => actor;
        internal abstract void Start();
        internal abstract bool Sample();
        internal virtual void Step(int direction) => Clock.Step(direction);
        public abstract void Dispose();

        // Opt in only for tracks whose native clock is frozen or whose copy
        // owns its texture. Custom renderers can require a redraw on every tick.
        private double _sampled = double.NaN;
        protected bool NeedsPose()
        {
            if (!Clock.Playing && _sampled == Clock.Position) return false;
            _sampled = Clock.Position;
            return true;
        }
    }

    private sealed class SpineTrack(NCreature actor, string clip, MegaSprite sprite) : PreviewTrack(actor, clip)
    {
        private MegaAnimationState? _state;
        private string? _idle;
        private float _position, _speed = 1f;
        private bool _ownsTrack;

        internal override void Start()
        {
            var state = sprite.TryGetAnimationState();
            if (state == null || state.GetQueuedAnimationNames().Count != 1 || !sprite.HasAnimation(Clip))
                throw new InvalidOperationException(Lang.Text("当前动作尚未结束"));
            using (var idle = state.GetCurrent(0))
            {
                if (idle == null || !idle.IsLoop()) throw new InvalidOperationException(Lang.Text("请等到模型待机"));
                _idle = idle.GetAnimationName();
                _position = idle.GetTrackTime() % Math.Max(.001f, idle.GetAnimationEnd());
                // Native idle tracks can have a small randomized speed offset.
                if (idle.BoundObject.HasMethod("get_time_scale"))
                {
                    using var speed = idle.BoundObject.Call("get_time_scale");
                    if (speed.VariantType == Variant.Type.Float) _speed = speed.AsSingle();
                }
            }
            if (PosePrefix(_idle) != PosePrefix(Clip) || !sprite.HasAnimation(_idle))
                throw new InvalidOperationException(Lang.Text("无法恢复原待机动作"));
            _state = state;
            state.SetAnimation(Clip, false);
            _ownsTrack = true;
            using var track = state.GetCurrent(0);
            if (track == null || track.GetAnimationName() != Clip) throw new InvalidOperationException(Lang.Text("动作已切换"));
            Clock = new PreviewClock(track.GetAnimationEnd());
            // Freeze just this entry. Normal Spine processing applies the requested
            // track time to the skeleton, including attachments and deformations.
            track.SetMixDuration(0);
            track.SetTimeScale(0);
            track.SetTrackTime(0);
        }

        private bool Attached => _ownsTrack && GodotObject.IsInstanceValid(Actor) &&
            GodotObject.IsInstanceValid(sprite.BoundObject) && sprite.BoundObject is Node node &&
            !node.IsQueuedForDeletion() && Actor.Visuals?.IsAncestorOf(node) == true &&
            _state != null && GodotObject.IsInstanceValid(_state.BoundObject);

        internal override bool Sample()
        {
            if (!Attached) return false;
            using var track = _state!.GetCurrent(0);
            if (track == null || track.IsLoop() || track.GetAnimationName() != Clip) return false;
            if (!NeedsPose()) return true;
            // Keep the terminal pose just inside the clip. Reaching its exact end
            // emits completion to the creature's real state machine.
            track.SetTrackTime(Math.Min((float)Clock.Position, MathF.BitDecrement((float)Clock.Duration)));
            return true;
        }

        public override void Dispose()
        {
            if (!Attached || _idle == null) return;
            _ownsTrack = false;
            using (var active = _state!.GetCurrent(0))
            {
                if (active == null || active.IsLoop() || active.GetAnimationName() != Clip) return;
                active.SetTimeScale(1);
            }
            // A real queued transition should take precedence over the old idle.
            if (_state.GetQueuedAnimationNames().Count != 1 || !sprite.HasAnimation(_idle)) return;
            _state.SetAnimation(_idle, true);
            using var restored = _state.GetCurrent(0);
            if (restored == null || restored.GetAnimationName() != _idle) return;
            restored.SetMixDuration(0);
            restored.SetTimeScale(_speed);
            restored.SetTrackTime(_position);
        }
    }

    // Never set a death, unknown action or pose override on a live model.
    // A fresh rendering node has no actor script, animation events or listeners.
    // Its source continues to idle and may be restored even after a failed seek.
    private abstract class CopyTrack(NCreature actor, string clip, Node2D source) : PreviewTrack(actor, clip)
    {
        private Node2D? _copy;
        private uint _layer;
        protected abstract Node2D CreateCopy();
        protected abstract void Prepare(Node2D copy);
        protected abstract bool DrawFrame(Node2D copy);

        private bool Attached => Live(Actor) && GodotObject.IsInstanceValid(source) &&
            !source.IsQueuedForDeletion() && source.IsVisibleInTree() && Actor.Visuals?.IsAncestorOf(source) == true;

        internal override void Start()
        {
            if (!Attached || !PreviewVisible(source)) throw new InvalidOperationException(Lang.Text("外观已切换"));
            _layer = source.VisibilityLayer;
            _copy = CreateCopy();
            _copy.Name = "FloorZeroPreview";
            _copy.Hide();
            _copy.VisibilityLayer = _layer;
            _copy.ZIndex = source.ZIndex;
            _copy.ZAsRelative = source.ZAsRelative;
            _copy.ShowBehindParent = source.ShowBehindParent;
            _copy.TextureFilter = source.TextureFilter;
            _copy.Material = source.Material;
            _copy.UseParentMaterial = source.UseParentMaterial;
            source.AddSibling(_copy);
            Prepare(_copy);
            if (!Sample()) throw new InvalidOperationException(Lang.Text("无法采样预览动作"));
            source.VisibilityLayer = 0;
            _copy.Show();
        }

        internal override bool Sample()
        {
            if (!Attached || !GodotObject.IsInstanceValid(_copy) || _copy!.IsQueuedForDeletion() ||
                _copy.GetParent() != source.GetParent()) return false;
            _copy.Transform = source.Transform;
            _copy.Modulate = source.Modulate;
            _copy.SelfModulate = source.SelfModulate;
            return DrawFrame(_copy);
        }

        public override void Dispose()
        {
            if (_layer != 0 && GodotObject.IsInstanceValid(source) && source.VisibilityLayer == 0)
                source.VisibilityLayer = _layer;
            _layer = 0;
            if (GodotObject.IsInstanceValid(_copy) && !_copy!.IsQueuedForDeletion())
            {
                _copy.Hide();
                _copy.QueueFree();
            }
            _copy = null;
        }
    }

    private sealed class SpineCopyTrack(NCreature actor, string[] parts, MegaSprite sprite,
        MegaSkeletonDataResource data, double[] lengths) : CopyTrack(actor, parts[0], (Node2D)sprite.BoundObject)
    {
        private MegaAnimationState _state = null!;
        private int _part = -1;
        private MegaAnimationState? _sourceState;

        protected override Node2D CreateCopy()
        {
            _sourceState = sprite.TryGetAnimationState();
            if (sprite.GetSkeleton()?.GetData().BoundObject != data.BoundObject ||
                PoseChanged(_sourceState?.GetCurrentAnimationName(), Clip))
                throw new InvalidOperationException(Lang.Text("外观或姿态已切换"));
            using var native = ClassDB.Instantiate("SpineSprite");
            return native.AsGodotObject() as Node2D ?? throw new InvalidOperationException(Lang.Text("无法创建预览骨架"));
        }

        protected override void Prepare(Node2D copy)
        {
            var display = new MegaSprite(copy);
            display.SetSkeletonDataRes(data);
            if (sprite.GetNormalMaterial() is { } material) display.SetNormalMaterial(material);
            var original = sprite.GetSkeleton()!;
            var skeleton = display.GetSkeleton() ?? throw new InvalidOperationException(Lang.Text("预览骨架尚未就绪"));
            using var skin = original.BoundObject.Call("get_skin");
            if (skin.AsGodotObject() != null)
            {
                skeleton.BoundObject.Call("set_skin", skin).Dispose();
                skeleton.SetSlotsToSetupPose();
            }
            _state = display.GetAnimationState();
            double total = 0;
            foreach (var seconds in lengths) total += seconds;
            Clock = new PreviewClock(total);
        }

        protected override bool DrawFrame(Node2D copy)
        {
            if (PoseChanged(_sourceState?.GetCurrentAnimationName(), Clip))
                return false;
            if (!NeedsPose()) return true;
            int part = 0;
            double time = Clock.Position;
            while (part + 1 < lengths.Length && time >= lengths[part]) time -= lengths[part++];
            bool changed = _part != part;
            if (changed)
            {
                // Select only the sample track on this private copy. Live-skin
                // hooks on MegaAnimationState.SetAnimation may rewrite the pose.
                using var selected = _state.BoundObject.Call("set_animation", parts[part], false, 0);
                _part = part;
            }
            using var track = _state.GetCurrent(0);
            if (track == null || track.GetAnimationName() != parts[part]) return false;
            if (changed)
            {
                track.SetMixDuration(0);
                track.SetTimeScale(0);
            }
            track.SetTrackTime((float)Math.Clamp(time, 0, lengths[part]));
            return true;
        }
    }

    private sealed class SpriteTrack(NCreature actor, string[] parts, AnimatedSprite2D sprite)
        : CopyTrack(actor, parts[0], sprite)
    {
        private SpriteFrames _frames = null!;
        private FrameSchedule _schedule = null!;
        private readonly List<(string Id, int Index)> _order = [];
        protected override Node2D CreateCopy() => new Sprite2D
        {
            FlipH = sprite.FlipH, FlipV = sprite.FlipV, Centered = sprite.Centered, Offset = sprite.Offset
        };

        protected override void Prepare(Node2D copy)
        {
            _frames = sprite.SpriteFrames ?? throw new InvalidOperationException(Lang.Text("帧动画已切换"));
            var durations = new List<double>();
            foreach (string id in parts)
            {
                if (!Playable(_frames, id)) throw new InvalidOperationException(Lang.Text("帧动画已切换"));
                double fps = _frames.GetAnimationSpeed(id);
                int count = _frames.GetFrameCount(id);
                for (int i = 0; i < count; i++)
                {
                    _order.Add((id, i));
                    durations.Add(_frames.GetFrameDuration(id, i) / fps);
                }
            }
            _schedule = new FrameSchedule(durations.ToArray());
            Clock = new PreviewClock(_schedule.Duration);
        }

        protected override bool DrawFrame(Node2D copy)
        {
            if (sprite.SpriteFrames != _frames || PoseChanged(sprite.Animation.ToString(), Clip))
                return false;
            if (!NeedsPose()) return true;
            var (id, index) = _order[_schedule.Index(Clock.Position)];
            ((Sprite2D)copy).Texture = _frames.GetFrameTexture(id, index);
            return true;
        }

        internal override void Step(int direction) => Clock.Seek(_schedule.Step(Clock.Position, direction));
    }
}
