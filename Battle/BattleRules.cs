using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Formation = System.Collections.Generic.IReadOnlyList<(MegaCrit.Sts2.Core.Models.MonsterModel Monster, string? Slot)>;

namespace TrainingGround;

[HarmonyPatch]
internal static partial class BattleRules
{
    public static bool LockPlayer { get; set; } = true;
    public static bool LockEnemies { get; set; } = true;

    // 在选角后首次访问。只使用实际战斗声明的敌人，排除玩家宠物、废弃占位符和测试类。
    private sealed record Entry(MonsterModel Monster, EncounterModel Encounter, int Size, Opening Rule);
    private static readonly Lazy<Dictionary<ModelId, Entry[]>> Catalog = new(BuildCatalog);
    private static readonly Lazy<MonsterModel[]> Roster = new(() =>
        Catalog.Value.Values.Select(e => e[0].Monster).OrderBy(m => m.Id.Entry, StringComparer.Ordinal).ToArray());

    public static IReadOnlyList<MonsterModel> Monsters => Roster.Value;
    internal static MonsterModel? FindMonster(ModelId id) =>
        Catalog.Value.TryGetValue(id, out var matches) ? matches[0].Monster : null;
    internal static EncounterModel EncounterFor(MonsterModel monster) => Catalog.Value[monster.Id][0].Encounter;
    internal static RoomType Kind(MonsterModel monster) => EncounterFor(monster).RoomType;
    public static bool IsGroup(MonsterModel monster) => Catalog.Value[monster.Id][0].Rule.Group;

    private static Dictionary<ModelId, Entry[]> BuildCatalog()
    {
        var entries = new List<Entry>();
        foreach (var encounter in ModelDb.All.OfType<EncounterModel>().ToArray())
        {
            try
            {
                if (encounter is DeprecatedEncounter || encounter.IsMock ||
                    encounter.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss))
                    continue;
                var monsters = encounter.AllPossibleMonsters.Distinct().ToArray();
                foreach (var m in monsters)
                {
                    if (m is DeprecatedMonster || m.IsMock || !m.IsInteractable)
                        continue;
                    entries.Add(new(m, encounter, monsters.Length, Opening.For(encounter, m, monsters.Length)));
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"无法读取遭遇 {encounter.GetType().Name} 的怪物列表 {ex.Message}");
            }
        }
        // 模组有时也会召唤本体怪物。优先使用怪物自己的遭遇，保留其余候选以备随机队列没有选中它。
        return entries.GroupBy(e => e.Monster.Id).ToDictionary(g => g.Key, g => g
            .OrderByDescending(e => e.Encounter.GetType().Assembly == e.Monster.GetType().Assembly)
            .ThenBy(e => e.Size).ThenByDescending(e => e.Encounter.IsWeak)
            .ThenBy(e => e.Encounter.Id.Entry, StringComparer.Ordinal).ToArray());
    }

    // 只为本次新建的实例改写编队。预加载和 CombatRoom 必须读到同一批可变模型。
    private static readonly ConditionalWeakTable<EncounterModel, Formation> Formations = new();

    [HarmonyPatch(typeof(EncounterModel), nameof(EncounterModel.MonstersWithSlots), MethodType.Getter)]
    [HarmonyPostfix]
    private static void GetFormation(EncounterModel __instance, ref Formation __result)
    {
        if (Arena.Active && Formations.TryGetValue(__instance, out var formation))
            __result = formation;
    }

    // 直接选中幻影或抓取爪时，开场已放在召唤槽。只跳过本场重复添加到同一槽位的动作。
    [HarmonyPatch(typeof(CreatureCmd), nameof(CreatureCmd.Add), new[] { typeof(Creature) })]
    [HarmonyPrefix]
    private static bool AllowSummon(Creature creature, ref Task __result)
    {
        if (!Arena.Active || creature.CombatState is not { } state || state != Arena.Player?.Creature.CombatState)
            return true;
        var source = SummoningGroup(state);
        var target = source?.Pick ?? Arena.Opponent;
        if (target == null || creature.Monster?.Id != target.Id ||
            !(target is EyeWithTeeth or Parafright && creature.SlotName == "illusion" ||
              target.Id.Entry == "THINGS_CAVE_GOD_CAPTIVE_CLAW" && creature.SlotName == "captive_hand") ||
            !state.Enemies.Any(c => c.SlotName == creature.SlotName && c.Monster?.Id == target.Id &&
                (source == null || GroupOf(c) == source)))
            return true;
        __result = Task.CompletedTask;
        return false;
    }

    // 逃跑动作会隐藏模型并离场，单体遭遇还会直接获胜。锁血时保持在场，解锁后即可逃跑。
    [HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.PerformMove))]
    [HarmonyPrefix]
    private static bool AllowMove(MonsterModel __instance, ref Task __result)
    {
        if (!Arena.Active || __instance is not (FatGremlin or ThievingHopper) ||
            __instance.NextMove.Id is not ("FLEE_MOVE" or "ESCAPE_MOVE") ||
            !HealthLock.Protected(__instance.Creature))
            return true;
        __result = Task.CompletedTask;
        return false;
    }

    internal static EncounterModel CreateEncounter(MonsterModel monster, IRunState run)
    {
        var candidates = Catalog.Value[monster.Id];
        Exception? lastError = null;
        foreach (var entry in candidates)
        {
            try
            {
                // 仅对未知的随机编队重抽，使用遭遇自己的随机数，不推进玩家随机数。
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    var encounter = entry.Encounter.ToMutable();
                    if (attempt > 0) encounter.DebugSetRng((ulong)attempt);
                    encounter.GenerateMonstersWithSlots(run);
                    var formation = entry.Rule.Select(encounter, entry.Monster);
                    if (formation == null) continue;
                    if (!ReferenceEquals(formation, encounter.MonstersWithSlots))
                        Formations.Add(encounter, formation);
                    return encounter;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        throw new InvalidOperationException(Lang.Fmt($"未能生成包含 {monster.Id} 的战斗"), lastError);
    }

    public static async Task Enter(MonsterModel monster, EncounterModel? prepared = null)
    {
        var manager = RunManager.Instance;
        if (!Arena.Active || !manager.IsInProgress || Arena.Player is not { } player)
            throw new InvalidOperationException(Lang.Text("训练对局尚未建立"));
        var encounter = prepared ?? CreateFormation(Arena.Lineup, player.RunState);
        using var background = new TrainingBackground(encounter, monster, Arena.Lineup.Count);
        // EnterRoomDebug 已负责退出旧房间、重置战斗、预加载资源和安装新场景。
        var room = await manager.EnterRoomDebug(encounter.RoomType, model: encounter, showTransition: false);
        if (room is not CombatRoom combat)
            throw new InvalidOperationException(Lang.Text("没有进入战斗房间"));

        // 等待怪物及初始能力加载。出牌阶段之前可能需要手动选择遗物效果，不能阻塞该界面。
        var deadline = Time.GetTicksMsec() + 15000;
        while (Arena.Active && ReferenceEquals(Arena.Player, player) && !Arena.Ended)
        {
            if (ReferenceEquals(player.Creature.CombatState, combat.CombatState) && CombatManager.Instance.IsInProgress)
            {
                if (!combat.Enemies.Any(c => c.Monster?.Id == monster.Id))
                    throw new InvalidOperationException(Lang.Fmt($"遭遇未能放置 {monster.Id}"));
                if (Mixed.TryGetValue(encounter, out var lineup))
                {
                    var spawned = combat.Enemies.Select(c => c.Monster).ToHashSet(ReferenceEqualityComparer.Instance);
                    foreach (var (expected, _) in lineup.Members)
                        if (!spawned.Contains(expected))
                            throw new InvalidOperationException(Lang.Fmt($"编队中缺少 {expected.Id.Entry}，请检查该怪物的出场条件"));
                }
                background.Commit();
                return;
            }
            if (!manager.IsInProgress || Time.GetTicksMsec() > deadline)
                throw new InvalidOperationException(Lang.Text("战斗加载未完成"));
            await Arena.NextFrame();
        }
    }
}
