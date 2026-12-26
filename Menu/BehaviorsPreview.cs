using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static partial class Behaviors
{
    // Resolve the actual skin at display and playback time. The same character
    // can switch skeletons and animation names without changing its combat model.
    private sealed record PreviewClip(string Id, string Title, Motion Kind, Func<PreviewTrack> Create);

    private enum Motion { None, Strike, Heavy, Double, Bite, Punch, Shiv, Hurt, Block, Cast, Buff, Roar, Death }

    private static string? ClipName(string name) => Describe(name).Title;

    private static (string? Title, Motion Kind) Describe(string name)
    {
        string key = name.Split('/')[^1].ToLowerInvariant().Replace('-', '_');
        if (key.EndsWith("_loop") && key is not ("idle_loop" or "low_health_loop" or "relaxed_loop"))
            return default;
        return key switch
        {
            "attack_heavy" or "heavy_attack" or "重击" => (Lang.Text("重击"), Motion.Heavy),
            "attack_double" or "double_attack" or "连击" => (Lang.Text("连击"), Motion.Double),
            "shoot" => (Lang.Text("射击"), Motion.Strike),
            "shoot_heavy" => (Lang.Text("重射"), Motion.Heavy),
            "walk" => (Lang.Text("行走"), Motion.None),
            "hurt" or "hit" or "damage" or "behit" or "be_hit" or "受击" or "受伤" => (Lang.Text("受击"), Motion.Hurt),
            "show" => (Lang.Text("展示"), Motion.None),
            "blink" => (Lang.Text("眨眼"), Motion.None),
            "idle_action" => (Lang.Text("待机动作"), Motion.None),
            "idle_backup" => (Lang.Text("备用待机"), Motion.None),
            // Only standalone clips. A death loop or a scripted phase change
            // must never enter the live creature's death state machine.
            "die" or "death" or "死亡" or "死亡演出" => (Lang.Text("死亡演出"), Motion.Death),
            "power" or "power_up" or "powerup" or "强化" => (Lang.Text("强化"), Motion.Buff),
            "shiv" or "小刀" => (Lang.Text("小刀"), Motion.Shiv),
            "low_health_loop" => (Lang.Text("低生命待机"), Motion.None),
            "relaxed_loop" => (Lang.Text("放松"), Motion.None),
            "block" or "defend" or "guard" or "防御" => (Lang.Text("防御"), Motion.Block),
            "taunt" or "挑衅" => (Lang.Text("挑衅"), Motion.Roar),
            "roar" or "咆哮" => (Lang.Text("咆哮"), Motion.Roar),
            "bite" or "撕咬" => (Lang.Text("撕咬"), Motion.Bite),
            "slash" or "斩击" => (Lang.Text("斩击"), Motion.Strike),
            "punch" or "挥拳" => (Lang.Text("挥拳"), Motion.Punch),
            _ when key.Contains("attack") || key == "攻击" => (Lang.Text("攻击"), Motion.Strike),
            _ when key.StartsWith("hit_") || key.Contains("hurt") => (Lang.Text("受击"), Motion.Hurt),
            _ when key.Contains("cast") || key.Contains("spell") || key == "施法" => (Lang.Text("施法"), Motion.Cast),
            _ when key.StartsWith("skill") || key == "技能" => (Lang.Text("技能"), Motion.Cast),
            _ when key.StartsWith("power") || key.StartsWith("buff") => (Lang.Text("强化"), Motion.Buff),
            _ when key.StartsWith("special") => (Lang.Text("特殊动作"), Motion.Cast),
            _ when key.StartsWith("idle") || key == "待机" => (Lang.Text("待机"), Motion.None),
            _ => default
        };
    }

    private static PreviewClip[] Clips(NCreature body)
    {
        try
        {
            if (!Live(body)) return [];
            if (MonsterSkinClips(body) is { } special) return special;
            if (SoloveyPreview.Find(body) is { } solovey)
                return Collect(solovey.Clips, SoloveyPreview.DescribeClip, solovey.Create);
            if (YunaPreview.Find(body) is { } yuna)
                return Collect(yuna.Clips, YunaPreview.DescribeClip, yuna.Create);
            if (body.Visuals?.GetNodeOrNull<AnimatedSprite2D>("AllialFakeMerchantCombatVisual/AnimatedSprite2D")
                is { SpriteFrames: { } merchantFrames } merchant && PreviewVisible(merchant) &&
                merchantFrames.HasAnimation("combat_loop"))
                return Collect(new[] { "combat_loop", "default" }.Where(id => Playable(merchantFrames, id)),
                    id => (id == "combat_loop" ? Lang.Text("战斗待机") : Lang.Text("完整展示"), Motion.None),
                    id => new SpriteTrack(body, [id], merchant));
            if (body.Body is { } original && PreviewVisible(original))
            {
                if (body.Visuals?.SpineBody is { } spine && GodotObject.IsInstanceValid(spine.BoundObject) &&
                    spine.BoundObject == original && SpineClips(body, spine) is { Length: > 0 } clips)
                    return clips;
                if (original is AnimatedSprite2D { SpriteFrames: not null } sprite)
                    return SpriteClips(body, sprite);
            }
            // Some skins replace the body with a sibling. Limit discovery to
            // the displayed skin to avoid targeting a weapon or particle rig.
            if (body.Visuals is { } visuals)
            {
                foreach (var node in visuals.FindChildren("*", "Node2D", true, false).OfType<Node2D>())
                {
                    if (!PreviewVisible(node)) continue;
                    if (node.GetClass() == "SpineSprite" && node.Name.ToString().StartsWith("CustomSkinSpine_", StringComparison.Ordinal))
                    {
                        var skin = new MegaSprite(node);
                        if (SpineClips(body, skin) is { Length: > 0 } found) return found;
                    }
                    if (node is AnimatedSprite2D { SpriteFrames: { } sheet } anim &&
                        (body.Body?.IsAncestorOf(node) == true || node.GetParent() == visuals) &&
                        sheet.GetAnimationNames().Any(name => name.StartsWith("idle", StringComparison.OrdinalIgnoreCase)))
                        return SpriteClips(body, anim);
                }
            }
        }
        catch (Exception error) { Plugin.Log.Warn("读取外观动作失败 " + error.GetBaseException().Message); }
        return [];

        static PreviewClip[] Collect(IEnumerable<string> names, Func<string, (string? Title, Motion Kind)> describe,
            Func<string, PreviewTrack> create) => names.Distinct().Select(id => (Id: id, Label: describe(id)))
                .Where(a => a.Label.Title != null)
                .Select(a => new PreviewClip(a.Id, a.Label.Title!, a.Label.Kind, () => create(a.Id))).ToArray();

    }

    private static PreviewPlayer? _preview;
    internal static bool Previewing => _preview != null;

    internal static void OpenPreview()
    {
        if (Blocked || !Ready() || NCombatRoom.Instance is not { } room)
        {
            Arena.Notify(Lang.Text("请在出牌阶段等待动作结算完毕"));
            return;
        }
        var actors = room.CreatureNodes.Where(Live)
            .OrderBy(body => body.Entity.IsEnemy ? 2 : body.Entity == Arena.Player?.Creature ? 0 : 1)
            .ThenBy(body => body.GlobalPosition.X).ToArray();
        if (actors.Length == 0) return;
        var view = new PreviewPlayer(actors);
        OpenPanel(view.Surface);
        _preview = view;
        view.Surface.TreeExiting += () => { if (_preview == view) EndPreview(); };
        view.WatchFocus();
        view.Layout();
    }

    internal static void EndPreview()
    {
        var view = _preview;
        if (view == null) return;
        _preview = null;
        view.Close();
        Presentation.RestoreUi();
    }

    internal static bool PlaybackKey(InputEventKey key) => _preview?.KeyPress(key) == true;

    internal static void TickPreview()
    {
        if (_preview == null) return;
        try
        {
            if (Arena.Ready && !GameBlocked && _preview.Update()) return;
        }
        catch (Exception e) { Plugin.Log.Warn("动作预览已停止 " + e); }
        ClosePanel();
    }
}
