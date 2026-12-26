using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace TrainingGround;

// Optional resource adapters. The panel and the HUD share the same live balance and refill target.
internal sealed class ExtraResource
{
    internal const string BaseCounter = "BaseLib.BaseLibScenes.NAdditionalResourceDisplay";
    internal const string Ritsu = "STS2RitsuLib.Combat.SecondaryResources.";
    internal const string RitsuCounter = Ritsu + "NSecondaryResourceCounter";
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private static ExtraResource? _pending;

    private readonly Player _player;
    private readonly PlayerCombatState? _state;
    private readonly Func<int> _maximum, _read;
    private readonly Func<int, Task> _write;
    private Func<bool>? _owned;
    private int? _budget;
    private bool _failed;
    private string? _preferenceKey;

    internal ExtraResource(Player player, string name, int minimum, Func<int> maximum,
        Func<int> read, Func<int, Task> write)
    {
        _player = player;
        _state = player.PlayerCombatState;
        Name = name;
        Minimum = minimum;
        _maximum = maximum;
        _read = read;
        _write = write;
    }

    private bool Current => _state != null && ReferenceEquals(Arena.Player, _player) &&
        ReferenceEquals(_state, _player.PlayerCombatState);
    internal static bool Busy => _pending?.Current == true;
    internal string Name { get; }
    internal int Minimum { get; }
    internal int Maximum => Math.Max(Minimum, Read(_maximum));
    internal int Amount => Read(_read);
    internal bool Infinite => _budget.HasValue && Current;
    internal bool Usable => Current && !_failed;
    internal void Detach()
    {
        _budget = null;
        _failed = true;
    }

    private static Type? CounterType(Type? type)
    {
        for (; type != null && type != typeof(Control); type = type.BaseType)
            if (type.FullName is BaseCounter or RitsuCounter) return type;
        return null;
    }

    private sealed record CounterFields(bool Basic, FieldInfo Owner, FieldInfo Slot);
    private static readonly Dictionary<Type, CounterFields?> Counters = new();

    // NodeAdded also fires for cards, tips and other controls. Inspect each type
    // once and leave unknown versions of either optional framework alone.
    private static CounterFields? Counter(Type type)
    {
        if (Counters.TryGetValue(type, out var cached)) return cached;
        var framework = CounterType(type);
        if (framework != null)
        {
            bool basic = framework.FullName == BaseCounter;
            if (framework.GetField(basic ? "_player" : "_boundPlayer", Fields) is { } owner &&
                framework.GetField(basic ? "_resource" : "_definition", Fields) is { } slot)
                cached = new CounterFields(basic, owner, slot);
        }
        return Counters[type] = cached;
    }

    internal static bool IsCounter(Type type) => Counter(type) != null;

    internal static ExtraResource? Bind(Control node, Player player, out Func<bool> attached)
    {
        attached = () => false;
        if (!Arena.Ready || !ReferenceEquals(Arena.Player, player) || player.PlayerCombatState == null ||
            !GodotObject.IsInstanceValid(node) || !node.IsNodeReady() || !node.IsVisibleInTree() ||
            node.IsQueuedForDeletion() || Counter(node.GetType()) is not { } fields) return null;
        try
        {
            if (!ReferenceEquals(fields.Owner.GetValue(node), player) || fields.Slot.GetValue(node) is not { } data)
                return null;
            var resource = SpecialResources.For(player).Include(fields.Basic, data);
            if (resource == null) return null;
            attached = () => GodotObject.IsInstanceValid(node) && node.IsInsideTree() &&
                !node.IsQueuedForDeletion() && ReferenceEquals(fields.Owner.GetValue(node), player) &&
                ReferenceEquals(fields.Slot.GetValue(node), data);
            return resource;
        }
        catch (Exception)
        {
            // Unknown framework version or an incompletely configured counter.
            return null;
        }
    }

    internal static ExtraResource? FromDefinition(Player player, bool basic, object data)
    {
        var model = data.GetType();
        object? Property(string key) => model.GetProperty(key)?.GetValue(data);
        if (Property("Id") is not string id || string.IsNullOrWhiteSpace(id)) return null;
        string table = Property("EffectiveLocTable") as string ?? "static_hover_tips";
        string title = Property("EffectiveTitleKey") as string ?? id + ".title";
        string name = id;
        try
        {
            if (LocString.GetIfExists(table, title)?.GetRawText() is { Length: > 0 } text) name = text;
        }
        catch (Exception) { /* Missing translations should not disable a usable resource. */ }

        ExtraResource resource;
        if (basic)
        {
            if (!ReferenceEquals(Property("Owner"), player) ||
                model.GetProperty("Amount") is not { CanRead: true, CanWrite: true } amount ||
                amount.PropertyType != typeof(int)) return null;
            // BaseLib's Max is the turn reset amount. The Amount setter handles
            // resource-specific bounds and dispatches AmountChanged to the UI.
            resource = new(player, name, 0, () => PlayerTools.MaxValue,
                amount.GetMethod!.CreateDelegate<Func<int>>(data), value =>
                {
                    amount.SetValue(data, value);
                    return Task.CompletedTask;
                });
            resource._owned = () => ReferenceEquals(Property("Owner"), player);
        }
        else
        {
            var cmd = model.Assembly.GetType(Ritsu + "SecondaryResourceCmd", throwOnError: true)!;
            var get = cmd.GetMethod("Get")!.CreateDelegate<Func<Player, string, int>>();
            var max = cmd.GetMethod("GetMax")!.CreateDelegate<Func<Player, string, int?>>();
            var set = cmd.GetMethod("Set")!.CreateDelegate<Func<Player, string, int, AbstractModel?, Task<int>>>();
            if (Property("MinAmount") is not int min || Property("HardMaxAmount") is not int hard ||
                Property("ClampToMaxAmount") is not bool clamp || hard < min) return null;
            resource = new(player, name, min,
                () => clamp ? Math.Min(hard, max(player, id) ?? hard) : hard,
                () => get(player, id), value => set(player, id, value, null));
        }
        resource._preferenceKey = (basic ? "base/" : "ritsu/") + id;
        if (TrainingPreferences.Includes(player, resource._preferenceKey))
            resource._budget = Math.Clamp(resource.Amount > 0 ? resource.Amount : 5, resource.Minimum, resource.Maximum);
        return resource;
    }

    private int Read(Func<int> getter)
    {
        if (!Current || _failed) return Minimum;
        try { return getter(); }
        catch (Exception error) { Fail(error); return Minimum; }
    }

    internal async void Click(int direction, bool shift)
    {
        await Adjust(direction, shift);
        if (direction == 0 && Current && _preferenceKey != null)
            TrainingPreferences.SetExtra(_player, _preferenceKey, Infinite);
    }

    internal Task SetAmount(int value) => Adjust(null, false, value);

    internal void Refill()
    {
        if (Infinite) _ = Adjust(null, false);
    }

    // With no exact value or direction this is a top-up. Keep the original payment intact
    // so X costs, histories and on-spend effects still receive the amount spent.
    private async Task Adjust(int? direction, bool shift, int? exact = null)
    {
        if (_failed || !Current || !Arena.Ready || Arena.Editing || _state!.Phase != PlayerTurnPhase.Play) return;
        try
        {
            if (_owned?.Invoke() == false) { Detach(); return; }
            if (direction == 0 && Infinite) { _budget = null; return; }
            int before = _read();
            if (exact == null && direction == null && before >= _budget) return;
            int max = Math.Max(Minimum, _maximum());
            int target;
            if (exact.HasValue)
            {
                target = Math.Clamp(exact.Value, Minimum, max);
                if (Infinite) _budget = target;
                if (before == target) return;
            }
            else if (direction is null or 0)
            {
                _budget ??= Math.Clamp(before > 0 ? before : 5, Minimum, max);
                target = Math.Min(_budget.Value, max);
                if (before >= target) return;
            }
            else
            {
                long delta = Math.Sign(direction.Value) * (shift ? 5L : 1L);
                target = (int)Math.Clamp(before + delta, Minimum, max);
                if (Infinite) _budget = target;
                if (before == target) return;
            }
            _pending = this;
            await _write(target);
            if (!Current || !Arena.Ready) return;
            int after = _read();
            // A custom cap or veto must not turn into a write on every frame.
            if (after < target) _budget = null;
            if (after != before) ResourceRules.NotifyChanged();
        }
        catch (Exception error) { Fail(error); }
        finally { if (_pending == this) _pending = null; }
    }

    private void Fail(Exception error)
    {
        _budget = null;
        if (_failed) return;
        _failed = true;
        Plugin.Log.Error($"训练场已停止调整 {Name}，本场资源接口异常 {error.GetBaseException().Message}");
    }
}
