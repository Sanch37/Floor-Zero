using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.ValueProps;

internal static partial class Program
{
    static void CounterToolsChecks(Assembly mod, Player player)
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic;
        var tools = mod.GetType("TrainingGround.PlayerTools", true)!;
        var kind = tools.GetNestedType("Tool", BindingFlags.NonPublic)!;
        var id = CombatManager.Instance.CurrentCombatId!.Value;
        void Apply(string tool, int value) =>
            ((Task)tools.GetMethod("Apply", stat)!.Invoke(null, [player, id, Enum.Parse(kind, tool), value, false])!)
                .GetAwaiter().GetResult();
        int gold = player.Gold;
        Apply("Gold", 345);
        Check(player.Gold == 345, "gold is updated on the live player");
        Apply("Gold", 0);
        Check(player.Gold == 0, "zero gold is valid");
        Apply("Gold", gold);

        var floor = mod.GetType("TrainingGround.TrainingFloor", true)!;
        int? Current() => (int?)floor.GetProperty("CurrentFloor", stat)!.GetValue(null);
        var previous = player.RunState;
        var run = Blank<RunState>();
        var history = new List<List<MapPointHistoryEntry>> { new() { Blank<MapPointHistoryEntry>() } };
        Set(run, "_mapPointHistory", history);
        run.ActFloor = 1;
        try
        {
            Set(player, "_runState", run);
            Check(Current() == null && run.TotalFloor == 1, "floor unmodified by default");
            Apply("Floor", 57);
            Check(Current() == 57 && run.TotalFloor == 57 && run.ActFloor == 1 &&
                run.CurrentActIndex == 0 && run.MapPointHistory.Single().Count == 1,
                "floor override keeps the act, map and history intact");
            Apply("Floor", -1);
            Check(run.TotalFloor == 57, "invalid floor rejected");
            Apply("Floor", 0);
            Check(run.TotalFloor == 0, "floor zero is selectable");
        }
        finally { Set(player, "_runState", previous); }
        Check(Current() == null && run.TotalFloor == 1, "a detached training run regains its own floor");

        var counter = mod.GetType("TrainingGround.RelicCounter", true)!;
        object? Bind(RelicModel r) => counter.GetMethod("Bind", stat)!.Invoke(null, [r]);
        bool Write(object entry, int n) => (bool)counter.GetMethod("Set", inst)!.Invoke(entry, [n])!;
        int Maximum(object entry) => (int)counter.GetProperty("Maximum", inst)!.GetValue(entry)!;
        var held = new List<RelicModel>();
        // A game-specific generic constraint on Program loads sts2 before Main installs its resolver.
        T Give<T>() where T : class
        {
            var relic = ModelDb.GetById<RelicModel>(ModelDb.GetId(typeof(T))).ToMutable();
            player.AddRelicInternal(relic, silent: true);
            held.Add(relic);
            return (T)(object)relic;
        }
        var state = player.PlayerCombatState!;
        var battle = player.Creature.CombatState!;
        var strike = battle.CreateCard(ModelDb.Card<DingyDagger>(), player);
        var hand = state.Hand;
        var room = hand.Cards.Count >= CardPile.MaxCardsInHand ? hand.Cards.Last() : null;
        var stubs = new Harmony("local.TrainingGround.OfflineCounterVisuals");
        try
        {
            stubs.Patch(AccessTools.Method(typeof(RelicModel), nameof(RelicModel.Flash), Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(Program), nameof(SkipPresentation)));
            if (room != null) hand.RemoveInternal(room);
            state.DrawPile.AddInternal(strike, 0);
            var play = new CardPlay
            {
                Card = strike, Player = player, Target = null, Resources = default!,
                ResultPile = PileType.Discard, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1
            };
            var pen = Give<PenNib>();
            var edit = Bind(pen)!;
            int notifications = 0;
            pen.DisplayAmountChanged += () => notifications++;
            Check(Maximum(edit) == 9 && Write(edit, 9) && pen.AttacksPlayed == 9 && notifications > 0 &&
                pen.Status == RelicStatus.Active && !Write(edit, 10), "pen nib primes and refreshes at nine");
            pen.BeforeCardPlayed(play).GetAwaiter().GetResult();
            Check(pen.AttacksPlayed == 0 &&
                pen.ModifyDamageMultiplicative(null, 7, ValueProp.Move, player.Creature, strike, play) == 2m,
                "native pen nib doubles the next attack and resets");
            var context = new ThrowingPlayerChoiceContext();
            pen.AfterCardPlayed(context, play).GetAwaiter().GetResult();

            var club = Give<IronClub>();
            club.CardsPlayed = 12;
            var clubEdit = Bind(club)!;
            Check(Write(clubEdit, 3) && club.CardsPlayed == 15, "iron club preserves completed cycles");
            club.AfterCardPlayed(context, play).GetAwaiter().GetResult();
            Check(ReferenceEquals(strike.Pile, hand) && club.DisplayAmount == 0,
                "iron club actually draws the next card");
            foreach (var relic in new RelicModel[]
            {
                Give<Nunchaku>(), Give<Shuriken>(), Give<OrnamentalFan>(), Give<Kunai>(), Give<Kusarigama>(),
                Give<LetterOpener>(), Give<TuningFork>(), Give<BrilliantScarf>(), Give<JossPaper>(), Give<GalacticDust>(),
                Give<Metronome>(), Give<HappyFlower>(), Give<FakeHappyFlower>(), Give<Pendulum>(), Give<PollinousCore>(),
                Give<BookOfFiveRings>(), Give<FishingRod>(), Give<PaelsWing>(), Give<Girya>(), Give<Byrdpip>(),
                Give<PumpkinCandle>(), Give<SwordOfStone>(), Give<Pocketwatch>()
            })
            {
                var target = Bind(relic);
                Check(target != null && Write(target, 1) && relic.DisplayAmount == 1 && Write(target, 0) &&
                    relic.DisplayAmount == 0, "edit real relic progress " + relic.Id.Entry);
            }
            Check(Bind(Give<StoneCalendar>()) == null && Bind(Give<VelvetChoker>()) == null,
                "derived turn and history counters stay read-only");
            ModelDb.Inject(typeof(CounterFixtures.InkBottle));
            var ink = Give<CounterFixtures.InkBottle>();
            var inkEdit = Bind(ink)!;
            int inkChanges = 0;
            ink.DisplayAmountChanged += () => inkChanges++;
            Check(Maximum(inkEdit) == 9 && Write(inkEdit, 9) && ink.CardsPlayed == 19 && inkChanges == 1,
                "third-party ink bottle adapter primes its writable counter without losing complete cycles");
            player.RemoveRelicInternal(pen, silent: true);
            held.Remove(pen);
            Check(!Write(edit, 5), "detached relic cannot be edited");
        }
        finally
        {
            stubs.UnpatchAll(stubs.Id);
            foreach (var relic in held) player.RemoveRelicInternal(relic, silent: true);
            ModelDb.Remove(typeof(CounterFixtures.InkBottle));
            strike.Pile?.RemoveInternal(strike);
            battle.RemoveCard(strike);
            if (room is { Pile: null }) hand.AddInternal(room);
        }
    }
}

namespace CounterFixtures
{
    // No native InkBottle exists in 0.115. Test the optional port contract in isolation.
    public sealed class InkBottle : RelicModel
    {
        public override RelicRarity Rarity => RelicRarity.Uncommon;
        public override bool ShowCounter => true;
        public override int DisplayAmount => CardsPlayed % 10;
        public int CardsPlayed { get; private set; } = 12;
    }
}
