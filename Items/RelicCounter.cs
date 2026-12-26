using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;

namespace TrainingGround;

// Only edit counters whose actual trigger state is known. Some relics display
// the combat turn or count history entries, neither of which belongs to the relic.
internal sealed class RelicCounter
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly RelicModel _relic;
    private readonly Action<int> _write;
    internal int Maximum { get; }
    internal int Amount => _relic.DisplayAmount;

    private RelicCounter(RelicModel relic, int maximum, Action<int> write)
    {
        _relic = relic;
        Maximum = maximum;
        _write = write;
    }

    internal bool Set(int value)
    {
        if (value < 0 || value > Maximum || !Arena.Ready || Arena.Player is not { } player ||
            !player.Relics.Any(r => ReferenceEquals(r, _relic)) || _relic.IsMelted) return false;
        _write(value);
        ResourceRules.NotifyChanged();
        return Amount == value;
    }

    internal static RelicCounter? Bind(RelicModel relic)
    {
        if (!relic.IsMutable || relic.IsMelted) return null;
        try
        {
            // Preserve completed cycles on relics that store a running total.
            // The setters also raise DisplayAmountChanged and update the glow.
            RelicCounter Cycle(int threshold, Action<int> set) => new(relic, threshold - 1, set);
            RelicCounter Turns(Action<int> set)
            {
                int last = relic.DynamicVars["Turns"].IntValue - 1;
                return new(relic, last, n =>
                {
                    set(n);
                    relic.Status = n == last ? RelicStatus.Active : RelicStatus.Normal;
                });
            }

            RelicCounter? counter = relic switch
            {
                PenNib => Property(relic, nameof(PenNib.AttacksPlayed), 9),
                Nunchaku r => Cycle(r.DynamicVars.Cards.IntValue, n => r.AttacksPlayed += n - r.DisplayAmount),
                IronClub r => Cycle(r.DynamicVars.Cards.IntValue, n => r.CardsPlayed += n - r.DisplayAmount),
                Kunai or Shuriken or Kusarigama or OrnamentalFan =>
                    Property(relic, "AttacksPlayedThisTurn", relic.DynamicVars.Cards.IntValue - 1, cumulative: true),
                LetterOpener => Property(relic, "SkillsPlayedThisTurn", relic.DynamicVars.Cards.IntValue - 1, cumulative: true),
                BrilliantScarf => Property(relic, "CardsPlayedThisTurn", relic.DynamicVars.Cards.IntValue - 1),
                TuningFork => Property(relic, nameof(TuningFork.SkillsPlayed), relic.DynamicVars.Cards.IntValue - 1),
                JossPaper r => Cycle(r.DynamicVars["ExhaustAmount"].IntValue, n => r.CardsExhausted = n),
                GalacticDust r => Cycle(r.DynamicVars.Stars.IntValue, n => r.StarsSpent = n),
                Metronome => Property(relic, "OrbsChanneled", relic.DynamicVars["OrbCount"].IntValue - 1),
                HappyFlower r => Turns(n => r.TurnsSeen = n),
                FakeHappyFlower r => Turns(n => r.TurnsSeen = n),
                Pendulum r => Turns(n => r.TurnsSeen = n),
                PollinousCore r => Cycle(r.DynamicVars["Turns"].IntValue, n => r.TurnsSeen = n),
                BookOfFiveRings r => Cycle(r.DynamicVars.Cards.IntValue, n => r.CardsAdded += n - r.DisplayAmount),
                FishingRod r => Cycle(r.DynamicVars["Combats"].IntValue, n => r.CombatsSeen += n - r.DisplayAmount),
                PaelsWing r => Cycle(r.DynamicVars["Sacrifices"].IntValue, n => r.RewardsSacrificed += n - r.DisplayAmount),
                Girya r => new(r, Girya.maxLifts, n => r.TimesLifted = n),
                Byrdpip r => new(r, Byrdpip.playsToEvolve, n => r.SwoopsPlayed = n),
                PumpkinCandle r => new(r, PlayerTools.MaxValue, n => r.KindleCount = n),
                SwordOfStone r => Cycle(r.DynamicVars["Elites"].IntValue, n => r.ElitesDefeated = n),
                Pocketwatch r => Pocket(r),
                _ => InkBottle(relic)
            };
            // Some counters temporarily show the threshold during the activation animation.
            return counter is { Maximum: >= 0, Amount: >= 0 } && counter.Amount <= counter.Maximum ? counter : null;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warn($"无法读取遗物计数 {relic.Id} {ex.Message}");
            return null;
        }
    }

    private static RelicCounter? Property(RelicModel relic, string name, int max, bool cumulative = false)
    {
        var property = relic.GetType().GetProperty(name, Members);
        if (property?.PropertyType != typeof(int) || property.GetMethod == null || property.SetMethod == null) return null;
        var read = property.GetMethod.CreateDelegate<Func<int>>(relic);
        var write = property.SetMethod.CreateDelegate<Action<int>>(relic);
        return new(relic, max, n => write(cumulative ? read() - relic.DisplayAmount + n : n));
    }

    private static RelicCounter? Pocket(Pocketwatch relic)
    {
        var field = typeof(Pocketwatch).GetField("_cardsPlayedThisTurn", Members);
        var refresh = typeof(Pocketwatch).GetMethod("RefreshCounter", Members)?.CreateDelegate<Action>(relic);
        if (field == null || refresh == null) return null;
        return new(relic, PlayerTools.MaxValue, n => { field.SetValue(relic, n); refresh(); });
    }

    private static RelicCounter? InkBottle(RelicModel relic)
    {
        // Ink Bottle comes from ports. Limit reflection to the named relic and
        // a writable play counter, never arbitrary integer fields on mod relics.
        if (relic.GetType().Name is not ("InkBottle" or "InkBottleRelic") &&
            !relic.Id.Entry.EndsWith("INK_BOTTLE", StringComparison.OrdinalIgnoreCase)) return null;
        int max = relic.DynamicVars.TryGetValue("Cards", out var cards) && cards.IntValue > 1 ? cards.IntValue - 1 : 9;
        var counter = Property(relic, "CardsPlayed", max, cumulative: true) ?? Property(relic, "Counter", max);
        var refresh = typeof(RelicModel).GetMethod("InvokeDisplayAmountChanged", Members)?.CreateDelegate<Action>(relic);
        if (counter == null || refresh == null) return counter;
        // A port can expose an auto-property and emit the HUD signal only after a card is played.
        return new(relic, max, n =>
        {
            bool notified = false;
            void Changed() => notified = true;
            relic.DisplayAmountChanged += Changed;
            try { counter._write(n); }
            finally { relic.DisplayAmountChanged -= Changed; }
            if (!notified) refresh();
        });
    }
}
