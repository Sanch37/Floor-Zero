using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace TrainingGround;

[HarmonyPatch]
internal static partial class Behaviors
{
    internal const int CycleLimit = 24;
    private enum Mode { Automatic, Once, Repeat, Pause, Cycle }
    private sealed record Order(CombatId Combat, Mode Mode, MoveState Selected, MoveState Original,
        MoveState[]? Sequence = null, int Index = 0, bool Advance = false);

    // Two monsters of the same type can have entirely different moves and targets.
    private static readonly Dictionary<MonsterModel, Order> Orders = new(ReferenceEqualityComparer.Instance);

    internal static void Reset()
    {
        _phaseTarget = null;
        Orders.Clear();
        ConfiguredHealth.Clear();
        Presets.QueueField(null);
        UnbindIntents();
        _warned = false;
    }

    private static Order? Current(MonsterModel monster)
    {
        if (!Arena.Active || !Orders.TryGetValue(monster, out var order)) return null;
        if (ActiveEnemy(monster, order.Combat) && monster.NextMove == order.Selected)
            return order;
        // An external stun, death, phase change or scripted move takes precedence.
        Orders.Remove(monster);
        return null;
    }

    private static bool Ordinary(MoveState move) =>
        move.GetType() == typeof(MoveState) && !move.MustPerformOnceBeforeTransitioning &&
        move.Intents.Count > 0 && move.Intents.All(i => i.IntentType is
            IntentType.Attack or IntentType.Defend or IntentType.Buff or IntentType.Debuff or
            IntentType.DebuffStrong or IntentType.Heal or IntentType.StatusCard or IntentType.CardDebuff);

    // Traverse only ordinary, registered states reachable from the current phase.
    // Do not roll AI, evaluate conditional transitions or call a move to preview it.
    private static IEnumerable<MoveState> Reachable(MonsterMoveStateMachine machine, MoveState from)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<MonsterState>();
        pending.Enqueue(from);
        while (pending.TryDequeue(out var node))
        {
            if (node is MoveState step)
            {
                if (!Ordinary(step)) continue;
                var next = step.FollowUpState?.Id ?? step.FollowUpStateId;
                if (next == null || !machine.States.TryGetValue(next, out var state)) continue;
                // The starting move counts as repeatable only if a path loops back to it.
                if (seen.Contains(step.Id)) yield return step;
                if (seen.Add(next)) pending.Enqueue(state);
            }
            else if (node is RandomBranchState branch)
            {
                foreach (var option in branch.States)
                {
                    if (option.repeatType == MoveRepeatType.UseOnlyOnce || seen.Contains(option.stateId) ||
                        !machine.States.TryGetValue(option.stateId, out var next)) continue;
                    if (option.GetWeight() <= 0) continue;
                    seen.Add(option.stateId);
                    pending.Enqueue(next);
                }
            }
        }
    }

    private static List<MoveState> Choices(MonsterModel monster, MoveState origin)
    {
        var result = new List<MoveState>();
        if (monster.GetType().Assembly != typeof(MonsterModel).Assembly || !Ordinary(origin) ||
            monster.MoveStateMachine is not { } machine ||
            machine.States.GetValueOrDefault(origin.Id) != origin) return result;
        try
        {
            foreach (var move in Reachable(machine, origin))
            {
                // One-way moves can enter another form or require an earlier setup move.
                if (move != origin && !Reachable(machine, move).Contains(origin)) continue;
                foreach (var intent in move.Intents.OfType<AttackIntent>())
                    _ = intent.GetIntentLabel(monster.CombatState.PlayerCreatures, monster.Creature);
                result.Add(move);
            }
        }
        catch (Exception error)
        {
            Plugin.Log.Warn("当前阶段的部分招式不可用 " + error.Message);
        }
        return result;
    }

    private static bool ActiveEnemy(MonsterModel monster, CombatId id) =>
        CombatManager.Instance.IsCurrentLiveCombat(id) && monster.Creature is
            { IsEnemy: true, IsAlive: true, CombatState: { } battle } creature &&
        ReferenceEquals(battle, Arena.Player?.Creature.CombatState) && battle.ContainsCreature(creature);

    private static bool Editable(MonsterModel monster) =>
        Arena.Ready && !Busy && CombatManager.Instance.CurrentCombatId is { } id && ActiveEnemy(monster, id) &&
        !monster.IsPerformingMove;

    private static bool SetOrder(MonsterModel monster, Mode mode, MoveState? move = null)
    {
        if (mode == Mode.Cycle || !Editable(monster) || CombatManager.Instance.CurrentCombatId is not { } id ||
            !monster.NextMove.CanTransitionAway) return false;

        var original = Current(monster)?.Original ?? monster.NextMove;
        if (mode is Mode.Once or Mode.Repeat)
        {
            if (move == null || !Choices(monster, original).Contains(move)) return false;
        }
        else move = original;

        if (move != monster.NextMove) monster.SetMoveImmediate(move);
        if (move != monster.NextMove) return false;
        if (mode == Mode.Automatic) Orders.Remove(monster);
        else Orders[monster] = new Order(id, mode, move, original);
        return true;
    }

    private static bool SetCycle(MonsterModel monster, MoveState[] moves)
    {
        if (!Editable(monster) || moves.Length is < 2 or > CycleLimit) return false;
        var choices = Choices(monster, Current(monster)?.Original ?? monster.NextMove);
        if (!moves.All(choices.Contains) || !SetOrder(monster, Mode.Repeat, moves[0])) return false;
        Orders[monster] = Orders[monster] with { Mode = Mode.Cycle, Sequence = moves.ToArray() };
        return true;
    }

    internal static bool CanRestoreField => Ready();

    internal static string[]? SavedCycle(MonsterModel monster) => Current(monster) switch
    {
        { Mode: Mode.Repeat } order => [order.Selected.Id],
        { Mode: Mode.Cycle, Sequence: { } steps } => steps.Select(step => step.Id).ToArray(),
        _ => null
    };

    // Resolve every step against the same safe list as the intent editor.
    // Never execute a move or trust an arbitrary state from a shared preset.
    internal static bool RestoreCycle(MonsterModel monster, string[] steps)
    {
        if (!Editable(monster) || steps.Length is < 1 or > CycleLimit) return false;
        var choices = Choices(monster, Current(monster)?.Original ?? monster.NextMove);
        var moves = new MoveState[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            var match = choices.FirstOrDefault(move => move.Id == steps[i]);
            if (match == null) return false;
            moves[i] = match;
        }
        return moves.Length == 1 ? SetOrder(monster, Mode.Repeat, moves[0]) : SetCycle(monster, moves);
    }

    // Keep the pending move and the AI's RNG intact while paused. The native turn
    // loop still runs other enemies, power ticks, win checks and turn cleanup.
    [HarmonyPrefix, HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.PerformMove))]
    private static bool BeforeMove(MonsterModel __instance, ref Task __result)
    {
        var order = Current(__instance);
        if (order == null) return true;
        if (order.Mode == Mode.Once) Orders.Remove(__instance);
        // Rerolling an intent outside a monster turn must not consume a step.
        if (order.Mode == Mode.Cycle) Orders[__instance] = order with { Advance = true };
        if (order.Mode != Mode.Pause) return true;
        __result = Task.CompletedTask;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.RollMove))]
    private static bool BeforeRoll(MonsterModel __instance, out Order? __state)
    {
        __state = Current(__instance);
        return __state?.Mode != Mode.Pause;
    }

    // Let the game roll normally. Keep that exact roll for "恢复自主" and only
    // override it while the selected move is still valid for the new phase.
    [HarmonyPostfix, HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.RollMove))]
    private static void AfterRoll(MonsterModel __instance, Order? __state)
    {
        if (__state is not { Mode: Mode.Repeat or Mode.Cycle } order || !Arena.Active ||
            !Orders.Remove(__instance)) return;
        try
        {
            if (!CombatManager.Instance.IsCurrentLiveCombat(order.Combat)) return;
            var rolled = __instance.NextMove;
            int step = order.Sequence != null && order.Advance ? (order.Index + 1) % order.Sequence.Length : order.Index;
            var selected = order.Sequence?[step] ?? order.Selected;
            if (!Choices(__instance, rolled).Contains(selected)) return;
            if (rolled != selected) __instance.SetMoveImmediate(selected);
            if (__instance.NextMove == selected)
                Orders[__instance] = order with { Original = rolled, Selected = selected, Index = step, Advance = false };
        }
        catch (Exception error) { Plugin.Log.Warn("已解除招式锁定 " + error.Message); }
    }
}
