using System;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.ValueProps;

namespace TrainingGround;

/// <summary>只保护当前训练战斗中的玩家和敌方。友方召唤物仍走原有的承伤与复活逻辑。</summary>
[HarmonyPatch]
internal static class HealthLock
{
    internal static bool Protected(Creature target)
    {
        if (!Arena.Active || target.IsDead || target.CombatState is null)
            return false;

        var player = Arena.Player?.Creature;
        if (!ReferenceEquals(player?.CombatState, target.CombatState))
            return false;

        if (ReferenceEquals(player, target))
            return BattleRules.LockPlayer;

        // 自爆是气弹唯一的行动。让它正常退场，避免占住召唤槽并进入不存在的下一招。
        return BattleRules.LockEnemies && target.IsEnemy &&
               target.Monster is not GasBomb { IsPerformingMove: true };
    }

    // 在格挡和伤害修正之后限制扣血量。试算和实际写入走同一条路径，
    // 让游戏按真实损失生成伤害数字、受击和 HP 变化触发器。
    [HarmonyPatch(typeof(Creature), nameof(Creature.LoseHpInternal))]
    [HarmonyPrefix]
    private static void LimitDamage(Creature __instance, ref decimal amount)
    {
        if (Protected(__instance) && amount >= __instance.CurrentHp)
            amount = __instance.CurrentHp - 1;
    }

    // 已剩 1 HP 时，实际损失为 0。只为确实打到目标的攻击补放受击表现，
    // 不伪造扣血或击杀。此处只在执行攻击时触发，不影响卡牌悬停试算。
    [HarmonyPatch(typeof(CreatureCmd), "ApplyDamageResults")]
    [HarmonyPrefix]
    private static void ShowProtectedHit(DamageResults results)
    {
        if (!Arena.Active) return;
        foreach (var hit in results.AllResults())
        {
            var target = hit.Receiver;
            if (hit.WasFullyBlocked || hit.IntendedHpLoss <= 0 || hit.UnblockedDamage != 0 ||
                hit.OverkillDamage != 0 || target.CurrentHp != 1 || !Protected(target))
                continue;
            if (target.GetVfxContainer() is { } vfx && NDamageNumVfx.Create(target, 0) is { } number)
                vfx.AddChildSafely(number);
            if (!hit.Props.HasFlag(ValueProp.SkipHurtAnim))
                target.GetCreatureNode()?.SetAnimationTrigger("Hit");
        }
    }

    // SetCurrentHp 的回调取命令入参计算血量变化，所以命令层和底层写入都需设下限。
    [HarmonyPatch(typeof(CreatureCmd), nameof(CreatureCmd.SetCurrentHp))]
    [HarmonyPrefix]
    private static void LimitCommandHp(Creature creature, ref decimal amount)
    {
        if (Protected(creature))
            amount = Math.Clamp(decimal.Truncate(amount), 1m, creature.MaxHp);
    }

    [HarmonyPatch(typeof(Creature), nameof(Creature.SetCurrentHpInternal))]
    [HarmonyPrefix]
    private static void LimitHpChange(Creature __instance, ref decimal amount)
    {
        if (Protected(__instance) && amount < 1m)
            amount = 1m;
    }

    [HarmonyPatch(typeof(Creature), nameof(Creature.SetMaxHpInternal))]
    [HarmonyPrefix]
    private static void LimitMaxHpChange(Creature __instance, ref decimal amount)
    {
        if (Protected(__instance) && amount < 1m)
            amount = 1m;
    }

    // 直接处决不走普通伤害结算。在逐个处理目标处拦截，保留同一批中未锁血目标的死亡。
    [HarmonyPatch(typeof(CreatureCmd), "KillWithoutCheckingWinCondition")]
    [HarmonyPrefix]
    private static bool AllowKill(Creature creature, ref Task __result)
    {
        if (!Protected(creature))
            return true;
        __result = CreatureCmd.SetCurrentHp(creature, 1m);
        return false;
    }

    // 沙坑结算会先把玩家和宠物隐藏，再强制击杀。锁血时必须在隐藏之前拦截。
    [HarmonyPatch(typeof(SandpitPower), nameof(SandpitPower.AfterRemoved))]
    [HarmonyPrefix]
    private static bool AllowSwallow(SandpitPower __instance, ref Task __result)
    {
        if (!Arena.Active || __instance.Target is not { } target || !Protected(target))
            return true;
        __result = CreatureCmd.SetCurrentHp(target, 1m);
        return false;
    }

    [HarmonyPatch(typeof(BattlewornDummyTimeLimitPower), nameof(BattlewornDummyTimeLimitPower.AfterSideTurnEnd))]
    [HarmonyPrefix]
    private static bool TickDummyTimer(BattlewornDummyTimeLimitPower __instance, ref Task __result)
    {
        if (!Arena.Active || !Protected(__instance.Owner))
            return true;
        __result = Task.CompletedTask;
        return false;
    }
}
