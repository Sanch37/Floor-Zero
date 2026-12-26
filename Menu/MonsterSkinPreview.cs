using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace TrainingGround;

internal static partial class Behaviors
{
    // Only recognize the active renderer. Loading a provider's DLL alone does
    // not mean the player has selected it in Skin Changer.
    private static PreviewClip[]? MonsterSkinClips(NCreature body)
    {
        if (body.Entity.Monster is SoulNexus &&
            body.Visuals?.GetNodeOrNull<Node2D>("RonovaUnityCombat") is { } host &&
            host.IsVisibleInTree() && !host.IsQueuedForDeletion())
            return RonovaTrack.Clips(body, host);

        if (body.Entity.Monster is DecimillipedeSegment && body.Visuals?.Body is Sprite2D sprite &&
            sprite.IsVisibleInTree() && body.GetParent() is { } parent)
        {
            foreach (var rig in parent.GetChildren().OfType<Node2D>())
            {
                if (rig.GetType().FullName != "DecimillipedeMotion.AttackFormation" ||
                    rig.IsQueuedForDeletion() || !rig.IsVisibleInTree()) continue;
                if (SegmentTrack.Clips(body, sprite, rig) is { } clips) return clips;
            }
        }
        return null;
    }

    // This skin deliberately makes the native Spine sprite transparent. Its
    // renderer seeks a paused AnimationPlayer on a private, accelerated clock.
    private sealed class RonovaTrack(NCreature actor, Node2D host, AnimationPlayer player,
        string id, double seconds) : PreviewTrack(actor, id)
    {
        private const string Idle = "Ani_Monster_Ronova_StandBy";
        private const string Cast = "Ronova_DeathCurse_STS";
        private double _length, _idleTime;
        private bool _owned;
        private Node3D? _effect;

        internal static PreviewClip[] Clips(NCreature actor, Node2D host)
        {
            if (!host.HasMethod("_capture_wing_reference") || !host.HasMethod("_amplify_wing_motion") ||
                host.Get("player").AsGodotObject() is not AnimationPlayer player ||
                !host.IsAncestorOf(player) || !player.HasAnimation(Idle)) return [];
            // Durations are the renderer's game-time intervals, not the raw
            // 3D file lengths. Its cast VFX uses this same time coordinate.
            var result = new List<PreviewClip>();
            void Add(string id, string title, Motion kind, double? seconds = null)
            {
                if (!player.HasAnimation(id)) return;
                var duration = seconds ?? player.GetAnimation(id).Length;
                if (double.IsFinite(duration) && duration > 0)
                    result.Add(new(id, title, kind, () => new RonovaTrack(actor, host, player, id, duration)));
            }
            Add("Ronova_RangeAtk_STS", Lang.Text("攻击"), Motion.Strike, .9);
            Add("Ani_Monster_Ronova_HitH", Lang.Text("受击"), Motion.Hurt, .5);
            Add(Cast, Lang.Text("施法"), Motion.Cast, 1.2);
            Add("Ani_Monster_Ronova_Stage2Break", Lang.Text("死亡演出"), Motion.Death, 1.5);
            Add(Idle, Lang.Text("待机"), Motion.None, 2.4);
            // Additional 3D takes have no matching Spine animation or retiming.
            Add("Ani_Monster_Ronova_AreaAtk1", Lang.Text("范围攻击"), Motion.Strike);
            Add("Ani_Monster_Ronova_MeleePushAtk", Lang.Text("近战推击"), Motion.Punch);
            Add("Ani_Monster_Ronova_RangeAtk", Lang.Text("远程攻击"), Motion.Strike);
            Add("Ani_Monster_Ronova_DeathCurse", Lang.Text("死亡诅咒"), Motion.Cast);
            Add("Ani_Monster_Ronova_SoulImpact", Lang.Text("灵魂冲击"), Motion.Heavy);
            Add("Ani_Monster_Ronova_EndStage1", Lang.Text("阶段转换"), Motion.None);
            return result.ToArray();
        }

        private bool Attached => GodotObject.IsInstanceValid(host) && GodotObject.IsInstanceValid(player) &&
            host.IsInsideTree() && !host.IsQueuedForDeletion() && host.IsAncestorOf(player) &&
            host.Get("player").AsGodotObject() == player;

        internal override void Start()
        {
            if (!Attached || !host.IsProcessing() || player.IsPlaying() || player.AssignedAnimation != Idle ||
                !player.HasAnimation(Clip)) throw new InvalidOperationException(Lang.Text("请等到灵魂枢纽待机"));
            _length = player.GetAnimation(Clip).Length;
            if (!double.IsFinite(_length) || _length <= 0) throw new InvalidOperationException(Lang.Text("动作时长无效"));
            Clock = new PreviewClock(seconds);
            _idleTime = player.CurrentAnimationPosition;
            if (Clip == Cast && host.Get("cast_vfx").AsGodotObject() is Node3D effect &&
                effect.HasMethod("seek_game_time") && effect.HasMethod("stop_immediately") &&
                !effect.Get("_playing").AsBool()) _effect = effect;
            host.SetProcess(false);
            _owned = true;
            Select(Clip);
            Sample();
        }

        private void Select(string name)
        {
            player.Play(name);
            player.Pause();
            // updateOnly skips audio, method calls and nested animation events.
            player.Seek(0, true, true);
            host.Call("_capture_wing_reference");
        }

        internal override bool Sample()
        {
            if (!_owned || !Attached || !GodotObject.IsInstanceValid(Actor) || host.IsProcessing() || player.AssignedAnimation != Clip ||
                !host.IsVisibleInTree() || host.GetParent() != Actor.Visuals) return false;
            player.Seek(_length * (Clock.Position / Clock.Duration), true, true);
            host.Call("_amplify_wing_motion");
            if (GodotObject.IsInstanceValid(_effect)) _effect!.Call("seek_game_time", Clock.Position);
            return true;
        }

        public override void Dispose()
        {
            if (!_owned) return;
            _owned = false;
            try
            {
                if (GodotObject.IsInstanceValid(_effect)) _effect!.Call("stop_immediately");
                if (!Attached || host.IsProcessing() || player.AssignedAnimation != Clip) return;
                Select(Idle);
                player.Seek(_idleTime, true, true);
                host.Call("_amplify_wing_motion");
            }
            finally
            {
                if (GodotObject.IsInstanceValid(host) && !host.IsQueuedForDeletion()) host.SetProcess(true);
            }
        }
    }

    // All three segments are rendered by one visual controller. Its bestiary
    // sampler accepts absolute clip time and draws the full group, including
    // the connecting chains. Do not dispatch a combat cue or alter a creature.
    private sealed class SegmentTrack(NCreature actor, Node2D rig, Sprite2D source, int role, string id,
        object clip, double duration, double fps, int frames, PreviewTiming? timing) : PreviewTrack(actor, id)
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static object? Read(object target, string name) =>
            target.GetType().GetField(name, Fields)?.GetValue(target) ??
            target.GetType().GetProperty(name, Fields)?.GetValue(target);

        internal static PreviewClip[]? Clips(NCreature actor, Sprite2D sprite, Node2D rig)
        {
            if (Read(rig, "_members") is not Array { Length: 3 } members ||
                Read(rig, "_art") is not { } art || Read(rig, "IsBestiary") is not false) return null;
            int role = 0;
            while (role < members.Length)
            {
                if (members.GetValue(role) is { } member && ReferenceEquals(Read(member, "Node"), actor) &&
                    ReferenceEquals(Read(member, "Source"), sprite)) break;
                role++;
            }
            if (role == members.Length) return null;
            if (Read(rig, "_readyToDraw") is not true || Read(rig, "_clock") is not SceneTree) return [];
            var result = new List<PreviewClip>();
            string part = role switch { 0 => "front", 1 => "middle", _ => "back" };
            void Add(object? data, string key, string title, Motion kind, PreviewTiming? cue = null)
            {
                if (data == null || Read(data, "Duration") is not float seconds || !float.IsFinite(seconds) ||
                    seconds <= 0 || Read(data, "Fps") is not float rate || !float.IsFinite(rate) || rate <= 0 ||
                    Read(data, "Frames") is not Array { Length: > 0 } samples) return;
                result.Add(new(key, title, kind, () => new SegmentTrack(actor, rig, sprite, role, key,
                    data, seconds, rate, samples.Length, cue)));
            }
            object? Part(string name) => Read(art, name) is Array { Length: 3 } values ? values.GetValue(role) : null;
            // Sampling the whole atlas uses source timestamps. The normal combat
            // driver's .48-second attack peak belongs to its retimed playback.
            var peaks = rig.GetType().GetField("Peaks", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
            Add(Part("Attacks"), "attack-" + part, Lang.Text("攻击"), Motion.Strike,
                peaks is float[] { Length: 3 } times ? new PreviewTiming(0, times[role]) : null);
            Add(Part("Hits"), "hit-" + part, Lang.Text("受击"), Motion.Hurt);
            Add(Part("Falls"), "fall-" + part, Lang.Text("死亡演出"), Motion.Death);
            if (Read(art, "CombatRecoveries") is Array recoveries)
            {
                var rise = recoveries.Cast<object>().FirstOrDefault(r => Read(r, "Mask") is int mask && mask == (1 << role));
                if (rise != null) Add(Read(rise, "Clip"), "rise-" + part, Lang.Text("起身"), Motion.None);
            }
            Add(Read(art, "Idle"), "idle-group", Lang.Text("待机"), Motion.None);
            return result.ToArray();
        }

        internal override PreviewTiming? Timing => timing;
        private SceneTree? _tree;
        private Action _tick = null!, _render = null!;
        private FieldInfo _sample = null!, _time = null!, _mix = null!, _driver = null!, _clock = null!;

        private bool Attached => GodotObject.IsInstanceValid(rig) && rig.IsInsideTree() &&
            !rig.IsQueuedForDeletion() && _clock.GetValue(rig) is SceneTree clock && clock == _tree;

        internal override void Start()
        {
            var type = rig.GetType();
            FieldInfo Field(string name) => type.GetField(name, Fields) ?? throw new MissingFieldException(type.Name, name);
            Action Method(string name) => type.GetMethod(name, Fields, Type.EmptyTypes)?.CreateDelegate<Action>(rig)
                ?? throw new MissingMethodException(type.Name, name);
            _sample = Field("_bestiaryClip");
            _clock = Field("_clock");
            _time = Field("_bestiaryTime");
            _driver = Field("_actor");
            _mix = Field("_mixAge");
            _render = Method("Render");
            _tick = Method("Tick");
            if (_clock.GetValue(rig) is not SceneTree tree || !tree.IsConnected(SceneTree.SignalName.ProcessFrame, Callable.From(_tick)) ||
                _driver.GetValue(rig) is not -1 || _sample.GetValue(rig) != null || Read(rig, "_recovery") != null ||
                Read(rig, "_reactions") is not Array reactions || reactions.Cast<object?>().Any(x => x != null))
                throw new InvalidOperationException(Lang.Text("请等到千足虫全体待机"));
            Clock = new PreviewClock(duration);
            tree.ProcessFrame -= _tick;
            _tree = tree;
            if (!Sample()) throw new InvalidOperationException(Lang.Text("千足虫外观已经变化"));
        }

        internal override bool Sample()
        {
            if (!Attached || !rig.IsVisibleInTree() || !GodotObject.IsInstanceValid(Actor) ||
                !GodotObject.IsInstanceValid(source) || !source.IsVisibleInTree() || Actor.Visuals?.Body != source ||
                rig.GetParent() != Actor.GetParent() || _driver.GetValue(rig) is not -1) return false;
            // The presentation fields are borrowed for this draw call only.
            var oldTime = _time.GetValue(rig);
            var oldMix = _mix.GetValue(rig);
            try
            {
                _sample.SetValue(rig, clip);
                _time.SetValue(rig, (float)Clock.Position);
                _mix.SetValue(rig, 1f);
                _driver.SetValue(rig, Clip == "idle-group" ? -1 : role);
                _render();
                return true;
            }
            finally
            {
                _sample.SetValue(rig, null);
                _time.SetValue(rig, oldTime);
                _mix.SetValue(rig, oldMix);
                _driver.SetValue(rig, -1);
            }
        }

        internal override void Step(int direction)
        {
            int current = Clock.Position >= duration ? frames - 1 : (int)Math.Round(Clock.Position * fps);
            int target = Math.Clamp(current + Math.Sign(direction), 0, frames - 1);
            Clock.Seek(target == frames - 1 ? duration : target / fps);
        }

        public override void Dispose()
        {
            if (_tree is not { } tree) return;
            try
            {
                if (!Attached || !GodotObject.IsInstanceValid(tree)) return;
                if (!tree.IsConnected(SceneTree.SignalName.ProcessFrame, Callable.From(_tick)))
                    tree.ProcessFrame += _tick;
                _render();
            }
            finally { _tree = null; }
        }
    }
}
