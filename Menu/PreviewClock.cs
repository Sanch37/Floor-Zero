using System;

namespace TrainingGround;

// Positions in the sampled clip, in seconds. Only PreviewClock applies speed.
internal readonly record struct PreviewTiming(double Start, double Impact, double Second = -1, bool HitsOpponent = false)
{
    private double[]? Later { get; init; }
    internal int Count => Second < 0 ? 1 : 2 + (Later?.Length ?? 0);
    internal double At(int i) => i switch { 0 => Impact, 1 => Second, _ => Later![i - 2] };
    internal double Last => At(Count - 1);
    internal double Elapsed(double time)
    {
        for (int i = Count - 1; i > 0; --i)
            if (time >= At(i)) return time - At(i);
        return time - Impact;
    }

    internal bool Fits(double duration) => Start >= 0 && Start <= Impact && Impact <= duration &&
        (Second == -1 || Second > Impact && Last <= duration);

    // Native damage waits 0.20s at standard speed. Compress the interval for
    // shorter replacement clips without moving the first contact backwards.
    internal static PreviewTiming ForHits(double delay, double duration, int count)
    {
        if (!double.IsFinite(delay) || delay < 0 || delay >= duration)
            delay = Math.Min(.30, duration * .55);
        count = Math.Clamp(count, 1, 16);
        if (count == 1) return new(0, delay);
        double end = duration * (count == 2 ? .8 : .94);
        double spacing = Math.Min(.20, (end - delay) / (count - 1));
        if (spacing <= 0) return new(0, delay);
        double[]? later = count > 2 ? new double[count - 2] : null;
        for (int i = 2; i < count; i++) later![i - 2] = delay + i * spacing;
        return new(0, delay, delay + spacing) { Later = later };
    }
}

// A window of forward playback. A seek or a single step never produces a
// window. Keep the end unwrapped so a skipped frame cannot lose a hit cue.
internal readonly record struct PreviewWindow(double From, double To, double LoopDuration)
{
    internal bool Crossed(double seconds) => To > From && seconds >= 0 &&
        (From < seconds && seconds <= To || LoopDuration > 0 && LoopDuration + seconds <= To);

    internal int Impacts(PreviewTiming timing)
    {
        if (To <= From) return 0;
        int hits = 0;
        for (int i = 0; i < timing.Count; ++i)
            if (Crossed(timing.At(i))) ++hits;
        return hits;
    }

    // Finish the previous cycle before playing the new one. A very short
    // animation can wrap many times in one frame. Only replay the latest
    // completed cycle so a stall cannot create an unbounded burst of sounds.
    internal bool Wrapped => LoopDuration > 0 && To >= LoopDuration;
    internal PreviewWindow Tail => Wrapped
        ? new(To >= 2 * LoopDuration ? -1 : From, LoopDuration, 0) : default;
    internal PreviewWindow Head => Wrapped ? new(-1, To % LoopDuration, 0) : this;
}

// A spark has a separate lifetime for each hit. Sampling it must not emit
// any of the sound or attack events associated with forward playback.
internal static class PreviewSparkTime
{
    internal static bool Active(double position, double cue, double lifetime) =>
        cue >= 0 && position >= cue && position < cue + lifetime;

    // RequestParticlesProcess runs in fixed ticks (30 Hz when FixedFps is
    // zero). A request exactly on a tick boundary can include one extra tick.
    // Aim inside that interval, and advance only the missing ticks on a scrub.
    internal static (bool Restart, float ProcessTime) Seek(double previous, double next, int fixedFps)
    {
        int fps = fixedFps > 0 ? fixedFps : 30;
        double Tick(double seconds) => Math.Max(1, Math.Ceiling(seconds * fps - 1e-7));
        double to = Tick(next);
        double from = double.IsFinite(previous) ? Tick(previous) : 0;
        if (to == from) return default;
        bool restart = from == 0 || to < from;
        double ticks = restart ? to : to - from;
        return (restart, (float)((ticks - .5) / fps));
    }
}

// Seconds in the selected clip, independent of hit stop and combat time.
internal sealed class PreviewClock
{
    private bool _first = true;
    private double _decay;
    internal double Duration { get; }
    internal double Position { get; private set; }
    internal double EffectPosition => Position + _decay;
    internal double Rate { get; set; } = .5;
    internal bool Playing { get; private set; } = true;
    internal bool FinishedNaturally { get; private set; }
    internal bool Loop { get; set; }
    internal bool Paused => !Playing && !FinishedNaturally;

    // Poses and FMOD use wall time. Godot advances particles and animation
    // players with scaled delta, so cancel the combat rate only on those nodes.
    internal double EffectFactor(double engineScale)
    {
        if (Paused || !double.IsFinite(engineScale) || engineScale <= 0) return 0;
        double factor = Rate / engineScale;
        return factor is > 0 and <= float.MaxValue ? factor : 0;
    }

    internal PreviewClock(double duration)
    {
        if (!double.IsFinite(duration) || duration <= 0) throw new ArgumentOutOfRangeException(nameof(duration));
        Duration = duration;
    }

    internal PreviewWindow Advance(double seconds)
    {
        double delta = seconds * Rate;
        if (!double.IsFinite(delta) || delta <= 0) return default;
        // A late slash may still be visible at the end pose. Let its remaining
        // frames finish without advancing the pose or emitting any new cues.
        if (!Playing)
        {
            if (FinishedNaturally) _decay += delta;
            return default;
        }
        double next = Position + delta;
        if (!double.IsFinite(next) || next <= Position) return default;
        var window = new PreviewWindow(_first ? -1 : Position, Loop ? next : Math.Min(next, Duration), Loop ? Duration : 0);
        _first = false;
        if (next < Duration) Position = next;
        else if (Loop) Position = next % Duration;
        else
        {
            Seek(Duration);
            FinishedNaturally = true;
        }
        return window;
    }

    internal void Seek(double seconds)
    {
        if (!double.IsFinite(seconds)) return;
        Playing = false;
        FinishedNaturally = false;
        _decay = 0;
        Position = Math.Clamp(seconds, 0, Duration);
        _first = Position == 0;
    }

    internal void Step(int direction) => Seek(Position + Math.Sign(direction) / 60d);

    internal void Toggle()
    {
        if (Position >= Duration) Replay();
        else Playing = !Playing;
    }

    internal void Replay()
    {
        Position = 0;
        _decay = 0;
        _first = true;
        FinishedNaturally = false;
        Playing = true;
    }
}
