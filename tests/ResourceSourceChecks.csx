using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BaseLib.Abstracts;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;
using STS2RitsuLib.Combat.SecondaryResources;

internal static partial class Program
{
    static void ResourceSourceChecks(Assembly mod, Player player)
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var owner = mod.GetType("TrainingGround.Arena", true)!.GetField("_owner", stat)!;
        var badges = typeof(ModelDb).GetField("_badges", stat)!;
        var previousBadges = badges.GetValue(null);
        var registry = mod.GetType("TrainingGround.SpecialResources", true)!;
        var items = mod.GetType("TrainingGround.TrainingItems", true)!;
        var extra = mod.GetType("TrainingGround.ExtraResource", true)!;
        try
        {
            badges.SetValue(null, new List<BadgeModel>());
            var p = Player.CreateForNewRun(player.Character, new UnlockState(SaveManager.Instance.Progress), player.NetId);
            var battle = new CombatState(runState: RunState.CreateForTest([p], acts: [], seed: "RESOURCES"));
            battle.AddPlayer(p);
            battle.AddCreature(battle.CreateCreature(ModelDb.Monster<CorpseSlug>().ToMutable(), CombatSide.Enemy, null));
            p.ResetCombatState();
            p.PlayerCombatState!.Phase = PlayerTurnPhase.Play;
            owner.SetValue(null, p);
            var edit = Activator.CreateInstance(items, inst, null, [p, battle], null)!;
            void Edit(string name, params object[] args)
            {
                if (items.GetMethod(name, inst)!.Invoke(edit, args) is Task pending) pending.GetAwaiter().GetResult();
            }
            var source = ModelDb.Card<Whirlwind>();
            CustomResources<long>.Value.Owner = CustomResources<int>.Value.Owner = p;
            CustomResources<long>.Card = p.Character.StartingDeck.First();
            CustomResources<int>.Card = SecondaryResourceCardExtensions.PayingCard = source;
            var resources = registry.GetMethod("For", stat)!.Invoke(null, [p])!;
            var scanners = (List<Action<Lazy<CardModel[]>>>)registry.GetField("_scanners", inst)!.GetValue(resources)!;
            int scans = 0;
            foreach (var method in new[] { "ScanBase", "ScanRitsu" })
                scanners.Add(cards =>
                {
                    scans++;
                    registry.GetMethod(method, inst)!.Invoke(resources, [typeof(Program).Assembly, cards]);
                });
            registry.GetMethod("Discover", inst)!.Invoke(resources, null);
            object[] Choices() => ((System.Collections.IEnumerable)registry.GetProperty("Choices", inst)!
                .GetValue(resources)!).Cast<object>().ToArray();
            var own = Choices().Single();
            Edit("GiveCard", source, false);
            var first = Choices();
            Check(first.Length == 4 && first[0] == own, "character and off-class costs coexist");
            extra.GetMethod("Click", inst)!.Invoke(first[1], new object[] { 0, false });
            bool Infinite() => (bool)extra.GetProperty("Infinite", inst)!.GetValue(first[1])!;
            Check(Infinite(), "cross-class cost can be infinite");
            Edit("CopyCard", p.Deck.Cards.Last());
            Edit("ChangeCard", p.Deck.Cards.Last(), 0);
            Check(Choices().SequenceEqual(first) && Infinite(), "a second copy preserves the resource and refill");
            int idle = scans;
            Check(Choices().SequenceEqual(first) && scans == idle, "unchanged HUD reads do not rescan costs");
            Edit("ChangeCard", p.Deck.Cards.Last(), 0);
            Check(Choices().Single() == own && !Infinite(), "last copy removed detaches only card costs");
            Edit("UndoCardEdit");
            Check(Choices().Length == 4, "undo delete restores temporary costs");
            Edit("ResetDeck");
            Check(Choices().Single() == own, "reset retires off-class costs and retains the character's");
            Edit("UndoCardEdit");
            Check(Choices().Length == 4, "undo reset finds the restored template costs");
            Edit("ChangeCard", p.Deck.Cards.Last(), 0);
            Check(Choices().Single() == own, "deleted grant is gone");
            Edit("GiveCard", source, false);
            var counter = registry.GetMethod("Include", inst)!.Invoke(resources, [true, CustomResources<int>.Value]);
            Edit("UndoCardEdit");
            Check(Choices().SequenceEqual(new[] { own, counter! }), "bound native counter outlives undo of its card");
        }
        finally
        {
            registry.GetMethod("Reset", stat)!.Invoke(null, null);
            items.GetMethod("ClearDeckUndo", stat)!.Invoke(null, null);
            owner.SetValue(null, player);
            badges.SetValue(null, previousBadges);
            CustomResources<long>.Card = CustomResources<int>.Card = SecondaryResourceCardExtensions.PayingCard = null;
            CustomResources<long>.Value.Owner = CustomResources<int>.Value.Owner = null;
        }
    }
}
