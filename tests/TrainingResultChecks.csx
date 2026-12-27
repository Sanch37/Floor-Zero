using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

internal static partial class Program
{
    static void TrainingResultChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var arena = mod.GetType("TrainingGround.Arena", true)!;
        var hooks = mod.GetType("TrainingGround.TrainingHooks", true)!;
        var active = arena.GetField("_originalProgress", flags)!;
        var owner = arena.GetField("_owner", flags)!;
        var marked = (ConditionalWeakTable<RunState, object>)arena.GetField("TrainingRuns", flags)!.GetValue(null)!;
        var previous = Blank<RunState>();
        var training = Blank<RunState>();
        var ordinary = Blank<RunState>();
        marked.GetOrCreateValue(previous);
        marked.GetOrCreateValue(training);
        CombatRoom Room(RunState run)
        {
            var state = Blank<CombatState>();
            Set(state, "<RunState>k__BackingField", run);
            return new CombatRoom(state);
        }
        var old = Room(training);
        var current = Room(training);
        var normal = Room(ordinary);
        Set(training, "_currentRooms", new List<AbstractRoom> { current });
        var player = Blank<Player>();
        Set(player, "_runState", training);
        var creature = new Creature(player, 50, 50) { CombatState = current.CombatState };
        Set(player, "<Creature>k__BackingField", creature);
        bool Allow(string hook, object argument) =>
            (bool)hooks.GetMethod(hook, flags)!.Invoke(null, [argument])!;
        Task Guard(string hook, CombatRoom room, Task task)
        {
            object[] args = [room, task];
            hooks.GetMethod(hook, flags)!.Invoke(null, args);
            return (Task)args[1];
        }
        var pending = new TaskCompletionSource();
        var failed = new TaskCompletionSource();
        Task ending, victory;
        try
        {
            active.SetValue(null, Blank<ProgressState>());
            owner.SetValue(null, player);
            Check(!Allow("Win", old) && !Allow("Loss", previous) &&
                !(bool)arena.GetProperty("Ended")!.GetValue(null)!, "old results cannot end the next fight");
            Check(!Allow("VictoryProgress", old) && Allow("VictoryProgress", current),
                "only the live training room updates detached progress");
            Check(Guard("CombatEnding", old, Task.CompletedTask).IsCanceled,
                "a replaced room cannot finish settlement on the new training fight");
            var live = new TaskCompletionSource();
            Task finish = Guard("CombatVictory", current, live.Task);
            Check(!finish.IsCompleted, "training waits for live victory listeners");
            live.SetResult();
            finish.GetAwaiter().GetResult();
            Check(finish.IsCompletedSuccessfully, "live training settlement continues");
            ending = Guard("CombatEnding", current, pending.Task);
            victory = Guard("CombatVictory", current, failed.Task);
            owner.SetValue(null, null);
            BackgroundFailureChecks(mod);
        }
        finally
        {
            owner.SetValue(null, null);
            active.SetValue(null, null);
        }
        Check(!Allow("Win", old) && !Allow("Loss", training) && !Allow("VictoryProgress", current),
            "late callbacks remain isolated after the original progress is restored");
        var ordinaryListener = new TaskCompletionSource();
        foreach (var hook in new[] { "CombatEnding", "CombatVictory" })
            Check(ReferenceEquals(Guard(hook, normal, ordinaryListener.Task), ordinaryListener.Task),
                hook + " preserves the original task in an ordinary fight");
        pending.SetResult();
        failed.SetException(new InvalidOperationException("late listener"));
        foreach (var guarded in new[] { ending, victory })
        {
            try { guarded.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            Check(guarded.IsCanceled, "a late training listener cannot resume global settlement after exit");
        }
        ordinaryListener.SetResult();
        var normalPlayer = Blank<Player>();
        Set(normalPlayer, "_runState", ordinary);
        Check(!Allow("Achievement", player) && Allow("Achievement", normalPlayer),
            "late achievement events never use the previous training player");
        var saves = SaveManager.Instance;
        saves.UpdateProgressAfterCombatWon(player, old);
        Check(saves.SaveRun(old, false).IsCompletedSuccessfully &&
            Blank<RunSaveManager>().SaveRun(old).IsCompletedSuccessfully, "late room saves short-circuit");
        Check(Allow("Win", normal) && Allow("Loss", ordinary) && Allow("VictoryProgress", normal),
            "ordinary room results pass through after leaving training");
        foreach (string name in new[] { "RequestSave", "RoomSave" })
        {
            object?[] args = [null, normal];
            Check((bool)hooks.GetMethod(name, flags)!.Invoke(null, args)! && args[0] == null,
                name + " allows unrelated normal saves");
        }
    }

    static void BackgroundFailureChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var skin = mod.GetType("TrainingGround.SkinBridge", true)!;
        var provider = skin.GetField("_provider", flags)!;
        var refresh = skin.GetField("_refreshBackground", flags)!;
        var render = skin.GetField("_renderReady", flags)!;
        var write = skin.GetMethod("SetTrainingBackground", flags)!;
        var ready = skin.GetMethod("BackgroundReady", flags)!;
        bool Available(bool rendering) => (bool)ready.Invoke(null, [mod, rendering])!;
        var saved = (provider.GetValue(null), refresh.GetValue(null), render.GetValue(null));
        try
        {
            provider.SetValue(null, mod);
            refresh.SetValue(null, null);
            render.SetValue(null, true);
            object[] args = ["overgrowth", "test", true];
            Check(!(bool)write.Invoke(null, args)! && !(bool)args[2] && !Available(false) && Available(true),
                "a missing refresh callback blocks persistent writes without disabling rendering");
            render.SetValue(null, false);
            bool updated = false;
            refresh.SetValue(null, (Action<string>)(_ => updated = true));
            Check(!(bool)write.Invoke(null, args)! && (bool)args[2] && updated && Available(false) && !Available(true),
                "a rendering patch failure leaves temporary background selection isolated");
        }
        finally
        {
            provider.SetValue(null, saved.Item1);
            refresh.SetValue(null, saved.Item2);
            render.SetValue(null, saved.Item3);
            skin.GetMethod("ResetBackgrounds", flags)!.Invoke(null, null);
        }
    }
}
