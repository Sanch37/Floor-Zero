using System;
using System.Collections.Generic;
using Godot;

namespace TrainingGround;

// SfxCmd normally releases a one-shot immediately. Keep only the handles
// created by this preview so two actors using the same event stay independent.
internal sealed class PreviewAudio
{
    private const string Intensity = "EnemyImpact_Intensity";
    private readonly List<GodotObject> _voices = [];
    private float _rate = 1;
    private bool _paused;

    internal bool TryPlay(string path, bool impact)
    {
        if (!Engine.HasSingleton("FmodServer")) return false;
        var server = Engine.GetSingleton("FmodServer");
        if (!server.HasMethod("create_event_instance") || !server.HasMethod("check_event_path")) return false;
        // Let the regular game hooks handle any paths owned by other mods.
        if (!server.Call("check_event_path", path).AsBool()) return false;
        using var instance = server.Call("create_event_instance", path);
        var voice = instance.AsGodotObject();
        if (voice == null || !voice.Call("is_valid").AsBool()) return false;
        try
        {
            if (!voice.HasMethod("set_pitch") || !voice.HasMethod("set_paused")) return false;
            if (impact && HasIntensity(server, path)) voice.Call("set_parameter_by_name", Intensity, 2f);
            voice.Call("set_pitch", _rate);
            voice.Call("start");
            _voices.Add(voice);
            return true;
        }
        finally
        {
            // As in the game's proxy, release lets FMOD free the instance when
            // playback ends. The handle remains usable while it is playing.
            voice.Call("release");
        }
    }

    private static bool HasIntensity(GodotObject server, string path)
    {
        using var description = server.Call("get_event", path);
        using var parameters = description.AsGodotObject().Call("get_parameters");
        using var entries = parameters.AsGodotArray();
        foreach (var parameter in entries)
            if (parameter.AsGodotObject()?.Call("get_name").AsString() == Intensity) return true;
        return false;
    }

    internal void Sync(PreviewClock clock)
    {
        float rate = (float)clock.Rate;
        // A naturally finished clip may still have a short decay. A manual
        // pause must instead freeze both the pose and every active sound.
        bool paused = clock.Paused;
        if (_rate == rate && _paused == paused) return;
        foreach (var voice in _voices)
        {
            if (!GodotObject.IsInstanceValid(voice) || !voice.Call("is_valid").AsBool()) continue;
            if (_rate != rate) voice.Call("set_pitch", rate);
            if (_paused != paused) voice.Call("set_paused", paused);
        }
        _rate = rate;
        _paused = paused;
    }

    internal void Stop()
    {
        // A provider can drop an event while a preview is closing. Still stop
        // and release the other voices before reporting that first error.
        Exception? failure = null;
        foreach (var voice in _voices)
        {
            if (!GodotObject.IsInstanceValid(voice)) continue;
            try
            {
                if (voice.Call("is_valid").AsBool()) voice.Call("stop", 1); // FMOD_STUDIO_STOP_IMMEDIATE
            }
            catch (Exception e) { failure ??= e; }
            try { voice.Dispose(); }
            catch (Exception e) { failure ??= e; }
        }
        _voices.Clear();
        if (failure != null) throw failure;
    }
}
