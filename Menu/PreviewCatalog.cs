using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace TrainingGround;

internal static partial class Behaviors
{
    private static bool PreviewVisible(Node2D node)
    {
        if (!GodotObject.IsInstanceValid(node) || !node.IsVisibleInTree() || node.SelfModulate.A <= 0) return false;
        // Replacement skins may leave the original subtree running but suppress
        // its rendering on the parent, without changing the Visible property.
        for (Node? n = node; n != null && n is not NCreature; n = n.GetParent())
            if (n.IsQueuedForDeletion() || n is CanvasItem item && (item.VisibilityLayer == 0 || item.Modulate.A <= 0))
                return false;
        return true;
    }

    private static bool Playable(SpriteFrames frames, string name) =>
        frames.HasAnimation(name) && frames.GetFrameCount(name) > 0 &&
        frames.GetAnimationSpeed(name) is > 0 and < double.PositiveInfinity;

    private static Node2D? PreviewBody(NCreature actor)
    {
        // GetCurrentBody reads a child of Visuals. The provider may be
        // between removing its old root and installing the replacement.
        if (!GodotObject.IsInstanceValid(actor.Visuals) || actor.Visuals.IsQueuedForDeletion()) return null;
        try { return actor.Body; }
        catch (ObjectDisposedException) { return null; }
    }

    private static bool HasIdle(SpriteFrames sheet)
    {
        foreach (string name in sheet.GetAnimationNames())
        {
            string action = name[(name.LastIndexOf('/') + 1)..];
            if ((action.StartsWith("idle", StringComparison.OrdinalIgnoreCase) ||
                 action.Equals("standby", StringComparison.OrdinalIgnoreCase) || action == "待机") &&
                Playable(sheet, name)) return true;
        }
        return false;
    }

    private static PreviewClip[] VisibleRigClips(NCreature actor)
    {
        if (actor.Visuals is not { } visuals || !GodotObject.IsInstanceValid(visuals) ||
            visuals.IsQueuedForDeletion()) return [];
        // A replacement can be a sibling of a still-visible vanilla body.
        // Prefer only explicitly marked skin rigs, never a weapon or VFX rig.
        var skins = visuals.FindChildren("CustomSkinSpine_*", "Node2D", true, false);
        for (int i = skins.Count - 1; i >= 0; --i)
        {
            if (skins[i] is not Node2D node || node.GetClass() != "SpineSprite" || !PreviewVisible(node)) continue;
            try
            {
                if (SpineClips(actor, new MegaSprite(node)) is { Length: > 0 } custom) return custom;
            }
            catch (Exception error) { Plugin.Log.Warn("读取外观动作失败 " + error.GetBaseException().Message); }
        }
        var original = PreviewBody(actor);
        if (original != null && PreviewVisible(original))
        {
            if (visuals.SpineBody is { } spine && GodotObject.IsInstanceValid(spine.BoundObject) &&
                spine.BoundObject == original && SpineClips(actor, spine) is { Length: > 0 } clips)
                return clips;
            if (original is AnimatedSprite2D { SpriteFrames: not null } sprite &&
                SpriteClips(actor, sprite) is { Length: > 0 } frames) return frames;
        }
        var sheets = visuals.FindChildren("*", "AnimatedSprite2D", true, false);
        foreach (var node in sheets)
        {
            if (node is not AnimatedSprite2D { SpriteFrames: { } sheet } anim || node == original ||
                !PreviewVisible(anim) || !(node.GetParent() == visuals ||
                GodotObject.IsInstanceValid(original) && original!.IsAncestorOf(node)) || !HasIdle(sheet)) continue;
            if (SpriteClips(actor, anim) is { Length: > 0 } found) return found;
        }
        return [];
    }

    private static PreviewClip[] SpriteClips(NCreature actor, AnimatedSprite2D sprite)
    {
        var sheet = sprite.SpriteFrames!;
        return MainClips(sheet.GetAnimationNames().Where(name => Playable(sheet, name)),
            sprite.Animation.ToString(), (parts, _) => new SpriteTrack(actor, parts, sprite));
    }

    private static PreviewClip[] SpineClips(NCreature actor, MegaSprite sprite)
    {
        var data = sprite.GetSkeleton()?.GetData();
        if (data == null) return [];
        // As in MegaSkeletonDataResource.GetAnimationNames, release transient
        // Spine wrappers on this thread. Discard placeholders with no timeline.
        var lengths = new Dictionary<string, double>(StringComparer.Ordinal);
        using var native = data.BoundObject.Call("get_animations");
        using var animations = native.AsGodotArray();
        for (int i = 0; i < animations.Count; i++)
        {
            using var item = animations[i];
            using var animation = new MegaAnimation(item);
            float seconds = animation.GetDuration();
            if (float.IsFinite(seconds) && seconds > 0) lengths[animation.GetName()] = seconds;
        }
        string? current = sprite.TryGetAnimationState()?.GetCurrentAnimationName();
        return MainClips(lengths.Keys, current, (parts, isolated) => isolated
            ? new SpineCopyTrack(actor, parts, sprite, data, parts.Select(id => lengths[id]).ToArray())
            : new SpineTrack(actor, parts[0], sprite));
    }

    private static string PosePrefix(string? name)
    {
        if (name == null) return "";
        if (name.StartsWith("站姿/", StringComparison.Ordinal)) return "站姿/";
        if (name.StartsWith("跪姿/", StringComparison.Ordinal)) return "跪姿/";
        return name.StartsWith("趴姿/", StringComparison.Ordinal) ? "趴姿/" : "";
    }

    private static bool PoseChanged(string? active, string target) =>
        PosePrefix(active) is { Length: > 0 } pose && pose != PosePrefix(target);

    // These are full alternate deaths in the combat rigs. Their names do not
    // authorize entering the actual monster's corresponding state.
    private static string? DeathVariant(string key) => key switch
    {
        "die_devouring" => Lang.Text("吞噬中死亡"), "die_empty" => Lang.Text("空弩死亡"), "die_puffed" => Lang.Text("膨胀时死亡"),
        "die_burnt" => Lang.Text("烧焦后死亡"), "die_curled" => Lang.Text("蜷缩时死亡"), "die_flying" => Lang.Text("飞行中死亡"),
        "die_intangible" => Lang.Text("无实体死亡"), "die_naked" => Lang.Text("脱壳后死亡"), "die_intro" => Lang.Text("登场时死亡"),
        "die_buffed" => Lang.Text("强化后死亡"), "egg_die" => Lang.Text("蛋形态死亡"), "hidden_die" => Lang.Text("潜伏时死亡"),
        "plow_end_die" => Lang.Text("冲撞后死亡"), _ => null
    };

    // Avoid surfacing secondary tracks, state transitions, rig controls or
    // fragments of a scripted action just because their names contain "attack".
    private static bool Standalone(string key)
    {
        if (key is "low_health_loop" or "relaxed_loop" || key.StartsWith("idle_loop", StringComparison.Ordinal))
            return true;
        if (key is "default" or "animation" or "none" or "empty" or "null" or "sleep" or "stun" or
            "wither" or "flee" or "burrow" or "unburrow" or "curl" or "uncurl" or "take_off" or
            "wake_up" or "wind_up" or "knockout1" or "knockout2" or "regenerate" or "explode") return false;
        foreach (string word in key.Split('_', '/', '.', ' '))
        {
            int length = word.Length;
            while (length > 0 && char.IsAsciiDigit(word[length - 1])) length--;
            if (word[..length] is
                "start" or "end" or "finish" or "intro" or "outro" or "enter" or "exit" or
                "die" or "dead" or "death" or "loop" or "transition" or "transform" or "phase" or
                "setup" or "reset" or "pose" or "state" or "stance" or "bind" or "test" or "debug" or "wip" or "event" or
                "noneed" or "unused" or "ignore" or "弃用" or "废弃" or
                "fx" or "vfx" or "sfx" or "sound" or "effect" or "overlay" or "layer" or "slot" or
                "hide" or "showbody" or "invisible" or "spawn" or "respawn" or "revive" or "hatch" or
                "remove" or "despawn" or "disappear" or "vanish" or "flee") return false;
        }
        return key.Any(char.IsLetter) && !key.Contains("死亡", StringComparison.Ordinal);
    }

    private static PreviewClip[] MainClips(IEnumerable<string> source, string? current,
        Func<string[], bool, PreviewTrack> create)
    {
        string pose = PosePrefix(current);
        var clips = new List<PreviewClip>();
        var names = source.Where(id => !string.IsNullOrWhiteSpace(id) && !id.StartsWith('_') &&
            !id.Any(char.IsControl) && !id.Split('/').Any(part => part.ToLowerInvariant() is
                "ignore" or "qiyong" or "unused" or "internal" or "test" or "debug" or "wip" or "noneed" or "弃用" or "废弃"))
            .Distinct().ToArray();
        // With only a resource swap the posture controller may be unavailable.
        // Use the standing rig on an isolated copy if no pose is active.
        if (pose == "" && names.Any(id => PosePrefix(id) != ""))
            pose = names.Contains("站姿/idle_loop") ? "站姿/" : PosePrefix(names.First(id => PosePrefix(id) != ""));
        if (pose != "") names = names.Where(id => id.StartsWith(pose, StringComparison.Ordinal)).ToArray();
        foreach (var group in names.GroupBy(id => id[..(id.LastIndexOf('/') + 1)]))
        {
            string Key(string id) => id[group.Key.Length..].ToLowerInvariant().Replace('-', '_');
            var ids = group.ToLookup(Key);
            foreach (string id in group)
            {
                string key = Key(id);
                if (key.Length == 0 || key[0] == '_') continue;
                var (title, kind) = Describe(id);
                bool isolated = pose != "" || title == null || key is "shoot" or "shoot_heavy" or "walk";
                string[] parts = [id];
                if (kind == Motion.Death || key is "die_start" or "death_start" ||
                    key == "wither" && ids.Contains("dead_loop"))
                {
                    string root = key.StartsWith("death", StringComparison.Ordinal) ? "death" : "die";
                    if (key == root && ids.Contains(root + "_start")) continue;
                    var sequence = new List<string> { id };
                    if (key.EndsWith("_start", StringComparison.Ordinal) && ids[root].FirstOrDefault() is { } main)
                        sequence.Add(main);
                    if ((ids[root + "_loop"].FirstOrDefault() ?? ids["dead_loop"].FirstOrDefault()) is { } tail)
                        sequence.Add(tail); // One traversal, never an indefinite death state.
                    if (ids[root + "_end"].FirstOrDefault() is { } end) sequence.Add(end);
                    if (sequence.Count == 1 && key.EndsWith("_start", StringComparison.Ordinal)) continue;
                    parts = sequence.ToArray();
                    (title, kind) = (Lang.Text("死亡演出"), Motion.Death);
                }
                else if (DeathVariant(key) is { } variant) (title, kind) = (variant, Motion.Death);
                else if (!Standalone(key) || title == null && group.Key != pose) continue;
                clips.Add(new PreviewClip(id, title ?? id, kind, () => create(parts, isolated || kind == Motion.Death)));
            }
        }
        return clips.OrderBy(a => Lang.Source(a.Title) switch { "攻击" => 0, "受击" => 1, "施法" => 2,
            "待机" or "放松" or "低生命待机" => 4, _ => 3 })
            .ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
    }
}
