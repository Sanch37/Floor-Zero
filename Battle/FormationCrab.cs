using System;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Vfx.Backgrounds;

namespace TrainingGround;

internal static partial class BattleRules
{
    // Crusher and Rocket have invisible visuals. Their two hitboxes control
    // different tracks of one Spine node in the original combat background.
    private sealed record CrabBody(NKaiserCrabBossBackground Node, Vector2 Offset)
    {
        internal const float Factor = .45f;
        internal static readonly Rect2 Bounds = new(-524, -284, 1048, 445);
    }

    // A missing secondary controller must never move the host crab.
    internal static Node2D? CrabController(NCombatRoom room, NCreature claw)
    {
        if (claw.Entity.Monster is not (Crusher or Rocket) || claw.Entity.CombatState?.Encounter is not KaiserCrabBoss)
            return null;
        var group = GroupOf(claw.Entity);
        if (PlanFor(claw.Entity) is { } mixed && group != mixed.Host)
            return group?.Body?.Node is { } copy && GodotObject.IsInstanceValid(copy) ? copy : null;
        return room.Background?.GetNodeOrNull<NKaiserCrabBossBackground>("%KaiserCrab");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.SetUpBackground))]
    private static void MoreCrabs(NCombatRoom __instance, Control ____enemyContainer)
    {
        if (!Arena.Active || PlanFor(__instance.CreatureNodes.FirstOrDefault(n => n.Entity.IsEnemy)?.Entity)
            is not { Host.Source: KaiserCrabBoss } plan) return;
        foreach (var group in plan.Groups)
        {
            if (group == plan.Host || group.Source is not KaiserCrabBoss || group.Body != null) continue;
            try
            {
                var original = __instance.Background.GetNode<NKaiserCrabBossBackground>("%KaiserCrab");
                var path = original.SceneFilePath;
                if (string.IsNullOrEmpty(path)) path = "res://scenes/creature_visuals/kaiser_crab_boss_setup.tscn";
                var scene = ResourceLoader.Load<PackedScene>(path);
                var copy = scene.Instantiate<NKaiserCrabBossBackground>();
                var offset = ____enemyContainer.GetGlobalTransform().AffineInverse() * original.GlobalPosition;
                ____enemyContainer.AddChild(copy);
                group.Body = new CrabBody(copy, offset);
                // Both claws cache this same native controller before the first
                // AfterAddedToRoom. Distinct copies must never animate one another.
                foreach (var (claw, _) in group.Members)
                    AccessTools.Field(claw.GetType(), "_background").SetValue(claw, copy);
            }
            catch (Exception e)
            {
                Plugin.Log.Warn("无法单独显示额外的帝王蟹 " + e.Message);
                Arena.Notify(Lang.Text("当前外观无法单独显示额外的帝王蟹"));
            }
        }
        if (plan.Groups.Any(g => g.Body != null)) Layout(__instance, plan);
    }
}
