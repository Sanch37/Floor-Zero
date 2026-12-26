using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Dread;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

[HarmonyPatch]
internal static class Difficulty
{
    // The last menu position is a separate game mode, never an A11 run.
    internal const int Dread = AscensionManager.maxAscensionAllowed + 1;
    internal static int Ascension { get; private set; }
    internal static int Level => Math.Min(Ascension, AscensionManager.maxAscensionAllowed);
    internal static GameMode Mode => Ascension == Dread ? GameMode.Dread : GameMode.Standard;

    internal sealed record Choice(EncounterModel Boss, DominionModel Power)
    {
        internal string Id => Power.Id.Entry;
    }

    private static readonly Lazy<Choice[]> Catalog = new(BuildCatalog);
    internal static IReadOnlyList<Choice> Choices => Catalog.Value;
    internal static Choice? Selected { get; private set; }
    internal static string[] Dominions => Selected is { } choice ? [choice.Id] : [];

    private static Choice[] BuildCatalog()
    {
        var result = new Dictionary<string, Choice>(StringComparer.Ordinal);
        foreach (var boss in ModelDb.All.OfType<EncounterModel>().ToArray())
        {
            try
            {
                if (boss is DeprecatedEncounter || boss.IsMock || boss.RoomType != RoomType.Boss ||
                    boss.GetDominion() is not { IsMock: false } power) continue;
                result.TryAdd(power.Id.Entry, new Choice(boss, power));
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"无法读取首领 {boss.GetType().Name} 的支配 {ex.Message}");
            }
        }
        return result.Values.ToArray();
    }

    internal static void Reset() => Restore(0, null);

    // Restoring a loadout skips ApplyAscensionEffects to preserve edited potion
    // slots. Adjust one penalty card only when the live run crosses A5.
    internal static void ApplyDeckChange(SerializablePlayer snapshot, int previous)
    {
        bool wasCursed = previous >= (int)AscensionLevel.AscendersBane;
        bool isCursed = new AscensionManager(Mode, Level).HasLevel(AscensionLevel.AscendersBane);
        if (wasCursed == isCursed) return;
        var curse = ModelDb.Card<AscendersBane>().Id;
        if (isCursed)
        {
            if (!snapshot.Deck.Any(card => card.Id == curse))
                snapshot.Deck.Add(new SerializableCard { Id = curse, FloorAddedToDeck = 1 });
            return;
        }

        // Both the game and DeckReset stamp the starting penalty as floor 1.
        // Prefer it over later copies and leave all other curses untouched.
        int index = snapshot.Deck.FindIndex(card => card.Id == curse && card.FloorAddedToDeck == 1);
        if (index < 0) index = snapshot.Deck.FindIndex(card => card.Id == curse);
        if (index >= 0) snapshot.Deck.RemoveAt(index);
    }

    internal static void Restore(int ascension, string[]? dominions)
    {
        if (ascension is < 0 or > Dread) throw new InvalidOperationException(Lang.Text("预设难度无效"));
        if (dominions is { Length: > 1 } || (ascension != Dread && dominions is { Length: > 0 }))
            throw new InvalidOperationException(Lang.Text("仅恐惧模式可选择一项首领支配"));
        Choice? selected = null;
        if (dominions is [var id])
            selected = Choices.FirstOrDefault(c => c.Id == id)
                ?? throw new InvalidOperationException(Lang.Fmt($"找不到预设中的首领支配 {id}"));
        Ascension = ascension;
        Selected = selected;
    }

    internal static async Task Apply(int ascension, Choice? choice = null)
    {
        if (!Arena.Active || Arena.Busy || Arena.Player is not { } player || Arena.Opponent == null) return;
        if (Arena.Editing || (!Arena.Ended && (player.Creature.CombatState is not { } battle ||
            !new TrainingItems(player, battle).CanEdit)))
        {
            Arena.Notify(Lang.Text("请等当前操作结束后再切换难度"));
            return;
        }
        if (ascension == Ascension && (choice == null || choice.Id == Selected?.Id))
        {
            ArenaUi.ClosePanel();
            return;
        }
        try
        {
            Restore(ascension, choice == null ? null : [choice.Id]);
            await Arena.Reconfigure();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error("切换难度失败 " + ex);
            Arena.Notify(Lang.Text("难度切换失败，请查看游戏日志"));
        }
    }

    // Called before CombatRoom copies the run's dominion into its CombatState.
    // Resolve a newly chosen Dread run's rolled boss once, then keep that choice
    // across restarts and give each fight a fresh mutable instance.
    internal static void Prepare()
    {
        if (Mode != GameMode.Dread || Arena.Player?.RunState is not RunState { GameMode: GameMode.Dread } run)
            return;
        var choice = Selected ??= Choices.FirstOrDefault(c => c.Power.Id == run.Dominion?.Id)
            ?? Choices.FirstOrDefault() ?? throw new InvalidOperationException(Lang.Text("没有可用的首领支配"));
        run.Act.SetSecondBossEncounter(null);
        run.Act.SetBossEncounter(choice.Boss);
        run.SetDominion(choice.Power);
    }

    // Vanilla removes the act's dominion when fighting its own boss. In the
    // training room the opponent and chosen dominion are independent.
    [HarmonyPrefix, HarmonyPatch(typeof(DreadRunModel), nameof(DreadRunModel.BeforeRoomEntered))]
    private static bool KeepDominion(DreadRunModel __instance, AbstractRoom room, ref Task __result)
    {
        if (Selected is not { } choice || Arena.Player?.RunState is not RunState run ||
            !run.RunModels.Contains(__instance) || run.Dominion?.Id != choice.Power.Id ||
            room is not CombatRoom combat || combat.Encounter.Id != choice.Boss.Id ||
            !ReferenceEquals(combat.CombatState.Dominion, run.Dominion)) return true;
        __result = Task.CompletedTask;
        return false;
    }
}
