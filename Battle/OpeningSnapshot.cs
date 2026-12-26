using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

// One in-memory checkpoint per fight. It never uses the game's save slot,
// preset exports or a reference to the live combat inventory.
internal sealed class OpeningSnapshot
{
    private readonly JsonElement _inventory;
    private readonly SerializableRunRngSet _rng;
    private readonly SerializablePlayerRngSet _playerRng;
    private readonly SerializablePlayerOddsSet _odds;
    private readonly int[]? _order;
    private readonly int _generationFloor;
    internal readonly int? ManualFloor;
    internal readonly MonsterModel[] Picks;
    internal readonly int DifficultyIndex;
    internal readonly string[] Dominions;
    internal readonly OpeningOrder.Deal Deal = new();
    internal string Seed => _rng.Seed!;

    private OpeningSnapshot(Player player)
    {
        var saved = player.ToSerializable();
        _inventory = JsonSerializer.SerializeToElement(saved,
            JsonSerializationUtility.GetTypeInfo<SerializablePlayer>());
        _rng = player.RunState.Rng.ToSerializable();
        _playerRng = saved.Rng;
        _odds = saved.Odds;
        _generationFloor = player.RunState.TotalFloor;
        ManualFloor = TrainingFloor.CurrentFloor;
        _order = OpeningOrder.Export(player);
        // Arena replaces this array on an encounter change and never mutates
        // its entries. Retain its identity for the per-lineup placement map.
        Picks = Arena.Lineup as MonsterModel[] ?? Arena.Lineup.ToArray();
        DifficultyIndex = Difficulty.Ascension;
        Dominions = Difficulty.Dominions;
    }

    internal static OpeningSnapshot? Capture(Player player)
    {
        try { return new OpeningSnapshot(player); }
        catch (Exception ex)
        {
            // An unserializable modded item must not block training or reuse
            // an unrelated prior fight when the user asks to reload.
            Plugin.Log.Warn("本场无法记录开局 " + ex);
            return null;
        }
    }

    private SerializablePlayer Read() =>
        _inventory.Deserialize(JsonSerializationUtility.GetTypeInfo<SerializablePlayer>())
        ?? throw new InvalidDataException(Lang.Text("缺少开局配置"));

    internal Player Restore()
    {
        var saved = Read();
        var player = Player.FromSerializable(saved);
        if (!player.Deck.Cards.Select(c => c.Id).SequenceEqual(saved.Deck.Select(c => c.Id)) ||
            !player.Relics.Select(r => r.Id).SequenceEqual(saved.Relics.Select(r => r.Id)) ||
            saved.Potions.Any(v => player.PotionSlots[v.SlotIndex]?.Id != v.Id))
            throw new InvalidDataException(Lang.Text("开局配置中的物品不可用"));
        OpeningOrder.Import(player, _order);
        return player;
    }

    // Creating a new run initializes the player RNG even on a restored player.
    // Restore both streams after initialization, before encounter generation.
    internal void RestoreRandomness(Player player)
    {
        player.RunState.Rng.LoadFromSerializable(_rng);
        player.PlayerRng.LoadFromSerializable(_playerRng);
        player.PlayerOdds.LoadFromSerializable(_odds);
        if (ManualFloor == null) TrainingFloor.RestoreProgress(_generationFloor);
    }
}
