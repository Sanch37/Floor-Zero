using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace TrainingGround;

internal static partial class Behaviors
{
    private static MonsterModel? _phaseTarget;
    internal static bool Busy => _phaseTarget != null;
    internal const int HpLimit = 999_999_999;
    // Save only explicit edits. Combat damage and random starting health are
    // properties of the current fight, not of the user's training preset.
    private static readonly Dictionary<MonsterModel, Presets.FieldHealth> ConfiguredHealth =
        new(ReferenceEqualityComparer.Instance);
    internal static Presets.FieldHealth? SavedHealth(MonsterModel monster) => ConfiguredHealth.GetValueOrDefault(monster);

    internal static bool SetHealth(MonsterModel monster, int hp, int max)
    {
        if (!Editable(monster) || hp is < 1 or > HpLimit || max is < 1 or > HpLimit ||
            monster.Creature.HpDisplay == HpDisplay.InfiniteWithoutNumbers) return false;
        // These setters publish normal HP bar notifications without faking a hit or a heal.
        var creature = monster.Creature;
        creature.SetMaxHpInternal(max);
        creature.SetCurrentHpInternal(Math.Min(hp, max));
        ConfiguredHealth[monster] = new(Math.Min(hp, max), max);
        return true;
    }

    private static string? PhaseAction(MonsterModel monster)
    {
        if (!Editable(monster) || !monster.NextMove.CanTransitionAway || monster.Creature.IsStunned)
            return null;
        return monster switch
        {
            CeremonialBeast { IsInSecondPhase: false } => Lang.Text("进入二阶段"),
            LagavulinMatriarch { IsAwake: false } when monster.Creature.HasPower<AsleepPower>() => Lang.Text("立即唤醒"),
            LagavulinMatriarch { IsAwake: true, IsShellAwake: false } when monster.Creature.MaxHp >= 2 => Lang.Text("半血开眼"),
            TestSubject { ShouldDisappearFromDoom: false } when monster.Creature.HasPower<AdaptablePower>() =>
                monster.NextMove.Id == "MULTI_CLAW_MOVE" ? Lang.Text("进入三头阶段") : Lang.Text("进入双头阶段"),
            _ => null
        };
    }

    private static async Task<bool> NextPhase(MonsterModel monster)
    {
        if (PhaseAction(monster) == null || CombatManager.Instance.CurrentCombatId is not { } id) return false;
        var creature = monster.Creature;
        bool LiveTarget() => _phaseTarget == monster && Arena.Ready && ActiveEnemy(monster, id);

        _phaseTarget = monster;
        Orders.Remove(monster);
        try
        {
            switch (monster)
            {
                case CeremonialBeast beast:
                    // PlowPower removes both the temporary modifiers and their total.
                    foreach (var temporary in creature.GetPowerInstances<TemporaryStrengthPower>().ToArray())
                        await PowerCmd.Remove(temporary);
                    await PowerCmd.Remove<StrengthPower>(creature);
                    if (!LiveTarget()) return false;
                    await beast.SetStunned();
                    await PowerCmd.Remove<PlowPower>(creature);
                    if (!LiveTarget()) return false;
                    await beast.StunnedMove([]);
                    if (!LiveTarget()) return false;
                    beast.SetMoveImmediate(beast.BeastCryState);
                    return beast.NextMove == beast.BeastCryState;

                case LagavulinMatriarch { IsAwake: false } matriarch:
                    if (matriarch.MoveStateMachine?.States["SLASH_MOVE"] is not MoveState slash) return false;
                    await PowerCmd.Remove<PlatingPower>(creature);
                    await PowerCmd.Remove<AsleepPower>(creature);
                    if (!LiveTarget()) return false;
                    await matriarch.WakeUpMove([]);
                    if (!LiveTarget()) return false;
                    matriarch.SetMoveImmediate(slash);
                    return matriarch.IsAwake && matriarch.NextMove == slash;

                case LagavulinMatriarch awake:
                    // Only the boss's own half-health animation hook, no global damage event.
                    creature.SetCurrentHpInternal(Math.Min(creature.CurrentHp, creature.MaxHp / 2));
                    await awake.AfterDamageReceived(new ThrowingPlayerChoiceContext(), creature,
                        new DamageResult(creature, default), default, null, null);
                    return awake.IsShellAwake;

                case TestSubject subject:
                    // The native death command can be intercepted by the HP floor. Enter
                    // the same revival state directly, keeping the boss alive throughout.
                    var power = creature.GetPower<AdaptablePower>()!;
                    try
                    {
                        await power.AfterDeath(new ThrowingPlayerChoiceContext(), creature, null, false, 0);
                        if (!LiveTarget() || subject.NextMove.Id != "RESPAWN_MOVE") return false;
                        foreach (var removed in creature.RemoveAllPowersAfterDeath())
                            await removed.AfterRemoved(creature);
                        // Give the knockout clip time to play before starting regeneration.
                        if (LiveTarget() && creature.GetCreatureNode() is { } knockedOut)
                            await Cmd.Wait(Math.Clamp(knockedOut.GetCurrentAnimationTimeRemaining(), 0f, 2f));
                        if (!LiveTarget() || subject.NextMove.Id != "RESPAWN_MOVE") return false;
                        var revival = subject.NextMove;
                        var targets = subject.CombatState.PlayerCreatures;
                        await revival.PerformMove(targets);
                        if (!LiveTarget()) return false;
                        subject.MoveStateMachine!.OnMovePerformed(revival);
                        subject.RollMove(targets);
                        if (creature.GetCreatureNode() is { } node) await node.RefreshIntents();
                        return subject.NextMove.Id is "MULTI_CLAW_MOVE" or "PHASE3_LACERATE_MOVE";
                    }
                    finally
                    {
                        // A cancelled transition must never leave this creature unhittable.
                        if (creature.GetPower<AdaptablePower>() == power) power.DoRevive();
                    }
                default:
                    return false;
            }
        }
        finally
        {
            if (_phaseTarget == monster) _phaseTarget = null;
        }
    }
}
