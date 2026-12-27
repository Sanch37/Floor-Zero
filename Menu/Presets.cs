using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static partial class Presets
{
    private const int Rows = 5;
    private static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static string Folder => ProjectSettings.GlobalizePath("user://TrainingGround/presets");

    // Only the envelope belongs to this mod. The game serializes card upgrades,
    // enchantments, relic fields and potion slots with its own converters.
    internal sealed record Data(int Version, string Name, string Summary, string Enemy, int DifficultyIndex,
        string[] Dominions, JsonElement Inventory, int? Floor = null, string[]? Lineup = null, int[]? DrawOrder = null,
        FieldEntry[]? Field = null)
    {
        // Map labels are localized and the same species can live in two acts.
        // Older files and ordinary A/B inventory slots have no map preference.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? MapId { get; init; }
    }

    private static string? SavedMap(MonsterModel opponent) =>
        Arena.Lineup.Count == 1 && Arena.Lineup[0].Id == opponent.Id ? Arena.LineupMap?.Id.Entry : null;

    internal static ActModel? ResolveMap(Data? data, MonsterModel[] picks)
    {
        if (picks.Length != 1 || data?.MapId is not { Length: > 0 and <= 256 } id ||
            data.Lineup is { Length: > 1 } || data.Enemy != picks[0].Id.Entry) return null;
        // Only accept a map that actually contains the selected monster. A
        // removed act mod must not prevent loading the rest of the build.
        try
        {
            var act = ModelDb.Acts.FirstOrDefault(a => a.Id.Entry == id);
            if (act != null && act.AllEncounters.Any(e => e.AllPossibleMonsters.Any(m => m.Id == picks[0].Id)))
                return act;
        }
        catch (Exception ex) { Plugin.Log.Warn("无法读取预设地图，沿用怪物默认背景 " + ex.Message); }
        return null;
    }

    internal static string ShortenedLineup => Lang.Fmt($"旧编队超过上限，本次仅使用前 {BattleRules.MaxPicks} 位");

    // A local preset can predate the cap. Keep the source record intact,
    // including any members belonging to the original first five picks.
    internal static Data ForBattle(Data data)
    {
        if (data.Lineup is not { Length: > BattleRules.MaxPicks } ids) return data;
        return data with
        {
            Lineup = ids[..BattleRules.MaxPicks],
            Field = data.Field?.Where(entry => entry.Seat.Pick < BattleRules.MaxPicks).ToArray()
        };
    }

    // Older presets only have Enemy. The ordered picks include repeats, and
    // omit dependent monsters because the game creates those on each start.
    private static string[] LineupIds(Data data)
    {
        var ids = data.Lineup ?? [data.Enemy];
        if (ids.Length > BattleRules.MaxPicks) throw new InvalidDataException(BattleRules.LineupLimit);
        if (ids.Length == 0 || ids[0] != data.Enemy) throw new InvalidDataException(Lang.Text("编队首位与预设不符"));
        return ids;
    }

    internal static MonsterModel[] ResolveLineup(Data data)
    {
        var ids = LineupIds(data);
        var available = BattleRules.Monsters.ToDictionary(m => m.Id.Entry, StringComparer.Ordinal);
        return ids.Select(id => !string.IsNullOrEmpty(id) && available.TryGetValue(id, out var monster)
            ? monster : throw Missing(Lang.Text("怪物"), id)).ToArray();
    }

    private static string OpponentName(MonsterModel enemy, int count) =>
        count > 1 ? Lang.Fmt($"自由编队 ×{count}") : SelectionUi.NameOf(enemy);

    private static string FormatSummary(CharacterModel hero, MonsterModel enemy, int picks, int difficulty, int cards)
    {
        string level = difficulty == Difficulty.Dread ? Lang.Text("恐惧") : $"A{difficulty}";
        return Lang.Fmt($"{SelectionUi.NameOf(hero)}  ·  {OpponentName(enemy, picks)}  ·  {level}  ·  {cards} 张牌");
    }

    // Derive browser text from the saved IDs in the current language. An old
    // summary remains useful if a content mod is no longer installed.
    internal static string SummaryText(Data data)
    {
        try
        {
            var saved = data.Inventory.Deserialize(JsonSerializationUtility.GetTypeInfo<SerializablePlayer>())!;
            var hero = Arena.Heroes.First(h => h.Id == saved.CharacterId);
            var enemy = BattleRules.Monsters.First(m => m.Id.Entry == data.Enemy);
            return FormatSummary(hero, enemy, data.Lineup?.Length ?? 1, data.DifficultyIndex, saved.Deck.Count);
        }
        catch { return data.Summary; }
    }

    internal static string Encode(Player player, MonsterModel opponent, string name) =>
        EncodeCore(player, opponent, name, includeField: true);

    private static string EncodeCore(Player player, MonsterModel opponent, string name, bool includeField)
    {
        var snapshot = player.ToSerializable();
        snapshot.DiscoveredCards.Clear();
        snapshot.DiscoveredEnemies.Clear();
        snapshot.DiscoveredEpochs.Clear();
        snapshot.DiscoveredPotions.Clear();
        snapshot.DiscoveredRelics.Clear();
        var inventory = JsonSerializer.SerializeToElement(snapshot, JsonSerializationUtility.GetTypeInfo<SerializablePlayer>());
        string mode = Difficulty.Ascension == Difficulty.Dread ? Lang.Text("恐惧") : $"A{Difficulty.Level}";
        var ids = Arena.Lineup.Count > 1 && Arena.Lineup[0].Id == opponent.Id
            ? Arena.Lineup.Select(m => m.Id.Entry).ToArray() : null;
        string summary = Lang.Fmt($"{SelectionUi.NameOf(player.Character)}  ·  {OpponentName(opponent, ids?.Length ?? 1)}  ·  {mode}  ·  {snapshot.Deck.Count} 张牌");
        var field = includeField && Arena.Player == player && player.Creature.CombatState != null
            ? FormationEditor.CaptureField() : null;
        var data = new Data(1, name, summary, opponent.Id.Entry, Difficulty.Ascension,
            Difficulty.Dominions, inventory, TrainingFloor.CurrentFloor, ids, OpeningOrder.Export(player), field)
        { MapId = includeField ? SavedMap(opponent) : null };
        ValidateField(data);
        return JsonSerializer.Serialize(data, Options);
    }

    internal static Data Read(string json)
    {
        if (JsonSerializer.Deserialize<Data>(json, Options) is not { Version: 1, Name.Length: > 0, Enemy.Length: > 0,
            Inventory.ValueKind: JsonValueKind.Object, Dominions: not null } data || data.Floor is < 0 or > 999999999)
            throw new InvalidDataException(Lang.Text("无法读取这个版本的预设"));
        ValidateField(data);
        return data;
    }

    private static bool ValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && !id.Any(char.IsControl);

    private static InvalidDataException Missing(string kind, string? id)
    {
        if (!ValidId(id))
            return new InvalidDataException(kind + Lang.Text(" ID 无效"));
        return new InvalidDataException(Lang.Fmt($"缺少{kind} {id}，请检查相关模组是否已启用"));
    }

    // Validate before constructing a player, since the game can substitute a
    // deprecated model. Build-only operations ignore an unrelated saved battle.
    private static CharacterModel CheckContents(SerializablePlayer saved, Data? encounter)
    {
        if (saved.Deck == null || saved.Relics == null || saved.Potions == null)
            throw new InvalidDataException(Lang.Text("缺少预设中的物品列表"));
        var missing = new HashSet<(string Kind, string Id)>();
        void Note(string kind, string? id)
        {
            if (!ValidId(id)) throw Missing(kind, id);
            missing.Add((kind, id!));
        }
        void Check<T>(ModelId? id, string kind) where T : AbstractModel
        {
            if (id == null || ModelDb.GetByIdOrNull<AbstractModel>(id) is not T)
                Note(kind, id?.Entry);
        }
        if (encounter != null)
        {
            foreach (var id in LineupIds(encounter))
                if (!BattleRules.Monsters.Any(m => m.Id.Entry == id)) Note(Lang.Text("怪物"), id);
            if (encounter.Dominions is [var power] && !Difficulty.Choices.Any(c => c.Id == power))
                Note(Lang.Text("支配"), power);
        }
        var hero = Arena.Heroes.FirstOrDefault(h => h.Id == saved.CharacterId);
        if (hero == null) Note(Lang.Text("角色"), saved.CharacterId?.Entry);
        foreach (var card in saved.Deck)
        {
            Check<CardModel>(card?.Id, Lang.Text("卡牌"));
            if (card?.Enchantment is { } enchantment) Check<EnchantmentModel>(enchantment.Id, Lang.Text("附魔"));
        }
        foreach (var relic in saved.Relics) Check<RelicModel>(relic?.Id, Lang.Text("遗物"));
        foreach (var potion in saved.Potions) Check<PotionModel>(potion?.Id, Lang.Text("药水"));
        if (missing.Count == 0) return hero!;

        // Keep logs and the one-line notification short. Only an explicit click
        // copies the complete, deduplicated list. Never copy the original payload.
        var first = missing.First();
        var error = missing.Count == 1 ? Missing(first.Kind, first.Id) :
            new InvalidDataException(Lang.Fmt($"缺少 {missing.Count} 项内容，首项为{first.Kind} {first.Id}"));
        error.Data["MissingIds"] = string.Join("\n", missing.GroupBy(item => item.Kind)
            .SelectMany(group => group.Select(item => item.Kind + "  " + item.Id)));
        throw error;
    }

    internal static Player Decode(Data data) => DecodeInventory(data, false);

    // Build swaps keep the test conditions. Full presets bring their own difficulty.
    internal static Player DecodeInventory(Data data, bool useCurrentDifficulty)
    {
        var saved = data.Inventory.Deserialize(JsonSerializationUtility.GetTypeInfo<SerializablePlayer>())
            ?? throw new InvalidDataException(Lang.Text("缺少角色配置"));
        CheckContents(saved, useCurrentDifficulty ? null : data);
        saved.NetId = 1UL;
        saved.UnlockState = SaveManager.Instance.GenerateUnlockStateFromProgress().ToSerializable();
        var order = useCurrentDifficulty
            ? OpeningOrder.ApplyDeckChange(saved, data.DifficultyIndex, data.DrawOrder) : data.DrawOrder;
        var p = Arena.RestoreInventory(saved);
        if (!p.Deck.Cards.Select(c => c.Id).SequenceEqual(saved.Deck.Select(c => c.Id)) ||
            !p.Relics.Select(r => r.Id).SequenceEqual(saved.Relics.Select(r => r.Id)) ||
            saved.Potions.Any(v => p.PotionSlots[v.SlotIndex]?.Id != v.Id))
            throw new InvalidDataException(Lang.Text("部分物品已不可用"));
        OpeningOrder.Import(p, order);
        return p;
    }

    private static bool Available() => Arena.Ready && !Arena.Editing &&
        Arena.Player is { } p && p.Creature.CombatState is { } battle && new TrainingItems(p, battle).CanEdit;

    // Long mod IDs can be clipped by the single-line status labels.
    private static void ShowFullText(Label label)
    {
        label.MouseFilter = Control.MouseFilterEnum.Pass;
        label.MouseEntered += () => label.TooltipText = label.Text;
    }

    internal static void Open()
    {
        if (Blocked || Arena.Player is not { } p || Arena.Opponent is not { } enemy) return;
        if (!Available()) { Arena.Notify(Lang.Text("请在自己的出牌阶段打开训练预设")); return; }
        var shade = new ColorRect { Name = "TrainingPresets", Color = new Color("020811bf"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false };
        var panel = Place(shade, new Panel { MouseFilter = Control.MouseFilterEnum.Stop }, 0, 0, 816, 686);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(panel, Lang.Text("训练预设"), 32, 20, 220, 54, 32, Gold);
        ActionButton(panel, Lang.Text("返回战斗"), 638, 24, 146, 48, ClosePanel);
        var name = Place(panel, new LineEdit
        {
            PlaceholderText = $"{SelectionUi.NameOf(p.Character)} · {OpponentName(enemy, Arena.Lineup.Count)}",
            MaxLength = 32, SelectAllOnFocus = true
        }, 32, 91, 588, 51);
        name.AddThemeFontSizeOverride("font_size", 22);
        name.AddThemeStyleboxOverride("normal", Box("081420", "365365"));
        name.AddThemeStyleboxOverride("focus", Box("081420", "d3b574", 10, 2));
        var hint = Text(panel, Lang.Text("保存构筑、难度、编队、站位、手动设置的怪物生命与意图循环。"), 32, 148, 754, 40, 18, Muted);
        string? missingIds = null;
        Button copyIds = null!;
        copyIds = ActionButton(panel, Lang.Text("复制缺失清单"), 610, 148, 174, 40, () =>
        {
            if (missingIds == null) return;
            DisplayServer.ClipboardSet(missingIds);
            Status(Lang.Text("缺失清单已复制"));
        });
        copyIds.Hide();
        hint.MouseFilter = Control.MouseFilterEnum.Pass;
        hint.TooltipText = hint.Text;
        void Status(string text, string? ids = null)
        {
            missingIds = ids;
            copyIds.Visible = ids != null;
            hint.Size = new Vector2(ids == null ? 754 : 568, 40);
            hint.Text = text;
            hint.TooltipText = ids == null ? text : string.Join("\n", ids.Split('\n', 13).Take(12));
            copyIds.TooltipText = hint.TooltipText;
        }
        var list = Place(panel, new Control(), 32, 194, 752, 398);
        int page = 0;
        Button prev = null!, next = null!;
        Label count = null!;
        prev = ActionButton(panel, Lang.Text("上一页"), 32, 609, 134, 48, () => { page--; Refresh(); });
        next = ActionButton(panel, Lang.Text("下一页"), 650, 609, 134, 48, () => { page++; Refresh(); });
        count = Text(panel, "", 192, 609, 432, 48, 21, Cream);
        count.HorizontalAlignment = HorizontalAlignment.Center;
        ActionButton(panel, Lang.Text("导入分享码"), 463, 24, 160, 48, Paste).TooltipText =
            Lang.Text("从剪贴板读取第零层分享码，另存为新预设。点击载入才会更换构筑。");
        ActionButton(panel, Lang.Text("保存为新预设"), 637, 91, 147, 51, Save, true);
        name.TextSubmitted += _ => Save();
        shade.Resized += () => Center(panel, shade.Size);
        shade.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) ClosePanel();
        };
        OpenPanel(shade);
        Center(panel, shade.Size);
        Refresh();

        void Save()
        {
            if (!Available() || p != Arena.Player) { Status(Lang.Text("请等当前操作结束后再保存")); return; }
            try
            {
                var title = string.IsNullOrWhiteSpace(name.Text) ? name.PlaceholderText : name.Text.Trim();
                var json = Encode(p, enemy, title);
                Store(json);
                name.Text = "";
                Status(Lang.Text("已保存「") + title + "」");
                page = 0;
                Refresh();
            }
            catch (Exception e) { Error(Lang.Text("保存失败，请检查预设目录"), e); }
        }

        void Paste()
        {
            if (!Available() || p != Arena.Player) return;
            try
            {
                var data = Import(DisplayServer.ClipboardGet());
                Store(JsonSerializer.Serialize(data, Options));
                page = 0;
                Refresh();
                Status(Lang.Text("已导入「") + data.Name + Lang.Text("」，点击载入可切换构筑"));
            }
            catch (Exception e) { Error(Lang.Text("导入失败，请检查分享码和所需模组。原预设已保留。"), e); }
        }

        static void Store(string json)
        {
            Directory.CreateDirectory(Folder);
            string path = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path);
        }

        void Refresh()
        {
            foreach (var node in list.GetChildren()) { list.RemoveChild(node); node.QueueFree(); }
            try
            {
                var files = SavedFiles();
                int pages = Math.Max(1, (files.Length + Rows - 1) / Rows);
                page = Math.Clamp(page, 0, pages - 1);
                prev.Disabled = page == 0;
                next.Disabled = page == pages - 1;
                count.Text = Lang.Fmt($"{page + 1} / {pages}　共 {files.Length} 个预设");
                if (files.Length == 0)
                    Text(list, Lang.Text("在上方保存当前训练配置"), 0, 142, 752, 70, 24, Muted).HorizontalAlignment = HorizontalAlignment.Center;
                int y = 0;
                foreach (var file in files.Skip(page * Rows).Take(Rows))
                {
                    Data? data = null;
                    try { data = Read(File.ReadAllText(file.FullName)); }
                    catch (Exception e) { Plugin.Log.Warn("训练预设读取失败 " + e.Message); }
                    var row = Place(list, new Panel(), 0, y, 752, 74);
                    row.AddThemeStyleboxOverride("panel", Box("11212c", "415763"));
                    string extra = "";
                    if (data?.Dominions is [var id])
                    {
                        string bossName = id;
                        try { bossName = Difficulty.Choices.FirstOrDefault(c => c.Id == id)?.Boss.Title.GetFormattedText() ?? id; }
                        catch { }
                        extra = Lang.Text("　首领支配 · ") + bossName;
                    }
                    if (data?.Field is { Length: > 0 } field) extra += Lang.Fmt($"　已调整 {field.Length} 个目标");
                    row.TooltipText = $"{file.LastWriteTime:yyyy-MM-dd HH:mm:ss}{extra}";
                    Text(row, data?.Name ?? Lang.Text("无法读取预设"), 18, 2, 400, 36, 22, Cream);
                    Text(row, data == null ? file.Name : SummaryText(data), 18, 37, 400, 31, 17, Muted);
                    ActionButton(row, Lang.Text("载入"), 426, 12, 87, 50, () => { if (data != null) _ = Load(data); }, true)
                        .Disabled = data == null;
                    var copy = ActionButton(row, Lang.Text("导出"), 523, 12, 91, 50, () =>
                    {
                        if (data == null) return;
                        try
                        {
                            var playable = ForBattle(data);
                            DisplayServer.ClipboardSet(Share(playable));
                            Status(ReferenceEquals(playable, data)
                                ? Lang.Text("分享码已复制到剪贴板。好友复制后，点「导入分享码」即可。")
                                : Lang.Fmt($"分享码已复制，仅包含前 {BattleRules.MaxPicks} 位，原预设已保留"));
                        }
                        catch (Exception e) { Error(Lang.Text("导出分享码失败"), e); }
                    });
                    copy.Disabled = data == null;
                    copy.TooltipText = Lang.Text("将这份预设复制为分享码，发送给使用第零层的朋友。");
                    Button remove = null!;
                    remove = ActionButton(row, Lang.Text("删除"), 624, 12, 112, 50, () =>
                    {
                        if (remove.Text == Lang.Text("删除")) { remove.Text = Lang.Text("确认删除"); return; }
                        try { file.Delete(); Status(Lang.Text("预设已删除")); Refresh(); }
                        catch (Exception e) { Error(Lang.Text("删除失败"), e); }
                    });
                    y += 80;
                }
            }
            catch (Exception e) { Error(Lang.Text("无法列出训练预设"), e); }
        }

        async Task Load(Data data)
        {
            if (!Available()) { Status(Lang.Text("请等当前操作结束后再载入")); return; }
            try
            {
                var playable = ForBattle(data);
                var player = Decode(playable);
                var picks = ResolveLineup(playable);
                Difficulty.Restore(data.DifficultyIndex, data.Dominions);
                await Arena.LoadPreset(player, picks, data.Floor, playable);
                if (!ReferenceEquals(playable, data) && Arena.Player == player) Arena.Notify(ShortenedLineup);
            }
            catch (Exception e) { Error(Lang.Text("无法载入预设，请检查角色、怪物、物品和相关模组是否可用"), e); }
        }

        void Error(string message, Exception e)
        {
            Plugin.Log.Error(message + " " + e);
            if (GodotObject.IsInstanceValid(hint))
            {
                Status(e is InvalidDataException or InvalidOperationException ? e.Message : message,
                    e.Data["MissingIds"] as string);
            }
        }
    }
}
