using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace TrainingGround;

internal static partial class Presets
{
    internal sealed record FieldPoint(float X, float Y, bool CrabOffset = false);
    internal sealed record FieldHealth(int Current, int Maximum);
    internal sealed record FieldEntry(BattleRules.Seat Seat, FieldPoint? Position = null,
        FieldHealth? Health = null, string[]? Cycle = null);

    // An encounter can add several linked enemies to one pick. Never resolve a
    // saved target by monster ID alone or redirect a missing seat to a summon.
    private static void ValidateField(Data data)
    {
        if (data.Field == null) return;
        if (data.Field.Length > 2048) throw new InvalidDataException(Lang.Text("预设中的战场目标过多"));
        int count = data.Lineup?.Length ?? 1;
        var seats = new HashSet<(int, int)>();
        var crabs = new HashSet<int>();
        static bool ValidKey(string? id) => !string.IsNullOrWhiteSpace(id) &&
            id.Length <= 256 && !id.Any(char.IsControl);
        foreach (var entry in data.Field)
        {
            if (entry == null || entry is { Position: null, Health: null, Cycle: null })
                throw new InvalidDataException(Lang.Text("预设中的战场设置为空"));
            var seat = entry.Seat;
            if ((uint)seat.Pick >= (uint)count || seat.Member is < 0 or > 2047 ||
                !ValidKey(seat.Monster) || seat.Slot != null && !ValidKey(seat.Slot) ||
                !seats.Add((seat.Pick, seat.Member)))
                throw new InvalidDataException(Lang.Text("怪物在编队中的位置无效或重复"));
            if (entry.Position is { } point && (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
                Math.Abs(point.X) > 8192 || Math.Abs(point.Y) > 8192 ||
                point.CrabOffset && (seat.Monster is not ("CRUSHER" or "ROCKET") || !crabs.Add(seat.Pick))))
                throw new InvalidDataException(Lang.Text("预设中的怪物站位无效"));
            if (entry.Health is { } hp && (hp.Maximum is < 1 or > Behaviors.HpLimit ||
                hp.Current < 1 || hp.Current > hp.Maximum))
                throw new InvalidDataException(Lang.Text("预设中的怪物生命无效"));
            if (entry.Cycle is { } cycle && (cycle.Length is < 1 or > Behaviors.CycleLimit ||
                cycle.Any(id => !ValidKey(id))))
                throw new InvalidDataException(Lang.Text("预设中的意图循环无效"));
        }
    }

    private static FieldEntry[]? _pendingField;

    // Only compact fields that belonged to the requested opponents. Match
    // physical slots, including duplicates, and keep each companion's member ID.
    private static Data RemapStartField(Data data, string[] requested, int[] kept, string[] enemies)
    {
        if (data.Field is not { Length: > 0 }) return data;
        var playable = ForBattle(data);
        if (!(playable.Lineup ?? [playable.Enemy]).SequenceEqual(requested)) return data;
        var field = new List<FieldEntry>();
        foreach (var entry in playable.Field!)
        {
            int pick = Array.IndexOf(kept, entry.Seat.Pick);
            if (pick >= 0) field.Add(entry with { Seat = entry.Seat with { Pick = pick } });
        }
        return playable with { Enemy = enemies[0], Lineup = enemies, Field = field.ToArray() };
    }

    // Queue only after the new encounter has loaded. The main menu allows a
    // different opponent to be chosen independently of the starting build.
    internal static void QueueField(Data? data)
    {
        _pendingField = null;
        if (data?.Field is not { Length: > 0 }) return;
        var playable = ForBattle(data);
        if (playable.Field is not { Length: > 0 } field ||
            !(playable.Lineup ?? [playable.Enemy]).SequenceEqual(Arena.Lineup.Select(m => m.Id.Entry))) return;
        _pendingField = field;
    }

    internal static void ApplyQueuedField(NCombatRoom room)
    {
        if (_pendingField is not { } field || !Behaviors.CanRestoreField) return;
        _pendingField = null;
        if (FormationEditor.ApplyField(room, field) is { } warning) Arena.Notify(warning);
    }
}
