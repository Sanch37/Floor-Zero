using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace TrainingGround;

internal static partial class Behaviors
{
    // Yuna and Rayleigh hide the native SpineSprite. Their visible meshes use
    // the skin's own Spine runtime. Use its pose sampler on a separate mesh so
    // the real actor, its effects and its controller can continue normally.
    private sealed class YunaPreview
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly NCreature _actor;
        private readonly Node2D _host;
        private readonly MeshInstance2D _model;
        private readonly MethodInfo _bind, _seek;
        private readonly Dictionary<string, float> _durations;
        internal IReadOnlyList<string> Clips { get; }

        private YunaPreview(NCreature actor, Node2D host, MeshInstance2D model,
            MethodInfo bind, MethodInfo seek, Dictionary<string, float> durations)
        {
            _actor = actor;
            _host = host;
            _model = model;
            _bind = bind;
            _seek = seek;
            _durations = durations;
            Clips = durations.Keys.Where(id => id != "NOANI").OrderBy(id => id switch
            {
                "ATTACK1" => 0, "DAMAGE_A" => 1, "SKILL1" => 2, "HYPER_SKILL1" or "PASSIVE" => 3,
                "DAMAGE_DIE" => 4, "ASTAND" => 5, _ => 6
            }).ToArray();
        }

        private static object? Read(object? source, string name)
        {
            if (source == null) return null;
            var type = source.GetType();
            return type.GetProperty(name, Instance)?.GetValue(source) ?? type.GetField(name, Instance)?.GetValue(source);
        }

        private static bool Visible(CanvasItem? node) => GodotObject.IsInstanceValid(node) &&
            !node!.IsQueuedForDeletion() && node.IsVisibleInTree();

        // Rayleigh can temporarily be drawn by a second mesh over the player's
        // block display. Mask only the mesh that is actually on screen.
        private MeshInstance2D? Display => Visible(_model) ? _model :
            Read(_host, "overlap") is MeshInstance2D other && Visible(other) && other.Mesh == _model.Mesh
                ? other : null;

        internal static YunaPreview? Find(NCreature actor)
        {
            if (actor.GetNodeOrNull<Node2D>("YunaCombatIdle") is not { } host || !Visible(host) ||
                host.GetType().FullName != "YunaNecrobinderSkin.YunaCombatIdle") return null;
            try
            {
                if (Read(host, "Model") is not MeshInstance2D model || !GodotObject.IsInstanceValid(model) ||
                    model.GetParent() != host || model.GetType().FullName != "AngelMotion.AngelActor") return null;
                var type = model.GetType();
                var bind = type.GetMethod("BindPose", Instance, null,
                    [type, typeof(string), typeof(Texture2D), typeof(Vector3?)], null);
                var seek = type.GetMethod("Seek", Instance, null,
                    [typeof(float), typeof(bool), typeof(bool), typeof(float), typeof(float)], null);
                var data = Read(Read(model, "skeleton"), "Data");
                var animations = Read(data, "Animations");
                if (bind == null || seek == null ||
                    (animations as IEnumerable ?? Read(animations, "Items") as IEnumerable) is not { } entries)
                    return null;
                var durations = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    if (Read(entry, "Name") is string name && !string.IsNullOrWhiteSpace(name) &&
                        Read(entry, "Duration") is float seconds && float.IsFinite(seconds) && seconds > 0)
                        durations.TryAdd(name, seconds);
                }
                if (durations.Count == 0) return null;
                var result = new YunaPreview(actor, host, model, bind, seek, durations);
                return result.Display != null ? result : null;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn("读取 Yuna 外观动作失败 " + ex.GetBaseException().Message);
                return null;
            }
        }

        internal static (string? Title, Motion Kind) DescribeClip(string clip) => clip.ToUpperInvariant() switch
        {
            "ASTAND" or "STAND" or "IDLE" => (Lang.Text("待机"), Motion.None),
            "START" or "START2" or "ENTRANCE" => (Lang.Text("登场"), Motion.None),
            "RUN" => (Lang.Text("奔跑"), Motion.None),
            "ATTACK1_AIR" => (Lang.Text("空中攻击"), Motion.Strike),
            "DAMAGE_B" => (Lang.Text("重伤"), Motion.Hurt),
            "DAMAGE_STUN" => (Lang.Text("眩晕"), Motion.None),
            "DAMAGE_AIR_UP" => (Lang.Text("击飞"), Motion.Hurt),
            "DAMAGE_AIR_DOWN" => (Lang.Text("坠落"), Motion.None),
            "DAMAGE_LANDING" => (Lang.Text("落地"), Motion.None),
            "DAMAGE_DOWN" or "DOWN" => (Lang.Text("倒地"), Motion.Hurt),
            "DAMAGE_STAND" or "GETUP" or "REBIRTH" => (Lang.Text("起身"), Motion.None),
            "DAMAGE_DIE" or "DIE" or "DEATH" or "DEAD" => (Lang.Text("死亡演出"), Motion.Death),
            "SHIELD" or "GUARD" or "BLOCK" => (Lang.Text("防御"), Motion.Block),
            var key when key.StartsWith("DAMAGE") || key.StartsWith("HURT") => (Lang.Text("受击"), Motion.Hurt),
            var key when key.StartsWith("HYPER") || key.StartsWith("ULTIMATE") => (Lang.Text("终结技"), Motion.Heavy),
            var key when key.Contains("ATTACK") => (Lang.Text("攻击"), Motion.Strike),
            var key when key.StartsWith("PASSIVE") || key.StartsWith("POWER") => (Lang.Text("强化"), Motion.Buff),
            var key when key.Contains("SKILL") || key.StartsWith("CAST") => (Lang.Text("施法"), Motion.Cast),
            _ => (clip.Length <= 10 ? clip : Lang.Text("特殊动作"), Motion.None)
        };

        internal PreviewTrack Create(string clip) => new YunaTrack(this, clip);

        // GuardianMoves timestamps belong to the full attack scene. Our copy
        // samples the bare skeleton, so apply the actor's own piecewise clock
        // once per cue, just as GuardianMoves.Cast.Seek does for each pose.
        private PreviewTiming? TimingFor(string clip)
        {
            try
            {
                if (Read(Read(_host, "Moves"), "casts") is not IDictionary casts) return null;
                foreach (var cast in casts.Values)
                {
                    if (Read(cast, "Pose") is not { } pose || Read(pose, "Clip") as string != clip ||
                        Read(cast, "Strike") is not float strike || !float.IsFinite(strike) || strike < 0 ||
                        pose.GetType().GetMethod("Pose", Instance, null, [typeof(float)], null) is not { } map)
                        continue;
                    var clipTime = map.CreateDelegate<Func<float, float>>(pose);
                    float impact = clipTime(strike);
                    if (!float.IsFinite(impact) || impact < 0 || impact > _durations[clip]) continue;

                    float start = impact, second = -1;
                    if (Read(cast, "CastAudio") is IEnumerable cues)
                    {
                        foreach (var cue in cues)
                        {
                            if (Read(cue, "Voice") is not false || Read(cue, "T") is not float at ||
                                !(at >= 0 && at < strike)) continue;
                            float t = clipTime(at);
                            if (t >= 0 && t < start) start = t;
                        }
                    }
                    if (Read(Read(cast, "Scene"), "Marks") is IEnumerable marks)
                    {
                        foreach (var mark in marks)
                        {
                            if (Read(mark, "Label") is not string label || !label.StartsWith("Impact", StringComparison.Ordinal) ||
                                Read(mark, "T") is not float at || !float.IsFinite(at) || at <= strike) continue;
                            float t = clipTime(at);
                            if (t > impact && t <= _durations[clip] && (second < 0 || t < second)) second = t;
                        }
                    }
                    return new PreviewTiming(start, impact, second, HitsOpponent: clip is "SKILL1" or "PASSIVE");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn("读取 Yuna 动作时间失败 " + ex.GetBaseException().Message);
            }
            return null;
        }

        private sealed class YunaTrack(YunaPreview skin, string clip) : PreviewTrack(skin._actor, clip)
        {
            private MeshInstance2D? _display, _copy;
            private Action<float, bool, bool, float, float>? _sample;
            private uint _layer;
            internal override PreviewTiming? Timing { get; } = skin.TimingFor(clip);

            internal override void Start()
            {
                if (!Live(Actor) || !Visible(skin._host) || skin._host.GetParent() != Actor ||
                    !GodotObject.IsInstanceValid(skin._model) || skin.Display is not { } display ||
                    display.VisibilityLayer == 0 || !skin._durations.TryGetValue(Clip, out float duration))
                    throw new InvalidOperationException(Lang.Text("Yuna 外观已切换"));
                Clock = new PreviewClock(duration);
                _copy = (MeshInstance2D)Activator.CreateInstance(skin._model.GetType(), nonPublic: true)!;
                _copy.Hide();
                _copy.Name = "FloorZeroYunaPreview";
                display.AddSibling(_copy);
                skin._bind.Invoke(_copy, [skin._model, Clip, null, null]);
                _sample = skin._seek.CreateDelegate<Action<float, bool, bool, float, float>>(_copy);
                _layer = display.VisibilityLayer;
                _copy.VisibilityLayer = _layer;
                _copy.ZIndex = display.ZIndex;
                _copy.ZAsRelative = display.ZAsRelative;
                _copy.ShowBehindParent = display.ShowBehindParent;
                _display = display;
                if (!Sample()) throw new InvalidOperationException(Lang.Text("Yuna 模型尚未就绪"));
                display.VisibilityLayer = 0;
                _copy.Show();
            }

            internal override bool Sample()
            {
                if (_sample == null || !Visible(skin._host) || skin._host.GetParent() != Actor ||
                    !GodotObject.IsInstanceValid(skin._model) || !Visible(_display) || skin.Display != _display ||
                    !GodotObject.IsInstanceValid(_copy) || _copy!.IsQueuedForDeletion() ||
                    _copy.GetParent() != _display!.GetParent()) return false;
                _copy.Transform = _display.Transform;
                _copy.Modulate = _display.Modulate;
                _copy.SelfModulate = _display.SelfModulate;
                _sample((float)Clock.Position, false, false, 0f, 1f);
                return true;
            }

            public override void Dispose()
            {
                _sample = null;
                if (GodotObject.IsInstanceValid(_display) && _display!.VisibilityLayer == 0)
                    _display.VisibilityLayer = _layer;
                _display = null;
                if (GodotObject.IsInstanceValid(_copy) && !_copy!.IsQueuedForDeletion())
                {
                    _copy.Hide();
                    _copy.QueueFree();
                }
                _copy = null;
            }
        }
    }
}
