// Minimal test doubles for the optional resource contracts. Compiled only into
// the isolated scenario runner. Verify.csx separately checks the installed APIs.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace BaseLib.Abstracts
{
    public sealed class Counter(string id)
    {
        public string Id => id;
        public Player? Owner { get; set; }
        public int Amount { get; set; }
    }

    public static class CustomResources<T>
    {
        public static readonly Counter Value = new(typeof(T).Name);
        public static CardModel? Card;
        public static int Cost;
        public static int Reads;
        public static int CanonicalCost(CardModel card) => card == Card ? Cost : -1;
        public static Counter Get(PlayerCombatState state) { Reads++; return Value; }
    }

    public sealed class Handler(Func<PlayerCombatState, Counter> get)
    {
        public Func<PlayerCombatState, Counter> GetResource => get;
    }

    internal static class CustomResourcePatches
    {
        internal static readonly List<Handler> RegisteredResources =
        [
            new(CustomResources<float>.Get), new(CustomResources<int>.Get), new(CustomResources<long>.Get)
        ];
    }
}

namespace STS2RitsuLib.Combat.SecondaryResources
{
    public sealed class Definition(string id)
    {
        public string Id => id;
        public int MinAmount => 0;
        public int HardMaxAmount => 50;
        public bool ClampToMaxAmount => true;
    }

    public static class ModSecondaryResourceRegistry
    {
        public static Definition[] GetDefinitionsSnapshot() => [new("foreign"), new("coin"), new("ink")];
    }

    public static class SecondaryResourceCmd
    {
        public static readonly Dictionary<string, int> Balances = new();
        public static int Get(Player p, string id) => Balances.GetValueOrDefault(id);
        public static int? GetMax(Player p, string id) => id == "ink" ? 6 : null;
        public static Task<int> Set(Player p, string id, int n, AbstractModel? from) =>
            Task.FromResult(Balances[id] = n);
    }

    public sealed class Costs
    {
        public IReadOnlyList<string> ResourceIds => ["COIN"];
    }

    public sealed class Use
    {
        public string UseId => "foreign";
        public string ResourceId => "ink";
    }

    public sealed class Uses
    {
        public IReadOnlyList<Use> Snapshot() => [new()];
    }

    public static class SecondaryResourceCardExtensions
    {
        public static CardModel? PayingCard;
        public static bool TryGetSecondaryCosts(CardModel card, out Costs costs)
        {
            costs = new();
            return card == PayingCard;
        }

        public static bool TryGetSecondaryResourceUses(CardModel card, out Uses uses)
        {
            uses = new();
            return card == PayingCard;
        }
    }
}
