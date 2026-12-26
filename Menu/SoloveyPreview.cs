using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace TrainingGround;

internal static partial class Behaviors
{
    // Solovey draws the character's mesh in its own Node2D. The hidden
    // Ironclad body still exists, but does not have the skin's animation data.
    private sealed class SoloveyPreview
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        private readonly NCreature _actor;
        private readonly Node2D _node;
        private readonly FieldInfo _model;
        private readonly object _live;
        private readonly Action<string, double, bool> _sample;
        private readonly Action _restore;
        private readonly FieldInfo[] _busy;
        private readonly Dictionary<string, double> _lengths = new(StringComparer.Ordinal);

        private static readonly string[] Preferred =
        [
            "ATTACK1", "DAMAGE_A", "SKILL1", "PASSIVE1", "HYPER_SKILL1", "DAMAGE_DIE",
            "START", "ASTAND", "RUN", "ATTACK1_AIR", "DAMAGE_DOWN", "DAMAGE_STAND",
            "DAMAGE_B", "DAMAGE_STUN", "DAMAGE_AIR_UP", "DAMAGE_AIR_DOWN", "DAMAGE_LANDING"
        ];

        private SoloveyPreview(NCreature actor, Node2D node, FieldInfo field, object model)
        {
            _actor = actor;
            _node = node;
            _model = field;
            _live = model;
            var type = model.GetType();
            var host = node.GetType();
            _sample = type.GetMethod("Pose", Instance, [typeof(string), typeof(double), typeof(bool)])!
                .CreateDelegate<Action<string, double, bool>>(model);
            _restore = host.GetMethod("Pose", Instance, Type.EmptyTypes)!.CreateDelegate<Action>(node);
            _busy = new[] { "dying", "deathFinished", "introPlaying", "attacking", "hurting", "knockedDown", "powerPlaying" }
                .Select(name => host.GetField(name, Instance)).OfType<FieldInfo>().Where(f => f.FieldType == typeof(bool)).ToArray();

            // Enumerate the already-loaded model, respecting exclusions in the
            // skin's configuration. Its raw duration table includes disabled moves.
            var names = type.GetMethod("AnimationNames", Static, [typeof(string)])!.CreateDelegate<Func<string, string[]>>();
            var duration = type.GetMethod("Duration", Static, [typeof(string), typeof(string)])!
                .CreateDelegate<Func<string, string, float>>();
            foreach (var clip in names("combat"))
            {
                var seconds = duration("combat", clip);
                if (float.IsFinite(seconds) && seconds > 0) _lengths[clip] = seconds;
            }
        }

        internal static SoloveyPreview? Find(NCreature actor)
        {
            if (actor.Visuals?.GetNodeOrNull<Node2D>("SoloveyCombatIdle") is not { } node ||
                !node.IsVisibleInTree() || node.IsQueuedForDeletion()) return null;
            var t = node.GetType();
            if (t.FullName != "SoloveyIroncladSkin.SoloveyCombatIdle" ||
                !ReferenceEquals(t.GetField("Creature", Instance)?.GetValue(node), actor) ||
                t.GetField("live", Instance) is not { } field || field.GetValue(node) is not { } live) return null;
            return new SoloveyPreview(actor, node, field, live);
        }

        internal IEnumerable<string> Clips => Preferred.Where(_lengths.ContainsKey).Concat(_lengths.Keys.Except(Preferred));
        internal PreviewTrack Create(string clip) => new MeshTrack(this, clip);

        // The skin advances its presentation and mesh in the same clip seconds.
        // ATTACK1 winds up at .5, releases at 1 and flies for .18 before impact.
        private PreviewTiming? TimingFor(string clip)
        {
            PreviewTiming? timing = clip switch
            {
                "ATTACK1" => new PreviewTiming(.5, 1.18),
                "PASSIVE1" => new PreviewTiming(1.1, 1.1),
                "SKILL1" => new PreviewTiming(20d / 30, 2.5, HitsOpponent: true),
                "HYPER_SKILL1" => new PreviewTiming(UltimateStart(), 4.233333333),
                _ => null
            };
            return timing is { } t && t.Impact <= _lengths[clip] ? timing : null;
        }

        private double UltimateStart()
        {
            // Only read the sorted cue times. If unavailable, the native impact
            // effect begins at frame 122, five frames before the first hit.
            const double effect = 122d / 30;
            try
            {
                if (_node.GetType().GetField("Ultimate", Instance)?.GetValue(_node) is not { } ultimate ||
                    ultimate.GetType().GetField("cues", Instance)?.GetValue(ultimate) is not List<(double Time, int Clip)> cues)
                    return effect;
                foreach (var cue in cues)
                    if (cue.Time is >= 0 and <= effect) return cue.Time;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn("读取苏罗薇终极技时间失败 " + ex.GetBaseException().Message);
            }
            return effect;
        }

        internal static (string Title, Motion Kind) DescribeClip(string clip) => clip switch
        {
            "ATTACK1" => (Lang.Text("普通攻击"), Motion.Strike),
            "ATTACK1_AIR" => (Lang.Text("空中攻击"), Motion.Strike),
            "DAMAGE_A" => (Lang.Text("受击"), Motion.Hurt),
            "DAMAGE_B" => (Lang.Text("重伤"), Motion.Hurt),
            "SKILL1" => (Lang.Text("技能"), Motion.Cast),
            "PASSIVE1" => (Lang.Text("尖刺"), Motion.Shiv),
            "HYPER_SKILL1" => (Lang.Text("终极技"), Motion.Heavy),
            "DAMAGE_DOWN" => (Lang.Text("击倒"), Motion.Hurt),
            "DAMAGE_STAND" => (Lang.Text("起身"), Motion.None),
            "DAMAGE_DIE" => (Lang.Text("死亡演出"), Motion.Death),
            "DAMAGE_STUN" => (Lang.Text("眩晕"), Motion.None),
            "DAMAGE_AIR_UP" => (Lang.Text("击飞"), Motion.Hurt),
            "DAMAGE_AIR_DOWN" => (Lang.Text("坠落"), Motion.None),
            "DAMAGE_LANDING" => (Lang.Text("落地"), Motion.None),
            "ASTAND" => (Lang.Text("待机"), Motion.None),
            "START" => (Lang.Text("登场"), Motion.None),
            "RUN" => (Lang.Text("奔跑"), Motion.None),
            _ => (clip, Motion.None)
        };

        private bool Attached => GodotObject.IsInstanceValid(_node) && !_node.IsQueuedForDeletion() &&
            _node.IsVisibleInTree() && GodotObject.IsInstanceValid(_actor) && _actor.Visuals == _node.GetParent() &&
            ReferenceEquals(_model.GetValue(_node), _live);

        private sealed class MeshTrack(SoloveyPreview source, string clip) : PreviewTrack(source._actor, clip)
        {
            private bool _ownsProcess;
            private double _lead;
            internal override PreviewTiming? Timing { get; } = source.TimingFor(clip);

            internal override void Start()
            {
                if (!source.Attached || !source._node.IsProcessing() ||
                    source._busy.Any(f => f.GetValue(source._node) is true))
                    throw new InvalidOperationException(Lang.Text("请等待苏罗薇当前动作结束"));
                // The real defeat starts with a knockdown. Sample both poses
                // without starting the real death task, voice or removal effects.
                _lead = Clip == "DAMAGE_DIE" ? source._lengths.GetValueOrDefault("DAMAGE_DOWN") : 0;
                Clock = new PreviewClock(_lead + source._lengths[Clip]);
                source._node.SetProcess(false);
                _ownsProcess = true;
                Sample();
            }

            internal override bool Sample()
            {
                if (!_ownsProcess || !source.Attached || source._node.IsProcessing()) return false;
                double time = Clock.Position;
                if (time < _lead) source._sample("DAMAGE_DOWN", time, false);
                else source._sample(Clip, time - _lead, false);
                source._node.QueueRedraw();
                return true;
            }

            public override void Dispose()
            {
                if (!_ownsProcess) return;
                _ownsProcess = false;
                if (!GodotObject.IsInstanceValid(source._node) || source._node.IsQueuedForDeletion()) return;
                try
                {
                    if (!source.Attached || source._node.IsProcessing()) return;
                    source._restore();
                    source._node.QueueRedraw();
                }
                finally { source._node.SetProcess(true); }
            }
        }
    }
}
