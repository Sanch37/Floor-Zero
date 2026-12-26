using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;

internal static partial class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MonsterToolsChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var actions = mod.GetType("TrainingGround.Behaviors", true)!;
        var modes = actions.GetNestedType("Mode", BindingFlags.NonPublic)!;
        object? Call(string name, params object?[] args) => actions.GetMethod(name, flags)!.Invoke(null, args);
        var arena = mod.GetType("TrainingGround.Arena", true)!;
        var active = arena.GetField("_originalProgress", flags)!;
        var owner = arena.GetField("_owner", flags)!;
        var lockEnemies = mod.GetType("TrainingGround.BattleRules", true)!.GetProperty("LockEnemies")!;
        var oldLock = lockEnemies.GetValue(null);
        var cm = CombatManager.Instance;
        var turnField = typeof(CombatManager).GetField("_turnState", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var oldTurn = turnField.GetValue(cm);
        var testing = TestMode.IsOn;
        var stubs = new Harmony("local.TrainingGround.MonsterPresentation");
        try
        {
            TestMode.IsOn = true;
            var skip = new HarmonyMethod(typeof(Program), nameof(SkipPresentation));
            stubs.Patch(AccessTools.PropertyGetter(typeof(MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager), "Instance"), prefix: skip);
            stubs.Patch(AccessTools.PropertyGetter(typeof(MegaCrit.Sts2.Core.Nodes.Audio.NRunMusicController), "Instance"), prefix: skip);
            stubs.Patch(AccessTools.Method(typeof(CreatureCmd), "Heal"), prefix: new HarmonyMethod(typeof(Program), nameof(WithoutHealVfx)));
            foreach (var power in new[] { typeof(StrengthPower), typeof(PlowPower), typeof(RavenousPower),
                typeof(RitualPower), typeof(PlatingPower), typeof(AsleepPower), typeof(AdaptablePower),
                typeof(EnragePower), typeof(PainfulStabsPower), typeof(NemesisPower) })
                ModelDb.Inject(power);

            var battle = new CombatState();
            var player = Blank<Player>();
            Set(player, "<Creature>k__BackingField", new Creature(player, 50, 50) { CombatState = battle });
            active.SetValue(null, Blank<ProgressState>());
            owner.SetValue(null, player);
            lockEnemies.SetValue(null, true);
            var turn = Activator.CreateInstance(turnField.FieldType, new object[]{battle})!;
            turnField.SetValue(cm, turn);
            turnField.FieldType.GetProperty("IsInProgress")!.SetValue(turn, true);

            MonsterModel Spawn(MonsterModel source)
            {
                var monster = source.ToMutable();
                battle.AddCreature(battle.CreateCreature(monster, CombatSide.Enemy, null));
                monster.SetUpForCombat();
                monster.RollMove([]);
                monster.AfterAddedToRoom().GetAwaiter().GetResult();
                return monster;
            }
            bool Hp(MonsterModel m, int value, int max) => (bool)Call("SetHealth", m, value, max)!;
            bool Cycle(MonsterModel m, params MoveState[] moves) => (bool)Call("SetCycle", m, moves)!;
            bool Next(MonsterModel m) => ((Task<bool>)Call("NextPhase", m)!).GetAwaiter().GetResult();

            var slug = (CorpseSlug)Spawn(ModelDb.Monster<CorpseSlug>());
            var other = (CorpseSlug)Spawn(ModelDb.Monster<CorpseSlug>());
            int otherHp = other.Creature.CurrentHp;
            Check(Call("SavedHealth", slug) == null && Call("SavedCycle", slug) == null,
                "ordinary rolls of health and moves don't create field overrides");
            Check(Hp(slug, 101, 300) && slug.Creature.CurrentHp == 101 && slug.Creature.MaxHp == 300 &&
                  other.Creature.CurrentHp == otherHp && player.Creature.CurrentHp == 50, "health changes only the chosen enemy");
            slug.Creature.SetCurrentHpInternal(81);
            var configured = Call("SavedHealth", slug)!;
            Check((int)configured.GetType().GetProperty("Current")!.GetValue(configured)! == 101 &&
                (int)configured.GetType().GetProperty("Maximum")!.GetValue(configured)! == 300 &&
                Call("SavedHealth", other) == null, "field records only the explicit HP change, not subsequent damage");
            Check(Hp(slug, 300, 8) && slug.Creature.CurrentHp == 8 && slug.Creature.MaxHp == 8, "cap HP on lower max");
            Check(!Hp(slug, 0, 1) && !Hp(slug, 1, -1) && !Hp(slug, 1, 1000000000) && slug.Creature.CurrentHp == 8,
                "invalid health cannot kill or partially apply");
            Check(Hp(slug, 1, 999999999) && slug.Creature.IsAlive && slug.Creature.MaxHp == 999999999, "health bounds");
            slug.Creature.HpDisplay = HpDisplay.InfiniteWithoutNumbers;
            Check(!Hp(slug, 3, 4) && slug.Creature.CurrentHp == 1, "leave infinite HP scripted states alone");
            slug.Creature.HpDisplay = HpDisplay.Normal;
            Check(!Next(slug), "ordinary enemy cannot enter a scripted phase");

            var first = slug.NextMove;
            var last = (MoveState)slug.MoveStateMachine!.States["GOOP_MOVE"];
            Check(!Cycle(slug, first) && !Cycle(slug, first, other.NextMove) &&
                !Cycle(slug, Enumerable.Repeat(first, 25).ToArray()), "validate length and ownership of every cycle step");
            var plan = new[] {last, first, first};
            Check(Cycle(slug, plan) && slug.NextMove == last && Call("Current", other) == null,
                "cycle starts immediately and leaves the other monster autonomous");
            plan[1] = last;
            var sequence = (string[])Call("SavedCycle", slug)!;
            Check(sequence.SequenceEqual([last.Id, first.Id, first.Id]) &&
                (bool)Call("RestoreCycle", other, sequence)! &&
                ((string[])Call("SavedCycle", other)!).SequenceEqual(sequence) &&
                other.NextMove.Id == last.Id && other.NextMove != last,
                "field restores repeated steps using the destination monster's own states");
            Check(!(bool)Call("RestoreCycle", other, new[] {first.Id, "UNAVAILABLE_MOVE"})! &&
                other.NextMove.Id == last.Id && ((string[])Call("SavedCycle", other)!).SequenceEqual(sequence),
                "an unavailable move cannot partially replace a valid cycle");
            Check((bool)Call("RestoreCycle", other, new[] {first.Id})! &&
                ((string[])Call("SavedCycle", other)!).SequenceEqual([first.Id]),
                "a one-step cycle restores repeat mode");
            Check((bool)Call("SetOrder", other, Enum.Parse(modes, "Automatic"), null)! &&
                Call("SavedCycle", other) == null, "switching to automatic removes the saved cycle");
            slug.RollMove([]);
            Check(slug.NextMove == last, "extra roll before acting cannot consume a step");
            foreach (var expected in new[] {first, first, last, first, first, last})
            {
                Check((bool)Call("BeforeMove", slug, Task.CompletedTask)!, "scheduled attack is allowed");
                slug.MoveStateMachine!.OnMovePerformed(slug.NextMove);
                slug.RollMove([]);
                Check(slug.NextMove == expected, "cycle wraps, supports repeated steps, and snapshots its input");
            }
            Check((bool)Call("SetOrder", slug, Enum.Parse(modes, "Automatic"), null)! &&
                slug.NextMove.Id == "GLOMP_MOVE", "restore the AI's exact roll after a cycle");
            Check(Cycle(slug, first, last), "new cycle");
            slug.Creature.StunInternal(_ => Task.CompletedTask, first.Id);
            Check(Call("Current", slug) == null && !Cycle(slug, first, last), "scripted stun takes priority");

            var beast = (CeremonialBeast)Spawn(ModelDb.Monster<CeremonialBeast>());
            PowerCmd.Apply<PlowPower>(new ThrowingPlayerChoiceContext(), beast.Creature, 50, beast.Creature, null)
                .GetAwaiter().GetResult();
            Check(Next(beast) && beast.IsInSecondPhase && beast.NextMove == beast.BeastCryState &&
                !beast.Creature.HasPower<PlowPower>() && !Next(beast), "beast sheds plow and enters its real cry loop once");
            var mother = (LagavulinMatriarch)Spawn(ModelDb.Monster<LagavulinMatriarch>());
            Check(mother.Creature.HasPower<AsleepPower>() && Next(mother) && mother.IsAwake &&
                mother.NextMove.Id == "SLASH_MOVE" && !mother.Creature.HasPower<AsleepPower>() &&
                !mother.Creature.HasPower<PlatingPower>(), "wake matriarch and enter her attack loop");
            Check(Next(mother) && mother.IsShellAwake && mother.Creature.CurrentHp == mother.Creature.MaxHp / 2 &&
                !Next(mother), "half-health opens shell eyes exactly once");
            var subject = (TestSubject)Spawn(ModelDb.Monster<TestSubject>());
            Check(Cycle(subject, subject.NextMove, (MoveState)subject.MoveStateMachine!.States["SKULL_BASH_MOVE"]) &&
                Hp(subject, 1, 2) && Next(subject) && subject.NextMove.Id == "MULTI_CLAW_MOVE" &&
                subject.Creature.HasPower<PainfulStabsPower>() && subject.Creature.CurrentHp == subject.Creature.MaxHp &&
                subject.Creature.MaxHp > 2 && Call("Current", subject) == null, "revival replaces cycle, powers, move and max HP");
            Check(Next(subject) && subject.NextMove.Id == "PHASE3_LACERATE_MOVE" &&
                subject.Creature.HasPower<NemesisPower>() && !subject.Creature.HasPower<AdaptablePower>() &&
                !subject.Creature.HasPower<PainfulStabsPower>() && !Next(subject), "third head and final form");
            Check((bool)lockEnemies.GetValue(null)! && !(bool)actions.GetProperty("Busy", flags)!.GetValue(null)!,
                "phase switches release input and preserve the HP lock");
            Check(!subject.Creature.LoseHpInternal(subject.Creature.MaxHp).killed && subject.Creature.CurrentHp == 1,
                "the final form is still protected against lethal damage");
            lockEnemies.SetValue(null, false);
            var unlocked = (CeremonialBeast)Spawn(ModelDb.Monster<CeremonialBeast>());
            Check(Next(unlocked) && unlocked.IsInSecondPhase && !(bool)lockEnemies.GetValue(null)!,
                "force the new phase even before the first plow without enabling the HP lock");
            battle.RemoveCreature(unlocked.Creature, unattach: false);
            Check(!Hp(unlocked, 1, 3), "do not edit a departed target retaining a combat reference");

            var sleeping = (LagavulinMatriarch)Spawn(ModelDb.Monster<LagavulinMatriarch>());
            active.SetValue(null, null);
            Check(!Next(sleeping) && !sleeping.IsAwake && !Hp(other, 3, 6) && !Cycle(other, other.NextMove, other.NextMove)
                && other.Creature.CurrentHp == otherHp, "all monster actions are disabled outside training");
        }
        finally
        {
            Call("Reset");
            stubs.UnpatchAll(stubs.Id);
            lockEnemies.SetValue(null, oldLock);
            active.SetValue(null, null);
            owner.SetValue(null, null);
            turnField.SetValue(cm, oldTurn);
            TestMode.IsOn = testing;
        }
    }
}
