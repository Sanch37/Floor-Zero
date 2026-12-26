using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace TrainingGround;

internal static partial class Presets
{
    internal static bool RecoverySaved { get; set; }

    // Capture the applied difficulty before tearing down the old run. At this
    // point the picker can already be showing the incoming preset's difficulty.
    internal static Data CaptureRecovery(Player player, MonsterModel opponent, int level, string[] dominions)
    {
        var inventory = JsonSerializer.SerializeToElement(player.ToSerializable(),
            JsonSerializationUtility.GetTypeInfo<SerializablePlayer>());
        var data = new Data(1, Lang.Fmt($"自动恢复 {DateTime.Now:MM-dd HH:mm:ss}"),
            Lang.Fmt($"{player.Character.Id.Entry} · {player.Deck.Cards.Count} 张牌"), opponent.Id.Entry, level,
            dominions, inventory, TrainingFloor.CurrentFloor, Arena.Lineup.Select(m => m.Id.Entry).ToArray(),
            OpeningOrder.Export(player)) { MapId = SavedMap(opponent) };
        try
        {
            var battle = data with { Field = FormationEditor.CaptureField() };
            ValidateField(battle);
            return battle;
        }
        catch (Exception e)
        {
            Plugin.Log.Warn("仅备份构筑和对手，无法读取站位或怪物状态 " + e.Message);
            return data;
        }
    }

    internal static void SaveRecovery(Data data)
    {
        try
        {
            WriteLocal(Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".json"), JsonSerializer.Serialize(data, Options));
            RecoverySaved = true;
            Plugin.Log.Warn("已另存训练预设 " + data.Name);
        }
        catch (Exception e) { Plugin.Log.Error("无法另存恢复预设 " + e); }
    }
}
