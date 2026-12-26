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
        try
        {
            active.SetValue(null, Blank<ProgressState>());
            owner.SetValue(null, player);
            Check(!Allow("Win", old) && !Allow("Loss", previous) &&
                !(bool)arena.GetProperty("Ended")!.GetValue(null)!, "old results cannot end the next fight");
            Check(!Allow("VictoryProgress", old) && Allow("VictoryProgress", current),
                "only the live training room updates detached progress");
        }
        finally
        {
            owner.SetValue(null, null);
            active.SetValue(null, null);
        }
        Check(!Allow("Win", old) && !Allow("Loss", training) && !Allow("VictoryProgress", current),
            "late callbacks remain isolated after the original progress is restored");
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
}
