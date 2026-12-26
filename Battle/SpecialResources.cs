using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace TrainingGround;

// A framework can register the resources of every installed character. Match the
// current character's payment data first, even before the first point is earned.
internal sealed class SpecialResources
{
    private static SpecialResources? _current;
    private readonly Player _player;
    private readonly PlayerCombatState _state;
    private readonly Dictionary<string, ExtraResource> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ExtraResource> _choices = new();
    private readonly HashSet<ExtraResource> _characterOrCounter = [];
    private readonly HashSet<ExtraResource> _cardCosts = [];
    private bool _cardsChanged;
    private readonly List<Action<Lazy<CardModel[]>>> _scanners = new();
    internal IReadOnlyList<ExtraResource> Choices
    {
        get
        {
            if (_cardsChanged) RefreshCards();
            return _choices;
        }
    }
    internal bool NativeFirst { get; private set; }

    private SpecialResources(Player player)
    {
        _player = player;
        _state = player.PlayerCombatState!;
    }

    internal static void Reset()
    {
        if (_current != null)
            foreach (var resource in _current._choices) resource.Detach();
        _current = null;
    }

    internal static SpecialResources For(Player player)
    {
        if (_current != null && _current._player == player && _current._state == player.PlayerCombatState)
            return _current;
        Reset();
        var resources = _current = new SpecialResources(player);
        if (Arena.Ready && Arena.Player == player && player.PlayerCombatState != null)
            resources.Discover();
        return resources;
    }

    // Visible counters can also appear later, e.g. when a training card grants a
    // new resource. Reuse the same entry when a skin recreates the counter.
    internal ExtraResource? Include(bool basic, object data) => Register(basic, data, _characterOrCounter);

    private ExtraResource? Register(bool basic, object data, HashSet<ExtraResource> source)
    {
        if (!Arena.Ready || Arena.Player != _player || _player.PlayerCombatState != _state ||
            data.GetType().GetProperty("Id")?.GetValue(data) is not string id || string.IsNullOrWhiteSpace(id))
            return null;
        if (basic && !ReferenceEquals(data.GetType().GetProperty("Owner")?.GetValue(data), _player)) return null;
        string key = (basic ? "base/" : "ritsu/") + id;
        if (!_known.TryGetValue(key, out var entry))
        {
            entry = ExtraResource.FromDefinition(_player, basic, data);
            if (entry == null) return null;
            _known.Add(key, entry);
            _choices.Add(entry);
        }
        source.Add(entry);
        return entry;
    }

    private void Discover()
    {
        // Do not load optional mods. Skip card enumeration entirely if neither
        // framework has registered costs. Only inspect a given pool once per fight.
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                switch (assembly.GetName().Name)
                {
                    case "BaseLib": _scanners.Add(cards => ScanBase(assembly, cards)); break;
                    case "STS2-RitsuLib.Runtime": _scanners.Add(cards => ScanRitsu(assembly, cards)); break;
                }
            }
            catch (Exception e) { Report(e); }
        }
        // Find the character's own costs before adding off-class training cards.
        Scan(new Lazy<CardModel[]>(CharacterCards));
        _characterOrCounter.UnionWith(_cardCosts);
        try { NativeFirst = _choices.Count == 0 && _player.Character.ShouldAlwaysShowStarCounter; }
        catch (Exception e) { Report(e); }
        RefreshCards();
    }

    internal void Track(CardModel card) =>
        Scan(new Lazy<CardModel[]>(() => [card, card.CanonicalInstance]));

    // Coalesce destructive edits until either the HUD or the tools panel needs the
    // result. Moving cards between piles and normal HUD ticks never trigger a scan.
    internal static void CardsChanged(Player player)
    {
        if (_current is { } current && current._player == player && current._state == player.PlayerCombatState &&
            current._scanners.Count != 0) current._cardsChanged = true;
    }

    private void RefreshCards()
    {
        _cardsChanged = false;
        _cardCosts.Clear();
        // Some frameworks attach costs only to the template. Include both forms,
        // just as Track does, and keep cards generated independently of the deck.
        Scan(new Lazy<CardModel[]>(() =>
        {
            var cards = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
            foreach (var card in _state.AllCards)
            {
                cards.Add(card);
                if (card.CanonicalInstance is { } template) cards.Add(template);
            }
            return cards.ToArray();
        }));
        foreach (var (key, resource) in _known)
        {
            if (_characterOrCounter.Contains(resource) || _cardCosts.Contains(resource)) continue;
            resource.Detach();
            _choices.Remove(resource);
            _known.Remove(key);
        }
    }

    private void Scan(Lazy<CardModel[]> cards)
    {
        foreach (var scanner in _scanners)
        {
            try { scanner(cards); }
            catch (Exception e) { Report(e); }
        }
    }

    private CardModel[] CharacterCards()
    {
        var character = _player.Character;
        var assembly = character.GetType().Assembly;
        var cards = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        try
        {
            cards.UnionWith(character.StartingDeck);
            // AllCards includes cards injected into the pool by unrelated mods.
            if (assembly != typeof(CharacterModel).Assembly)
            {
                var pool = character.CardPool;
                var poolAssembly = pool.GetType().Assembly;
                foreach (var card in pool.AllCards)
                    if (card.GetType().Assembly == assembly || card.GetType().Assembly == poolAssembly)
                        cards.Add(card);
            }
        }
        catch (Exception e) { Report(e); }
        return cards.ToArray();
    }

    private void ScanBase(Assembly lib, Lazy<CardModel[]> cards)
    {
        const string ns = "BaseLib.Abstracts.";
        var registry = lib.GetType(ns + "CustomResourcePatches")?.GetField("RegisteredResources",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (registry?.GetValue(null) is not IEnumerable handlers) return;
        foreach (object handler in handlers)
        {
            try
            {
                if (handler.GetType().GetProperty("GetResource")?.GetValue(handler)
                    is not Func<PlayerCombatState, object> get) continue;
                // The handler points to CustomResources<T>.Get. Inspect the costs
                // before calling Get, which can lazily initialize a resource.
                var type = get.Method.DeclaringType;
                if (type?.IsGenericType != true || type.GetGenericTypeDefinition() != lib.GetType(ns + "CustomResources`1"))
                    continue;
                var cost = type.GetMethod("CanonicalCost")!.CreateDelegate<Func<CardModel, int>>();
                // -1 means absent. Zero and int.MinValue (X) are both valid costs.
                if (cards.Value.Any(card => cost(card) != -1)) Register(true, get(_state), _cardCosts);
            }
            catch (Exception e) { Report(e); }
        }
    }

    private void ScanRitsu(Assembly lib, Lazy<CardModel[]> cards)
    {
        const string ns = ExtraResource.Ritsu;
        var registry = lib.GetType(ns + "ModSecondaryResourceRegistry");
        if (registry?.GetMethod("GetDefinitionsSnapshot")?.Invoke(null, null) is not object[] { Length: > 0 } definitions)
            return;
        var extensions = lib.GetType(ns + "SecondaryResourceCardExtensions");
        var costs = extensions?.GetMethod("TryGetSecondaryCosts");
        var uses = extensions?.GetMethod("TryGetSecondaryResourceUses");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards.Value)
        {
            object?[] args = [card, null];
            if (costs?.Invoke(null, args) is true && args[1] is { } set &&
                set.GetType().GetProperty("ResourceIds")?.GetValue(set) is IEnumerable<string> names)
                ids.UnionWith(names);
            args[1] = null;
            if (uses?.Invoke(null, args) is true && args[1] is { } payments &&
                payments.GetType().GetMethod("Snapshot")?.Invoke(payments, null) is IEnumerable lines)
                foreach (object line in lines)
                    if (line.GetType().GetProperty("ResourceId")?.GetValue(line) is string id) ids.Add(id);
        }
        foreach (var definition in definitions)
        {
            try
            {
                if (definition.GetType().GetProperty("Id")?.GetValue(definition) is string id && ids.Contains(id))
                    Register(false, definition, _cardCosts);
            }
            catch (Exception e) { Report(e); }
        }
    }

    private static void Report(Exception error) =>
        Plugin.Log.Error("训练场跳过了无法识别的特殊资源 " + error.GetBaseException().Message);
}
