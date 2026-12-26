using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Audio;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Nodes.Vfx.Utilities;

namespace TrainingGround;

internal static partial class Behaviors
{
    // Only presentation code is used here. Invoking a move from the bestiary
    // would run its combat commands on the actual training party.
    private sealed class PreviewEffects
    {
        private const BindingFlags Access = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly PropertyInfo? AttackSound = typeof(MonsterModel).GetProperty("AttackSfx", Access);
        private static readonly PropertyInfo? CastSound = typeof(MonsterModel).GetProperty("CastSfx", Access);
        private readonly List<Node> _spawned = new();
        private readonly List<(Node Node, double Speed)> _rates = new();
        private readonly List<Spark> _sparks = new(2);
        private readonly Dictionary<double, uint[]> _sparkSeeds = new();
        private double _sparkDuration = double.PositiveInfinity;
        private double _lastVisualTime = double.NaN;
        private bool _review;
        private FrameEffect? _flash;
        private double? _carriedFlashAge;
        private bool _checkedFrames;
        private NCreature? _actor, _target;
        private Motion _kind;
        private bool _hitsOpponent;
        private PreviewTiming _timing;
        private readonly PreviewAudio _audio = new();
        private double _factor = -1;
        private bool _warned;
        internal bool Visuals { get; set; } = true;
        internal bool Sound { get; set; } = true;

        private static bool Offensive(Motion kind) =>
            kind is Motion.Strike or Motion.Heavy or Motion.Double or Motion.Shiv or Motion.Punch or Motion.Bite;

        internal void Prepare(NCreature actor, NCreature[] actors, Motion kind, PreviewTrack track)
        {
            _actor = actor;
            _kind = kind;
            _checkedFrames = false;
            _warned = false;
            double duration = track.Clock.Duration;
            PreviewTiming? custom = track.Timing is { } cue && cue.Fits(duration) ? cue : null;
            _hitsOpponent = Offensive(kind) || custom?.HitsOpponent == true;
            _target = !_hitsOpponent ? actor : actor.Entity.IsEnemy
                ? actors.FirstOrDefault(n => Live(n) && n.Entity == Arena.Player?.Creature)
                : actors.FirstOrDefault(n => Live(n) && n.Entity.IsEnemy && n.Entity.Monster?.Id == Arena.Opponent?.Id)
                    ?? actors.FirstOrDefault(n => Live(n) && n.Entity.IsEnemy);
            if (custom is { } timing)
            {
                _timing = timing;
                return;
            }
            double delay = .30;
            try
            {
                if (_kind is Motion.Hurt or Motion.Death) delay = 0;
                else if (actor.Entity.Player?.Character is { } hero)
                    delay = _kind switch
                    {
                        Motion.Heavy => Ironclad.GetHeavyAttackDelayIfApplicable(hero),
                        Motion.Buff => hero.PowerUpAnimDelay,
                        _ => Offensive(_kind) ? hero.AttackAnimDelay : hero.CastAnimDelay
                    };
                else if (actor.Entity.Monster is { } monster)
                    delay = MonsterPreviewTiming.Impact(monster, track.Clip) ?? delay;
            }
            catch (Exception ex) { Warn(ex); }
            _timing = PreviewTiming.ForDelay(delay, duration, kind == Motion.Double);
        }

        internal void SyncAudio(PreviewClock clock)
        {
            try { _audio.Sync(clock); }
            catch (Exception ex) { Warn(ex); }
        }

        internal void StopAudio()
        {
            try { _audio.Stop(); }
            catch (Exception ex) { Warn(ex); }
        }

        internal void Review()
        {
            StopAudio();
            // Several slider events may precede one render. Evaluate only the
            // final time in Update, after the actor has adopted its new pose.
            _review = true;
        }

        internal void Update(PreviewWindow window, PreviewClock clock)
        {
            if (_kind == Motion.None || _actor == null || (!Sound && !Visuals)) return;
            if (window.Wrapped)
            {
                StopAudio();
                ClearParticles();
            }
            SyncAudio(clock);
            var target = _kind != Motion.Death && _target != null && Live(_target) ? _target : null;
            int hits = 0;
            if (window.Wrapped)
            {
                // Dispatch both intervals *after* cleanup. A late hit and the
                // opening sound of the next loop may belong to the same frame.
                hits = Emit(_actor, target, window.Tail);
                if (hits > 0)
                    _carriedFlashAge = window.LoopDuration - Math.Max(_timing.Impact, _timing.Second);
            }
            hits += Emit(_actor, target, window.Head);
            if (Visuals && target != null)
            {
                double time = clock.EffectPosition;
                bool seek = (_review || clock.Paused) && _lastVisualTime != time;
                _review = false;
                _lastVisualTime = time;
                if (seek)
                {
                    _carriedFlashAge = null;
                    // Arbitrary scripted scenes cannot be rewound safely.
                    foreach (var node in _spawned)
                        if (node is not NHitSparkVfx || _sparkDuration == 0) Retire(node);
                    foreach (var spark in _sparks)
                        if (!PreviewSparkTime.Active(time, spark.Cue, _sparkDuration)) Retire(spark.Root);
                }
                try { Show(target, time, hits); }
                catch (Exception ex) { Warn(ex); }
                if ((_kind == Motion.Hurt || _hitsOpponent) && (seek || hits > 0))
                {
                    try
                    {
                        if (window.Wrapped && !seek)
                            SyncSparks(target, time, window.Tail, -window.LoopDuration, false);
                        SyncSparks(target, time, window.Head, 0, seek);
                    }
                    catch (Exception ex) { Warn(ex); }
                }
            }
            else if (target == null && (_flash != null || _spawned.Count != 0)) Clear();
            for (int i = _sparks.Count - 1; i >= 0; --i)
            {
                var spark = _sparks[i];
                if (clock.Playing) spark.SampledAge = double.NaN;
                if (clock.EffectPosition >= spark.Cue && clock.EffectPosition < spark.End &&
                    GodotObject.IsInstanceValid(spark.Root) && !spark.Root.IsQueuedForDeletion()) continue;
                Retire(spark.Root);
                _sparks.RemoveAt(i);
            }
            if (_spawned.Count > 0) ScaleEffects(clock.EffectFactor(Engine.TimeScale));
        }

        private int Emit(NCreature actor, NCreature? target, PreviewWindow window)
        {
            if (Sound && window.Crossed(_timing.Start))
            {
                try { PlayStart(actor); }
                catch (Exception ex) { Warn(ex); }
            }
            if (target == null) return 0;
            int hits = window.Impacts(_timing);
            if (Sound && (_hitsOpponent || _kind == Motion.Hurt))
            {
                for (int i = 0; i < hits; ++i)
                {
                    try { PlayImpact(target); }
                    catch (Exception ex) { Warn(ex); }
                }
            }
            return hits;
        }

        private void PlayStart(NCreature actor)
        {
            if (_kind == Motion.Hurt) return;
            if (_kind == Motion.Death)
            {
                if (actor.Entity.Monster is { HasDeathSfx: true } enemy) Play(enemy.DeathSfx);
                else if (actor.Entity.Player is { } player) Play(player.Character.DeathSfx);
                return;
            }
            var hero = actor.Entity.Player?.Character;
            var monster = actor.Entity.Monster;
            string? path = _kind switch
            {
                Motion.Block => FmodSfx.block,
                Motion.Buff => hero?.PowerUpSfx ?? FmodSfx.buff,
                Motion.Double when monster is CorpseSlug => "event:/sfx/enemy/enemy_attacks/corpse_slugs/corpse_slugs_attack_light",
                Motion.Strike when monster is CorpseSlug => "event:/sfx/enemy/enemy_attacks/corpse_slugs/corpse_slugs_goop",
                _ when hero != null => Offensive(_kind) ? hero.AttackSfx : hero.CastSfx,
                _ when monster != null => (Offensive(_kind) ? AttackSound : CastSound)?.GetValue(monster) as string,
                _ => null
            };
            Play(path);
        }

        private void Play(string? path, bool impact = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (_audio.TryPlay(path, impact)) return;
            // Older game builds without controllable FMOD instances.
            if (impact) SfxCmd.Play(path, "EnemyImpact_Intensity", 2f);
            else SfxCmd.Play(path);
        }

        private void PlayImpact(NCreature target)
        {
            if (target.Entity.Monster is { } monster)
            {
                // PlayDamage only supplies an intensity parameter to FMOD.
                Play(monster.TakeDamageSfx, impact: true);
                if (_kind == Motion.Hurt && monster.HasHurtSfx && monster.HurtSfx is { Length: > 0 } hurt &&
                    hurt != monster.TakeDamageSfx) Play(hurt);
            }
            else
                Play("event:/sfx/enemy/enemy_impact_enemy_size/enemy_impact_armor", impact: true);
        }

        private void Show(NCreature target, double time, int hits)
        {
            double elapsed = time - (_timing.Second >= 0 && time >= _timing.Second ? _timing.Second : _timing.Impact);
            if (elapsed >= 0) _carriedFlashAge = null;
            else if (_carriedFlashAge is { } age) elapsed = age + time;
            if (_flash != null)
            {
                _flash.Sample(elapsed, target.VfxSpawnPosition);
                if (hits == 0) return;
            }
            else if (hits == 0 && (_checkedFrames || elapsed < 0)) return;
            var container = target.Entity.GetVfxContainer();
            if (container == null || !GodotObject.IsInstanceValid(container)) return;
            var path = _kind switch
            {
                Motion.Strike or Motion.Double => VfxCmd.slashPath,
                Motion.Heavy => target.Entity.IsEnemy ? VfxCmd.giantHorizontalSlashPath : VfxCmd.heavyBluntPath,
                Motion.Punch => VfxCmd.bluntPath,
                Motion.Bite => VfxCmd.bitePath,
                Motion.Shiv => VfxCmd.dramaticStabPath,
                Motion.Block => VfxCmd.blockPath,
                Motion.Cast or Motion.Buff => _hitsOpponent ? VfxCmd.slashPath : VfxCmd.adrenalinePath,
                Motion.Roar => VfxCmd.screamVfx,
                _ => null
            };
            if (!_checkedFrames)
            {
                _checkedFrames = true;
                if (path != null)
                {
                    try { _flash = FrameEffect.Create(path, container); }
                    catch (Exception ex) { Warn(ex); }
                    _flash?.Sample(elapsed, target.VfxSpawnPosition);
                }
            }
            // For procedural scenes retain only nodes created by this preview.
            for (int i = 0; i < hits; ++i)
            {
                if (_flash == null && path != null &&
                    VfxCmd.PlayNonCombatVfx(container, target.VfxSpawnPosition, path) is { } fx)
                    Own(fx);
            }
        }

        private sealed class Spark(NHitSparkVfx root, double cue, double end)
        {
            internal readonly NHitSparkVfx Root = root;
            internal readonly double Cue = cue, End = end;
            internal double SampledAge = double.NaN;
        }

        private void SyncSparks(NCreature target, double time, PreviewWindow window, double offset, bool seek)
        {
            Sync(_timing.Impact);
            Sync(_timing.Second);

            void Sync(double marker)
            {
                if (seek ? !PreviewSparkTime.Active(time, marker, _sparkDuration) : !window.Crossed(marker)) return;
                double cue = marker + offset;
                Spark? burst = null;
                foreach (var item in _sparks)
                    if (item.Cue == cue && GodotObject.IsInstanceValid(item.Root) && !item.Root.IsQueuedForDeletion())
                    {
                        burst = item;
                        break;
                    }
                burst ??= CreateSpark(target, cue, time, seek);
                if (!seek || burst == null || time >= burst.End) return;
                double age = time - cue;
                foreach (var (child, speed) in _rates)
                {
                    if (child is not GpuParticles2D gpu || !GodotObject.IsInstanceValid(gpu) ||
                        !gpu.OneShot || speed <= 0 || !burst.Root.IsAncestorOf(gpu)) continue;
                    double lifetime = gpu.Lifetime;
                    var (restart, process) = PreviewSparkTime.Seek(Math.Min(burst.SampledAge * speed, lifetime),
                        Math.Min(age * speed, lifetime), gpu.FixedFps);
                    if (process <= 0) continue;
                    if (gpu.SpeedScale != 0) gpu.SpeedScale = 0;
                    if (restart)
                    {
                        gpu.Restart(keepSeed: true);
                        gpu.SetProcessInternal(false);
                    }
                    gpu.RequestParticlesProcess(process);
                }
                burst.SampledAge = age;
                if (_factor > 0) _factor = -1;
            }
        }

        private Spark? CreateSpark(NCreature target, double cue, double time, bool seek)
        {
            var container = target.Entity.GetVfxContainer();
            if (!GodotObject.IsInstanceValid(container) ||
                NHitSparkVfx.Create(target.Entity, requireInteractable: false) is not { } root) return null;
            container!.AddChildSafely(root);
            int first = _rates.Count;
            Own(root);
            // The native GPU Finished timer uses combat seconds even while
            // paused. Keep rendering and retire this root on the preview clock.
            int count = _rates.Count - first;
            bool reuse = _sparkSeeds.TryGetValue(cue, out var seeds) && seeds.Length == count;
            if (!reuse) _sparkSeeds[cue] = seeds = new uint[count];
            double duration = 0;
            for (int i = first; i < _rates.Count; ++i)
            {
                var (node, speed) = _rates[i];
                if (node is not GpuParticles2D { OneShot: true } gpu || speed <= 0) continue;
                if (reuse) gpu.Seed = seeds![i - first];
                else seeds![i - first] = gpu.Seed;
                gpu.SetProcessInternal(false);
                duration = Math.Max(duration, gpu.Lifetime / speed);
            }
            if (!double.IsFinite(duration) || duration <= 0)
            {
                // A replacement scene may use a script instead of native
                // one-shot emitters. Never accumulate frozen copies on seek.
                _sparkDuration = 0;
                if (seek) Retire(root);
                return null;
            }
            _sparkDuration = duration;
            var burst = new Spark(root, cue, (seek ? cue : time) + duration);
            _sparks.Add(burst);
            return burst;
        }

        // NSpriteAnimator normally uses Task.Delay, which keeps running during
        // pause. Sample its existing textures directly on a plain visual so
        // reverse seeks do not start timers, particles, or one-shot sounds.
        private sealed record FrameEffect(Sprite2D Sprite, Texture2D[] Frames, float Fps)
        {
            private int _frame = -1;
            private Vector2? _position;

            internal static FrameEffect? Create(string path, Control container)
            {
                var scene = PreloadManager.Cache.GetScene(SceneHelper.GetScenePath(path)).Instantiate();
                try
                {
                    if (scene is not NSpriteAnimator source || source.GetChildCount() != 0) return null;
                    if (typeof(NSpriteAnimator).GetField("_frames", Access)?.GetValue(source)
                        is not Texture2D[] { Length: > 0 } frames) return null;
                    using var rate = source.Get(NSpriteAnimator.PropertyName._fps);
                    float fps = rate.AsSingle();
                    if (!float.IsFinite(fps) || fps <= 0) return null;
                    var sprite = new Sprite2D
                    {
                        Centered = source.Centered, Offset = source.Offset, Scale = source.Scale,
                        Rotation = source.Rotation, Material = source.Material, Modulate = source.Modulate,
                        SelfModulate = source.SelfModulate, ZIndex = source.ZIndex, Visible = false
                    };
                    container.AddChildSafely(sprite);
                    return new FrameEffect(sprite, frames, fps);
                }
                finally { scene.Free(); }
            }

            internal void Sample(double elapsed, Vector2 position)
            {
                if (!GodotObject.IsInstanceValid(Sprite) || Sprite.IsQueuedForDeletion()) return;
                int frame = (int)Math.Floor(elapsed * Fps);
                if (frame < 0 || frame >= Frames.Length)
                {
                    if (_frame >= 0) Sprite.Hide();
                    _frame = -1;
                    return;
                }
                if (_frame != frame) Sprite.Texture = Frames[frame];
                if (_frame < 0) Sprite.Show();
                _frame = frame;
                if (_position != position) Sprite.GlobalPosition = position;
                _position = position;
            }
        }

        private void Own(Node node)
        {
            _spawned.Add(node);
            CaptureRates(node);
            _factor = -1;
        }

        // Only look inside a newly created preview effect. Keep the authored
        // speeds, including zero and reverse playback, through pause and resume.
        private void CaptureRates(Node node)
        {
            if (node is GpuParticles2D gpu) _rates.Add((gpu, gpu.SpeedScale));
            else if (node is CpuParticles2D cpu) _rates.Add((cpu, cpu.SpeedScale));
            else if (node is AnimationPlayer animation) _rates.Add((animation, animation.SpeedScale));
            for (int i = 0, count = node.GetChildCount(); i < count; ++i)
                CaptureRates(node.GetChild(i));
        }

        private void ScaleEffects(double factor)
        {
            _spawned.RemoveAll(static n => !GodotObject.IsInstanceValid(n) || n.IsQueuedForDeletion());
            if (_spawned.Count == 0) { _rates.Clear(); return; }
            if (_factor == factor) return;
            _factor = factor;
            _rates.RemoveAll(static item => !GodotObject.IsInstanceValid(item.Node) || item.Node.IsQueuedForDeletion());
            foreach (var (node, original) in _rates)
            {
                double speed = original * factor;
                if (node is GpuParticles2D gpu) gpu.SpeedScale = speed;
                else if (node is CpuParticles2D cpu) cpu.SpeedScale = speed;
                else if (node is AnimationPlayer animation) animation.SpeedScale = (float)speed;
            }
        }

        private static void Retire(Node node)
        {
            if (!GodotObject.IsInstanceValid(node) || node.IsQueuedForDeletion()) return;
            if (node is CanvasItem item) item.Hide();
            node.QueueFree();
        }

        private void ClearParticles()
        {
            foreach (var node in _spawned) Retire(node);
            _spawned.Clear();
            _sparks.Clear();
            _rates.Clear();
            _carriedFlashAge = null;
            _lastVisualTime = double.NaN;
            _review = false;
        }

        internal void Clear()
        {
            ClearParticles();
            _sparkSeeds.Clear();
            _sparkDuration = double.PositiveInfinity;
            if (_flash != null && GodotObject.IsInstanceValid(_flash.Sprite) && !_flash.Sprite.IsQueuedForDeletion())
            {
                _flash.Sprite.Hide();
                _flash.Sprite.QueueFree();
            }
            _flash = null;
            _checkedFrames = false;
        }

        private void Warn(Exception error)
        {
            if (!_warned) Plugin.Log.Warn("部分预览效果不可用 " + error.GetBaseException().Message);
            _warned = true;
        }
    }
}
