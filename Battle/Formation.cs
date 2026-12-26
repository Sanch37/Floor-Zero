using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Formation = System.Collections.Generic.IReadOnlyList<(MegaCrit.Sts2.Core.Models.MonsterModel Monster, string? Slot)>;

namespace TrainingGround;

internal static partial class BattleRules
{
    // Count choices, including duplicates, before native encounters add their partners.
    internal const int MaxPicks = 5;
    internal static string LineupLimit => Lang.Fmt($"编队最多选择 {MaxPicks} 个对手");

    // A pick is a fresh native encounter, even when the same monster was picked twice.
    // Keep its mutable instances, controller links and logical slot names intact.
    private sealed class Group(MonsterModel pick, EncounterModel source, Formation members)
    {
        internal MonsterModel Pick { get; } = pick;
        internal EncounterModel Source { get; } = source;
        internal Formation Members { get; } = members;
        internal CrabBody? Body { get; set; }

        internal bool FixedBackdrop => RequiresBackdrop(Source);

        internal int Priority => Source is KaiserCrabBoss ? 100 : FixedBackdrop ? 80 :
            (Source.RoomType == RoomType.Boss ? 40 : Source.RoomType == RoomType.Elite ? 10 : 0)
            + (Source.HasScene ? 20 : 0);
    }

    // These encounters put parts of the boss or its attack tracks in the scenery.
    private static bool RequiresBackdrop(EncounterModel source) => source is KaiserCrabBoss || source.Id.Entry is
        "THINGS_ABYSSAL_INKMAW_BOSS_ENCOUNTER" or "THINGS_CAVE_GOD_BOSS_ENCOUNTER" or
        "THINGS_CORSAIR_GALLEON_ENCOUNTER" or "THINGS_SUN_AND_MOON_BOSS_ENCOUNTER";

    private sealed record Lineup(Group Host, Group[] Groups, Formation Members);
    private static readonly ConditionalWeakTable<EncounterModel, Lineup> Mixed = new();
    private static readonly ConditionalWeakTable<MonsterModel, Group> Origins = new();

    private static Group? GroupOf(Creature creature) =>
        creature.Monster is { } monster && Origins.TryGetValue(monster, out var group) ? group : null;

    // Monster IDs and marker names may repeat. The ordered picks and the original
    // member instances are the only stable correspondence across a rematch.
    internal readonly record struct Seat(int Pick, int Member, string Monster, string? Slot);

    internal static Seat? InitialSeat(Creature creature)
    {
        if (creature.Monster is not { } monster || creature.CombatState?.Encounter is not { } encounter)
            return null;
        var group = GroupOf(creature);
        int pick = 0;
        if (Mixed.TryGetValue(encounter, out var plan))
        {
            if (group == null || (pick = Array.IndexOf(plan.Groups, group)) < 0) return null;
        }
        var members = group?.Members ?? encounter.MonstersWithSlots;
        for (int i = 0; i < members.Count; ++i)
            if (ReferenceEquals(members[i].Monster, monster))
                return new Seat(pick, i, monster.Id.Entry, members[i].Slot);
        return null; // Summons can move, but their positions only belong to this fight.
    }

    internal static bool SceneControlsPosition(Creature creature)
    {
        // Moving just an invisible hitbox would detach it from the background
        // animation. This also applies to single encounters, which have no Group.
        if (creature.Monster is Crusher or Rocket) return true;
        if (creature.Monster is not { } monster) return true;
        var id = monster.Id.Entry;
        return id.StartsWith("THINGS_HUMAN_FACE_TOWER_", StringComparison.Ordinal) ||
            id.StartsWith("THINGS_ABYSSAL_", StringComparison.Ordinal) && id.EndsWith("_TENTACLE", StringComparison.Ordinal) ||
            id is "THINGS_ABYSSAL_INKMAW" or "THINGS_CAVE_GOD_BODY" or "THINGS_CAVE_GOD_LEFT_HAND" or
                "THINGS_CAVE_GOD_RIGHT_HAND" or "THINGS_CAVE_GOD_CAPTIVE_CLAW" or "THINGS_CORSAIR_GALLEON" or
                "THINGS_CORSAIR_ZIPLINE" or "THINGS_SUN_CELESTIAL" or "THINGS_MOON_CELESTIAL" or "THINGS_ECLIPSE_CELESTIAL";
    }

    internal static void ValidatePicks(IReadOnlyList<MonsterModel> picks)
    {
        if (picks.Count == 0) throw new InvalidOperationException(Lang.Text("请至少选择一只怪物"));
        if (picks.Count > MaxPicks) throw new InvalidOperationException(LineupLimit);
        if (!Arena.Active) throw new InvalidOperationException(Lang.Text("请先进入训练场"));
        for (int i = 0; i < picks.Count; i++)
            if (picks[i] is not { } pick || !Catalog.Value.ContainsKey(pick.Id))
                throw new InvalidOperationException(Lang.Fmt($"第 {i + 1} 项怪物不可用，请检查所需模组是否启用"));
    }

    internal static EncounterModel CreateFormation(IReadOnlyList<MonsterModel> picks, IRunState run)
    {
        ValidatePicks(picks);
        var groups = new Group[picks.Count];
        var combined = new List<(MonsterModel Monster, string? Slot)>();
        var instances = new HashSet<MonsterModel>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < picks.Count; i++)
        {
            var pick = picks[i];
            try
            {
                var encounter = CreateEncounter(pick, run);
                if (picks.Count == 1) return encounter;
                var part = encounter.MonstersWithSlots;
                if (!part.Any(pair => pair.Item1.Id == pick.Id))
                    throw new InvalidOperationException(Lang.Text("原生编队没有生成目标"));
                var slots = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (monster, slot) in part)
                {
                    if (!monster.IsMutable || !instances.Add(monster))
                        throw new InvalidOperationException(Lang.Text("原生遭遇重复使用了同一只怪物实例"));
                    if (slot != null && (!encounter.HasScene || string.IsNullOrWhiteSpace(slot) || !slots.Add(slot)))
                        throw new InvalidOperationException(Lang.Fmt($"原生编队的槽位 {slot} 无效或重复"));
                    combined.Add((monster, slot));
                }
                groups[i] = new Group(pick, encounter, part);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(Lang.Fmt($"第 {i + 1} 项「{SelectionUi.NameOf(pick)}」无法出场，{ex.Message}"), ex);
            }
        }

        var host = groups.MaxBy(group => group.Priority)!;
        var lineup = new Lineup(host, groups, combined);
        foreach (var group in groups)
        {
            Mixed.Add(group.Source, lineup);
            foreach (var (monster, _) in group.Members) Origins.Add(monster, group);
        }
        Formations.Remove(host.Source);
        Formations.Add(host.Source, combined);
        return host.Source;
    }

    // GetAssetPaths already walks all starting monsters via MonstersWithSlots.
    // Some encounters also declare separate assets for summons or effects.
    [HarmonyPostfix, HarmonyPatch(typeof(EncounterModel), nameof(EncounterModel.GetAssetPaths))]
    private static void IncludeExtraAssets(EncounterModel __instance, ref IEnumerable<string> __result)
    {
        if (!Arena.Active || !Mixed.TryGetValue(__instance, out var plan) || plan.Host.Source != __instance) return;
        __result = __result.Union(plan.Groups.Where(g => g != plan.Host)
            .SelectMany(g => g.Source.ExtraAssetPaths), StringComparer.Ordinal);
    }

    // Sorting all creatures against one encounter's slots destroys insertion order:
    // unrelated and duplicate encounters can both have a slot called "first".
    [HarmonyPrefix, HarmonyPatch(typeof(CombatState), nameof(CombatState.SortEnemiesBySlotName))]
    private static bool PreservePickOrder(CombatState __instance) =>
        !Arena.Active || __instance.Encounter is not { } encounter || !Mixed.TryGetValue(encounter, out _);

    private static Group? SummoningGroup(ICombatState state)
    {
        if (state.Encounter is not { } encounter || !Mixed.TryGetValue(encounter, out _)) return null;
        foreach (var enemy in state.Enemies)
            if (enemy.Monster?.IsPerformingMove == true) return GroupOf(enemy);
        return null;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(CombatState), nameof(CombatState.AddCreature))]
    private static void TrackSummoned(CombatState __instance, Creature creature)
    {
        if (!Arena.Active || !creature.IsEnemy || creature.Monster is not { } monster ||
            Origins.TryGetValue(monster, out _) || SummoningGroup(__instance) is not { } origin) return;
        Origins.Add(monster, origin);
    }

    // Ovicopter and the rats enumerate Slots directly instead of calling GetNextSlot.
    // Supply their source only while executing the corresponding move. Other checks
    // (preloading, camera, room setup and combat initialization) see the host.
    [HarmonyPostfix, HarmonyPatch(typeof(CombatState), nameof(CombatState.Encounter), MethodType.Getter)]
    private static void SourceDuringSummon(CombatState __instance, ref EncounterModel? __result)
    {
        if (!Arena.Active || __result == null || !Mixed.TryGetValue(__result, out _)) return;
        foreach (var enemy in __instance.Enemies)
        {
            if (enemy.Monster is not { IsPerformingMove: true } actor) continue;
            if ((actor is Ovicopter or TwoTailedRat || actor.Id.Entry.StartsWith("THINGS_", StringComparison.Ordinal)) &&
                GroupOf(enemy) is { } group && group.Source.HasScene)
                __result = group.Source;
            break;
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(EncounterModel), nameof(EncounterModel.GetNextSlot))]
    private static bool UseSummonerSlots(ICombatState combatState, ref string __result)
    {
        if (!Arena.Active || SummoningGroup(combatState) is not { } source) return true;
        __result = source.Source.Slots.FirstOrDefault(slot =>
            combatState.Enemies.All(c => c.SlotName != slot || GroupOf(c) != source), string.Empty);
        return false;
    }

    // Each segment searches for an unused *even* HP value in a very small range.
    // Looking at other copies can exhaust the range and hang its AfterAddedToRoom.
    // Its reattachment and joint attack also need exactly the same three segments.
    [HarmonyPostfix, HarmonyPatch(typeof(CombatState), nameof(CombatState.GetTeammatesOf))]
    private static void RelatedSegments(Creature creature, ref IReadOnlyList<Creature> __result)
    {
        if (!Arena.Active || creature.Monster is not DecimillipedeSegment || GroupOf(creature) is not { } group) return;
        __result = __result.Where(c => GroupOf(c) == group).ToArray();
    }

    // The native queen takes the first amalgam in the entire combat. With multiple
    // queens each must react to her own companion, even if another one dies first.
    [HarmonyPrefix, HarmonyPatch(typeof(Queen), "Amalgam", MethodType.Setter)]
    private static void OwnAmalgam(Queen __instance, ref Creature? value)
    {
        if (!Arena.Active || value == null || !Origins.TryGetValue(__instance, out var group)) return;
        value = group.Members.FirstOrDefault(m => m.Monster is TorchHeadAmalgam).Monster?.Creature ?? value;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Queen), nameof(Queen.AfterDeath))]
    private static bool IgnoreUnrelatedAmalgam(Queen __instance, Creature creature, ref System.Threading.Tasks.Task __result)
    {
        if (!Arena.Active || creature.Monster is not TorchHeadAmalgam ||
            !Origins.TryGetValue(__instance, out var group) || GroupOf(creature) == group) return true;
        __result = System.Threading.Tasks.Task.CompletedTask;
        return false;
    }
}
