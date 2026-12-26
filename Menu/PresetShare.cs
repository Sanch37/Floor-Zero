using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

internal static partial class Presets
{
    private const string Prefix = "FZ1-";
    private const int MaxBytes = 1024 * 1024;

    // Export build data only. Don't include multiplayer IDs, discoveries, unlock
    // history, relic grab bags or the source player's random number generators.
    private static JsonElement PublicInventory(JsonElement source) =>
        JsonSerializer.SerializeToElement(source.EnumerateObject().Where(x => x.Name is
            "character_id" or "max_hp" or "max_energy" or "max_potion_slot_count" or "gold" or
            "base_orb_slot_count" or "deck" or "relics" or "potions").ToDictionary(x => x.Name, x => x.Value), Options);

    internal static string Share(Data data)
    {
        var payload = data with { Inventory = PublicInventory(data.Inventory), Summary = "" };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Options);
        if (bytes.Length > MaxBytes) throw new InvalidDataException(Lang.Text("预设过大"));
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, true)) gzip.Write(bytes);
        return Prefix + Convert.ToBase64String(compressed.ToArray());
    }

    internal static Data Import(string code)
    {
        if (code.Length > MaxBytes * 2 || !code.TrimStart().StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException(Lang.Text("剪贴板中没有第零层分享码"));
        using var source = new MemoryStream(Convert.FromBase64String(code.Trim()[Prefix.Length..]));
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var content = new MemoryStream();
        var block = new byte[8192];
        int n;
        while ((n = gzip.Read(block, 0, block.Length)) > 0)
        {
            if (content.Length + n > MaxBytes) throw new InvalidDataException(Lang.Text("预设过大"));
            content.Write(block, 0, n);
        }
        var data = Read(Encoding.UTF8.GetString(content.ToArray()));
        if (data.Name.Length > 128 || string.IsNullOrWhiteSpace(data.Name) || data.Name.Any(char.IsControl) ||
            data.DifficultyIndex is < 0 or > Difficulty.Dread || data.Dominions.Length > 1 ||
            data.Dominions.Length > 0 && data.DifficultyIndex != Difficulty.Dread)
            throw new InvalidDataException(Lang.Text("预设名称、难度或支配无效"));
        if (data.Dominions is [var id] && !Difficulty.Choices.Any(c => c.Id == id))
            throw Missing(Lang.Text("支配"), id);
        var picks = ResolveLineup(data);
        var saved = PublicInventory(data.Inventory).Deserialize(JsonSerializationUtility.GetTypeInfo<SerializablePlayer>())
            ?? throw new InvalidDataException(Lang.Text("缺少角色配置"));
        var hero = Arena.Heroes.FirstOrDefault(h => h.Id == saved.CharacterId)
            ?? throw Missing(Lang.Text("角色"), saved.CharacterId?.Entry);
        if (saved.MaxHp is < 1 or > 1000000 || saved.MaxEnergy is < 0 or > 9999 ||
            saved.Gold < 0 || saved.MaxPotionSlotCount is < 0 or > 128 || saved.BaseOrbSlotCount is < 0 or > 128 ||
            saved.Deck == null || saved.Relics == null || saved.Potions == null ||
            saved.Deck.Count > 2048 || saved.Relics.Count > 1024 || saved.Potions.Count > saved.MaxPotionSlotCount ||
            saved.Potions.Any(p => p == null || p.SlotIndex < 0 || p.SlotIndex >= saved.MaxPotionSlotCount) ||
            saved.Potions.Select(p => p.SlotIndex).Distinct().Count() != saved.Potions.Count ||
            saved.Deck.Any(c => c == null || c.CurrentUpgradeLevel is < 0 or > 999) ||
            saved.Deck.Sum(c => c.CurrentUpgradeLevel) > 10000)
            throw new InvalidDataException(Lang.Text("预设中的物品或数值无效"));

        CheckItems(saved);
        // Fill private fields from a new local player. Never load the current
        // run or change its selected difficulty as a side effect of importing.
        var clean = Player.CreateForNewRun(hero, SaveManager.Instance.GenerateUnlockStateFromProgress(), 1UL).ToSerializable();
        clean.MaxHp = clean.CurrentHp = saved.MaxHp;
        clean.MaxEnergy = saved.MaxEnergy;
        clean.MaxPotionSlotCount = saved.MaxPotionSlotCount;
        clean.Gold = saved.Gold;
        clean.BaseOrbSlotCount = saved.BaseOrbSlotCount;
        clean.Deck = saved.Deck;
        clean.Relics = saved.Relics;
        clean.Potions = saved.Potions;
        string level = data.DifficultyIndex == Difficulty.Dread ? Lang.Text("恐惧") : $"A{data.DifficultyIndex}";
        var result = data with
        {
            Name = data.Name.Trim(),
            MapId = ResolveMap(data, picks)?.Id.Entry,
            Summary = Lang.Fmt($"{SelectionUi.NameOf(hero)}  ·  {OpponentName(picks[0], picks.Length)}  ·  {level}  ·  {saved.Deck.Count} 张牌"),
            Inventory = JsonSerializer.SerializeToElement(clean, JsonSerializationUtility.GetTypeInfo<SerializablePlayer>())
        };
        var restored = Decode(result);
        if (!restored.Deck.Cards.Select(c => (c.Enchantment?.Id, c.CurrentUpgradeLevel))
                .SequenceEqual(saved.Deck.Select(c => (c.Enchantment?.Id, c.CurrentUpgradeLevel))))
            throw new InvalidDataException(Lang.Text("预设中的附魔或卡牌等级不可用"));
        return result;
    }
}
