using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace TrainingGround;

internal static partial class BattleRules
{
    private static readonly PropertyInfo SlotContainer = AccessTools.Property(typeof(NCombatRoom), "EncounterSlots");

    private static Lineup? PlanFor(Creature? creature) =>
        Arena.Active && creature?.CombatState?.Encounter is { } encounter && Mixed.TryGetValue(encounter, out var plan)
            ? plan : null;

    // AddCreature resolves the marker immediately, *before* the batch position pass.
    // Retain native marker nodes including reserved summon slots. Foreign encounters
    // keep their own logical names; markers only seed positions until Layout runs.
    [HarmonyPrefix, HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.AddCreature))]
    private static void EnsureMarker(NCombatRoom __instance, Creature creature, Control ____enemyContainer)
    {
        if (!Arena.Active || !creature.IsEnemy || creature.SlotName is not { } slot || PlanFor(creature) == null) return;
        if (string.IsNullOrEmpty(slot)) { creature.SlotName = null; return; }
        var markers = (Control?)SlotContainer.GetValue(__instance);
        if (markers == null)
        {
            markers = new Control { Name = "TrainingSlots", MouseFilter = Control.MouseFilterEnum.Ignore };
            ____enemyContainer.AddChild(markers);
            SlotContainer.SetValue(__instance, markers);
        }
        if (markers.GetNodeOrNull<Marker2D>(slot) != null) return;
        var marker = new Marker2D { Name = slot, Position = new Vector2(360, 200) - markers.Position };
        markers.AddChild(marker);
    }

    // A mixed room can contain both slotted and free-standing units. The stock
    // passes assume every creature uses the same scheme; layout after randomization.
    [HarmonyPrefix, HarmonyPatch(typeof(NCombatRoom), "PositionCreaturesWithSlots")]
    private static bool MixedSlots(List<NCreature> creatures) =>
        !Arena.Active || PlanFor(creatures.FirstOrDefault()?.Entity) == null;

    [HarmonyPrefix, HarmonyPatch(typeof(NCombatRoom), "PositionEnemies")]
    private static bool MixedAutomatic(List<NCreature> creatures) =>
        !Arena.Active || PlanFor(creatures.FirstOrDefault()?.Entity) == null;

    // StageView temporarily restores the unzoomed camera in its earlier prefix.
    [HarmonyPrefix, HarmonyPriority(Priority.Last), HarmonyPatch(typeof(NCombatRoom), "AdjustCreatureScaleForAspectRatio")]
    private static bool FitMixedRoom(NCombatRoom __instance, Control ____enemyContainer)
    {
        if (!Arena.Active || PlanFor(__instance.CreatureNodes.FirstOrDefault(n => n.Entity.IsEnemy)?.Entity)
            is not { } plan) return true;
        ____enemyContainer.Position = __instance.SceneContainer.Size * 0.5f;
        ____enemyContainer.Scale = Vector2.One;
        Layout(__instance, plan);
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.AddCreature))]
    private static void FitSummon(NCombatRoom __instance, Creature creature)
    {
        // Initial AddCreature calls happen before _Ready finishes and before
        // SetUpCombat. Only live reinforcements need an immediate reflow here.
        if (Arena.Active && creature.IsEnemy && PlanFor(creature) is { } plan && __instance.IsNodeReady())
            Layout(__instance, plan);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.RemoveCreatureNode))]
    private static void FitRemaining(NCombatRoom __instance, NCreature node)
    {
        if (!Arena.Active || !node.Entity.IsEnemy || !__instance.IsNodeReady()) return;
        if (PlanFor(__instance.CreatureNodes.FirstOrDefault(n => n.Entity.IsEnemy)?.Entity) is { } plan)
            Layout(__instance, plan);
    }

    private static void Layout(NCombatRoom room, Lineup plan)
    {
        var host = plan.Host;
        var movable = new List<NCreature>();
        var claws = new Dictionary<CrabBody, List<NCreature>>();
        foreach (var node in room.CreatureNodes)
        {
            if (!node.Entity.IsEnemy) continue;
            var group = GroupOf(node.Entity);
            if (host.FixedBackdrop && group == host) continue;
            if (group?.Body is { } crab)
            {
                if (!claws.TryGetValue(crab, out var pair)) claws.Add(crab, pair = new());
                pair.Add(node);
                if (pair.Count > 1) continue;
            }
            movable.Add(node);
        }
        foreach (var group in plan.Groups)
            if (group.Body is { } body && !claws.ContainsKey(body)) body.Node.Visible = false;
        if (movable.Count == 0) return;

        // Work in unzoomed enemy-container coordinates, never multiply an
        // already-scaled node. The full NCreature includes its hitbox, intents,
        // powers and health bar. Native body animation scale stays independent.
        float camera = Math.Max(.1f, host.Source.GetCameraScaling());
        var offset = host.Source.GetCameraOffset();
        var half = room.Size * .5f;
        if (half.X < 340 || half.Y < 290) half = new Vector2(960, 540);
        var left = host.FixedBackdrop ? -half.X * .72f : -55f;
        var right = half.X - 108;
        var top = -half.Y + 150;
        var bottom = host.FixedBackdrop ? -110f : half.Y - 244;
        var area = new Rect2((new Vector2(left, top) - offset) / camera,
            new Vector2(right - left, Math.Max(110, bottom - top)) / camera);
        var boxes = new Rect2[movable.Count];
        for (int i = 0; i < boxes.Length; i++)
        {
            var body = movable[i];
            if (GroupOf(body.Entity)?.Body != null)
            {
                boxes[i] = CrabBody.Bounds;
                continue;
            }
            var rect = body.Hitbox.GetRect();
            float x0 = Math.Min(-96, rect.Position.X) - 15;
            float x1 = Math.Max(96, rect.End.X) + 15;
            float y0 = Math.Min(Math.Min(rect.Position.Y, -80), body.IntentContainer.Position.Y) - 48;
            float y1 = Math.Max(0, rect.End.Y) + 97;
            boxes[i] = new Rect2(x0, y0, x1 - x0, y1 - y0);
        }
        var (scale, feet) = PackFormation(boxes, area);
        for (int i = 0; i < movable.Count; i++)
        {
            if (GroupOf(movable[i].Entity)?.Body is { } crab && SlotContainer.GetValue(room) is Control slots)
            {
                float factor = CrabBody.Factor * scale;
                crab.Node.Scale = Vector2.One * factor;
                crab.Node.Position = feet[i] + crab.Offset * factor;
                foreach (var claw in claws[crab])
                {
                    var marker = slots.GetNode<Marker2D>(claw.Entity.SlotName!);
                    claw.Scale = Vector2.One * factor;
                    claw.Position = feet[i] + (slots.Position + marker.Position) * factor;
                }
                FormationEditor.AfterCrabPlacement(crab.Node, claws[crab]);
                continue;
            }
            movable[i].Scale = Vector2.One * scale;
            movable[i].Position = feet[i];
            FormationEditor.AfterPlacement(movable[i]);
        }
        room.UpdateCreatureNavigation();
    }

    // Keep pick order within rows. Varying body heights share a baseline, with
    // independent headroom and footroom so the next row cannot cover the HP bar.
    private static (float Scale, Vector2[] Feet) PackFormation(Rect2[] boxes, Rect2 area)
    {
        if (boxes.Length == 0) return (1, []);
        var rows = new List<(int End, float Width, float Above, float Below)>();
        float Fit(float scale)
        {
            rows.Clear();
            float total = 0, width = 0, above = 0, below = 0;
            for (int i = 0; i < boxes.Length; i++)
            {
                var box = boxes[i];
                if (box.Size.X * scale > area.Size.X) return float.PositiveInfinity;
                if ((width + box.Size.X) * scale > area.Size.X)
                {
                    rows.Add((i, width, above, below));
                    total += above + below;
                    width = above = below = 0;
                }
                width += box.Size.X;
                above = Math.Max(above, -box.Position.Y);
                below = Math.Max(below, box.End.Y);
            }
            rows.Add((boxes.Length, width, above, below));
            return (total + above + below) * scale;
        }

        float scale = 1;
        if (Fit(1) > area.Size.Y)
        {
            float lo = 0, hi = 1;
            for (int iteration = 0; iteration < 22; iteration++)
            {
                float mid = (lo + hi) * .5f;
                if (Fit(mid) <= area.Size.Y) lo = mid;
                else hi = mid;
            }
            scale = lo;
        }
        float y = area.End.Y - Fit(scale);
        var feet = new Vector2[boxes.Length];
        int index = 0;
        foreach (var row in rows)
        {
            float x = area.Position.X + .5f * (area.Size.X - row.Width * scale);
            y += row.Above * scale;
            while (index < row.End)
            {
                var box = boxes[index];
                feet[index++] = new Vector2(x - box.Position.X * scale, y);
                x += box.Size.X * scale;
            }
            y += row.Below * scale;
        }
        return (scale, feet);
    }
}
