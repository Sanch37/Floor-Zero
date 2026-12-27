using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Dread;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using static TrainingGround.ArenaUi;
using Path = System.IO.Path;

namespace TrainingGround;

internal static partial class Presets
{
    // Keep short slots separate from named presets. A saved start contains a
    // copy so replacing a slot or deleting a preset never silently changes it.
    private static string Storage => ProjectSettings.GlobalizePath("user://TrainingGround");
    private static string Slot(bool second) => Path.Combine(Storage, second ? "build-b.json" : "build-a.json");
    internal static string StartFile => Path.Combine(Storage, "start.json");
    private const int DefaultLevel = 10;

    internal static void WriteLocal(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", json);
        File.Move(path + ".tmp", path, true);
    }

    private static FileInfo[] SavedFiles() => SavedFilesIn(Folder);
    private static FileInfo[] SavedFilesIn(string folder) => Directory.Exists(folder)
        ? new DirectoryInfo(folder).GetFiles("*.json").Where(f => Guid.TryParseExact(
            Path.GetFileNameWithoutExtension(f.Name), "N", out _)).OrderByDescending(f => f.LastWriteTimeUtc).ToArray()
        : [];

    internal static CharacterModel OwnerOf(Data data)
    {
        var saved = data.Inventory.Deserialize(JsonSerializationUtility.GetTypeInfo<SerializablePlayer>());
        return Arena.Heroes.FirstOrDefault(h => h.Id == saved?.CharacterId)
            ?? throw Missing(Lang.Text("角色"), saved?.CharacterId?.Entry);
    }

    // A menu hover only needs the saved names and IDs. Skip the inventory and
    // battlefield, and leave encounter eligibility to the editor and actual start.
    internal sealed record StartPreview(CharacterModel Character, int Level, string? BuildName, string Detail)
    {
        private sealed record BuildLabel(string? Name);
        private sealed record Header(string? Hero, string[]? Enemies, int Level, BuildLabel? Build, string[]? Dominions);

        internal static StartPreview Read(Stream? stream)
        {
            Header? saved = null;
            if (stream != null)
            {
                try { saved = JsonSerializer.Deserialize<Header>(stream, Options); }
                catch (JsonException) { }
            }
            if (saved == null)
            {
                string detail = stream == null && ModelDb.GetByIdOrNull<MonsterModel>(ModelDb.GetId<BattleFriendV3>()) is { } enemy
                    ? Lang.Text("对手　") + SelectionUi.NameOf(enemy)
                    : Lang.Text("开场设置不可用，暂用默认配置");
                return new(Arena.Heroes.First(), DefaultLevel, null, detail);
            }

            var hero = Arena.Heroes.FirstOrDefault(h => h.Id.Entry == saved.Hero);
            bool validLevel = saved.Level is >= 0 and <= Difficulty.Dread;
            string DetailText()
            {
                if (hero == null) return Missing(Lang.Text("角色"), saved.Hero).Message;
                if (saved.Enemies is not { Length: > 0 } ids) return Lang.Text("未设置对手");
                if (ids.Length > BattleRules.MaxPicks) return ShortenedLineup;
                MonsterModel? first = null;
                foreach (var id in ids)
                {
                    if (Lookup<MonsterModel>(id) is not { } monster) return Missing(Lang.Text("怪物"), id).Message;
                    first ??= monster;
                }
                if (!validLevel) return Lang.Text("开场难度无效，暂用进阶 10");
                if (saved.Dominions is { Length: > 0 } powers && (saved.Level != Difficulty.Dread ||
                    powers.Length > 1 || Lookup<DominionModel>(powers[0]) == null))
                    return Missing(Lang.Text("支配"), powers[0]).Message;
                return Lang.Text("对手　") + OpponentName(first!, ids.Length);
            }
            return new(hero ?? Arena.Heroes.First(), validLevel ? saved.Level : DefaultLevel,
                hero == null ? null : saved.Build?.Name, DetailText());
        }

        internal static T? Lookup<T>(string? id) where T : AbstractModel =>
            string.IsNullOrEmpty(id) ? null : ModelDb.GetByIdOrNull<T>(new ModelId(ModelId.SlugifyCategory<T>(), id));
    }

    [Flags]
    internal enum StartEdits { None = 0, Build = 1, Opponents = 2, Level = 4, All = Build | Opponents | Level }

    internal sealed record StartConfig(string Hero, string[] Enemies, int Level, Data? Build, string[]? Dominions = null)
    {
        internal static StartConfig Default(bool forMenu = false)
        {
            var enemy = (forMenu ? ModelDb.GetByIdOrNull<MonsterModel>(ModelDb.GetId<BattleFriendV3>()) : null)
                ?? BattleRules.Monsters.FirstOrDefault(m => m is BattleFriendV3)
                ?? BattleRules.Monsters.First(m => !BattleRules.IsGroup(m));
            return new(Arena.Heroes.First().Id.Entry, [enemy.Id.Entry], DefaultLevel, null);
        }

        [System.Text.Json.Serialization.JsonIgnore]
        internal CharacterModel Character => Arena.Heroes.FirstOrDefault(h => h.Id.Entry == Hero)
            ?? throw Missing(Lang.Text("角色"), Hero);

        internal MonsterModel[] Opponents()
        {
            if (Enemies is not { Length: > 0 }) throw new InvalidDataException(Lang.Text("未设置对手"));
            if (Enemies.Length > BattleRules.MaxPicks) throw new InvalidDataException(BattleRules.LineupLimit);
            var monsters = BattleRules.Monsters.ToDictionary(m => m.Id.Entry);
            return Enemies.Select(id => id != null && monsters.TryGetValue(id, out var m) ? m
                : throw Missing(Lang.Text("怪物"), id)).ToArray();
        }

        internal string EnemyTitle() =>
            OpponentName(StartPreview.Lookup<MonsterModel>(Enemies[0]) ?? Opponents()[0], Enemies.Length);

        internal void Validate()
        {
            var hero = Character;
            _ = Opponents();
            if (Level is < 0 or > Difficulty.Dread) throw new InvalidDataException(Lang.Text("无效开场难度"));
            if (Build != null && OwnerOf(Build).Id != hero.Id) throw new InvalidDataException(Lang.Text("构筑和角色不匹配"));
            if (Build != null) ValidateField(Build);
        }

        // Validate the playable draft. Merge edits into the original record, not
        // the temporary roster compacted after a missing mod. Keep the original
        // field slots tied to their original lineup until the user replaces it.
        internal StartConfig MergeEdits(StartConfig? original, StartEdits edits)
        {
            Validate();
            if (original == null || edits == StartEdits.All) return this;
            var result = original;
            if ((edits & StartEdits.Build) != 0)
                result = result with { Hero = Hero, Build = Build };
            if ((edits & StartEdits.Opponents) != 0)
                result = result with { Enemies = Enemies };
            if ((edits & StartEdits.Level) != 0)
                result = result with { Level = Level, Dominions = Dominions };
            return result;
        }

        internal void Store(StartConfig? original, StartEdits edits)
        {
            if (original != null && edits == StartEdits.None) return;
            var result = MergeEdits(original, edits);
            WriteLocal(StartFile, JsonSerializer.Serialize(result, Options));
        }

        internal static StartConfig Load(out string? warning) => ReadStart(false, out warning, out _);

        internal static StartConfig LoadForEdit(out string? warning, out StartConfig? original) =>
            ReadStart(true, out warning, out original);

        private static StartConfig ReadStart(bool forMenu, out string? warning, out StartConfig? original)
        {
            warning = null;
            original = null;
            if (File.Exists(StartFile))
            {
                try
                {
                    var start = JsonSerializer.Deserialize<StartConfig>(File.ReadAllText(StartFile), Options)
                        ?? throw new InvalidDataException(Lang.Text("无法读取开场设置"));
                    var draft = start.AvailableContent(forMenu, out warning);
                    original = start;
                    return draft;
                }
                catch (Exception e)
                {
                    warning = Lang.Text("开场设置不可用，暂用默认配置");
                    Plugin.Log.Warn(warning + " " + e.Message);
                }
            }
            return Default(forMenu);
        }

        // Temporary fallbacks only. Re-enabling the missing mod restores the
        // saved setup on the next visit unless that specific field was replaced.
        internal StartConfig WithAvailableContent(out string? warning) => AvailableContent(false, out warning);

        private StartConfig AvailableContent(bool forMenu, out string? warning)
        {
            var start = this;
            var issues = new List<string>();
            if (!Arena.Heroes.Any(h => h.Id.Entry == Hero))
            {
                issues.Add(Missing(Lang.Text("角色"), Hero).Message);
                start = start with { Hero = Arena.Heroes.First().Id.Entry, Build = null };
            }
            // Apply the limit to the original slots before checking mods. A
            // missing opponent cannot pull a sixth pick into this battle.
            var requested = Enemies ?? [];
            if (requested.Length > BattleRules.MaxPicks)
            {
                issues.Add(ShortenedLineup);
                requested = requested[..BattleRules.MaxPicks];
                start = start with { Enemies = requested };
            }
            // Do not enumerate encounters just to show the character or level
            // tab. Save and actual combat still check the complete roster.
            bool Available(string? id) => forMenu
                ? StartPreview.Lookup<MonsterModel>(id) != null
                : BattleRules.Monsters.Any(m => m.Id.Entry == id);
            var kept = Enumerable.Range(0, requested.Length).Where(i => Available(requested[i])).ToArray();
            if (kept.Length == 0 || kept.Length != requested.Length)
            {
                issues.Add(Missing(Lang.Text("怪物"), requested.FirstOrDefault(id => !Available(id))).Message);
                start = start with { Enemies = kept.Length > 0 ? kept.Select(i => requested[i]).ToArray() : Default(forMenu).Enemies };
            }
            if (Level is < 0 or > Difficulty.Dread)
            {
                issues.Add(Lang.Text("开场难度无效，暂用进阶 10"));
                start = start with { Level = DefaultLevel, Dominions = null };
            }
            else if (Dominions is { Length: > 0 } && (Level != Difficulty.Dread ||
                Dominions.Length > 1 || !Difficulty.Choices.Any(c => c.Id == Dominions[0])))
            {
                issues.Add(Missing(Lang.Text("支配"), Dominions[0]).Message);
                start = start with { Dominions = null };
            }
            if (start.Build != null)
            {
                try
                {
                    if (OwnerOf(start.Build).Id != start.Character.Id)
                        throw new InvalidDataException(Lang.Text("开场角色与构筑不匹配"));
                    ValidateField(start.Build);
                    if (kept.Length > 0 && kept.Length < requested.Length)
                        start = start with { Build = RemapStartField(start.Build, requested, kept, start.Enemies) };
                }
                catch (Exception e)
                {
                    issues.Add(e is InvalidDataException ? e.Message : Lang.Text("构筑不可用，暂用初始构筑"));
                    start = start with { Build = null };
                }
            }
            warning = issues.Count == 0 ? null : string.Join(" · ", issues);
            return start;
        }
    }

    internal static void Compare()
    {
        if (Blocked || Arena.Player is not { } player || Arena.Opponent is not { } enemy) return;
        if (!Available()) { Arena.Notify(Lang.Text("请在自己的出牌阶段打开构筑对比")); return; }
        var shade = new ColorRect { Name = "TrainingBuilds", Color = new Color("020811b0"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false };
        var panel = Place(shade, new Panel { MouseFilter = Control.MouseFilterEnum.Stop }, 0, 0, 1244, 624);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(panel, Lang.Text("构筑对比"), 35, 20, 410, 55, 32, Gold);
        ActionButton(panel, Lang.Text("返回战斗"), 1063, 23, 145, 49, ClosePanel);
        Text(panel, Lang.Text("切换时重新发牌，保留当前的对手、难度和楼层。"), 36, 83, 752, 40, 21, Cream);
        var hint = Text(panel, Lang.Text("锁定本场起手后，重新挑战会优先发出相同的牌。"), 35, 395, 581, 49, 19, Muted);
        ShowFullText(hint);
        var opening = OpeningOrder.OpeningSlots(player);
        var planned = OpeningOrder.Export(player);
        bool locked = planned != null && planned.SequenceEqual(opening);
        bool custom = planned != null && !locked;
        Button hand = null!;
        hand = ActionButton(panel, custom ? Lang.Text("已自定义") : locked ? Lang.Text("解锁起手") : Lang.Text("锁定起手"), 633, 396, 145, 48, () =>
        {
            if (!Available() || player != Arena.Player || custom) return;
            locked = !locked;
            new TrainingItems(player, player.Creature.CombatState!).SetOrder(locked ? opening : null, locked ? Lang.Text("锁定起手") : Lang.Text("解锁起手"));
            hand.Text = locked ? Lang.Text("解锁起手") : Lang.Text("锁定起手");
            hint.Text = locked ? Lang.Fmt($"已锁定起手 {opening.Length} 张，存入 A 或 B 可一并保存。") : Lang.Text("已解除起手锁定，下次重新挑战时正常洗牌。");
        });
        hand.Disabled = custom || opening.Length == 0;
        if (custom) hint.Text = Lang.Text("正在使用自定义牌序，可在牌组中修改或清空。");
        else if (locked) hint.Text = Lang.Fmt($"已锁定起手 {opening.Length} 张，其他牌正常洗牌。");
        else if (opening.Length == 0) hint.Text = Lang.Text("本场没有可锁定的起始牌。");
        var compare = Place(panel, new Panel(), 801, 92, 407, 500);
        compare.AddThemeStyleboxOverride("panel", Box("10212c", "475c63"));
        Text(compare, Lang.Text("构筑差异　A → B"), 20, 10, 368, 43, 23, Gold);
        var scroll = Place(compare, new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            MouseForcePassScrollEvents = false
        }, 20, 61, 373, 418);
        var differences = Text(scroll, Lang.Text("悬停在 A 或 B 上，查看已保存的两套构筑有何不同。"), 0, 0, 352, 0, 19, Cream);
        differences.ClipText = false;
        differences.VerticalAlignment = VerticalAlignment.Top;
        differences.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
        differences.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        differences.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        differences.AddThemeConstantOverride("line_spacing", 7);
        var builds = new SerializablePlayer?[2];
        var orders = new int[]?[2];
        bool dirty = true;
        AddSeedControls(panel);
        AddRow(false, 141);
        AddRow(true, 267);
        shade.Resized += () => Center(panel, shade.Size);
        OpenPanel(shade);
        Center(panel, shade.Size);

        void ShowDifference()
        {
            if (!dirty) return;
            dirty = false;
            scroll.ScrollVertical = 0;
            try
            {
                differences.Text = builds[0] is { } a && builds[1] is { } b
                    ? BuildDifference.Describe(a, orders[0], b, orders[1])
                    : Lang.Text("请先将两套构筑分别存入 A、B。");
            }
            catch (Exception e)
            {
                differences.Text = Lang.Text("无法比较，请检查两个槽位的物品和牌序。");
                Plugin.Log.Warn("无法比较构筑 " + e.Message);
            }
        }

        void AddRow(bool second, int y)
        {
            int slot = second ? 1 : 0;
            string key = second ? "B" : "A";
            string file = Slot(second);
            var row = Place(panel, new Panel(), 34, y, 746, 115);
            row.AddThemeStyleboxOverride("panel", Box("10212c", "475c63"));
            Text(row, key, 24, 14, 60, 83, 40, Gold);
            var title = Text(row, "", 89, 12, 344, 43, 24, Cream);
            var sub = Text(row, "", 89, 57, 360, 38, 18, Muted);
            ShowFullText(sub);
            Data? saved = null;
            Button save = null!, load = null!;
            save = ActionButton(row, Lang.Text("存入 ") + key, 450, 30, 132, 55, Save);
            load = ActionButton(row, Lang.Text("切换至 ") + key, 591, 30, 139, 55, Load, true);
            // Keep the result when the pointer leaves so the player can scroll.
            row.MouseEntered += ShowDifference;
            save.MouseEntered += ShowDifference;
            load.MouseEntered += ShowDifference;
            Refresh();

            void Refresh()
            {
                saved = null;
                dirty = true;
                builds[slot] = null;
                orders[slot] = null;
                try
                {
                    if (File.Exists(file))
                    {
                        var data = Read(File.ReadAllText(file));
                        var inv = data.Inventory.Deserialize(JsonSerializationUtility.GetTypeInfo<SerializablePlayer>())!;
                        title.Text = SelectionUi.NameOf(OwnerOf(data));
                        sub.Text = Lang.Fmt($"{inv.Deck.Count} 张牌　{inv.Relics.Count} 遗物　{inv.Potions.Count} 药水") +
                            (data.DrawOrder is { Length: > 0 } ? Lang.Text("　已排牌") : "");
                        saved = data;
                        builds[slot] = inv;
                        orders[slot] = data.DrawOrder;
                    }
                    else { title.Text = Lang.Text("空构筑"); sub.Text = Lang.Text("存入当前角色、牌组和物品"); }
                }
                catch (Exception e) { title.Text = Lang.Text("无法读取"); sub.Text = e.Message; }
                load.Disabled = saved == null;
            }

            void Save()
            {
                if (!Available() || player != Arena.Player) return;
                if (File.Exists(file) && save.Text != Lang.Text("确认覆盖")) { save.Text = Lang.Text("确认覆盖"); return; }
                try
                {
                    WriteLocal(file, EncodeCore(player, enemy, Lang.Text("构筑 ") + key, includeField: false));
                    save.Text = Lang.Text("存入 ") + key;
                    Refresh();
                    ShowDifference();
                    hint.Text = Lang.Text("当前构筑已存入 ") + key;
                }
                catch (Exception e) { hint.Text = Lang.Text("保存失败　") + e.Message; }
            }

            void Load()
            {
                if (!Available() || saved == null || player != Arena.Player) return;
                try { _ = Arena.SwapBuild(DecodeInventory(saved, true)); }
                catch (Exception e) { hint.Text = Lang.Text("无法切换　") + e.Message; }
            }
        }
    }

    private static void AddSeedControls(Panel panel)
    {
        var current = TrainingSeed.Current;
        var seed = Place(panel, new LineEdit
        {
            Text = TrainingSeed.Selected ?? current ?? "",
            PlaceholderText = Lang.Text("输入种子"), SelectAllOnFocus = true
        }, 170, 470, 284, 49);
        seed.AddThemeFontSizeOverride("font_size", 21);
        seed.AddThemeStyleboxOverride("normal", Box("081420", "365365"));
        seed.AddThemeStyleboxOverride("focus", Box("081420", "d3b574", 10, 2));
        Text(panel, Lang.Text("固定种子"), 36, 470, 132, 49, 22, Gold);
        var note = Text(panel, "", 36, 531, 744, 53, 18, Muted);
        ShowFullText(note);
        Button apply = null!, clear = null!;
        apply = ActionButton(panel, Lang.Text("锁定种子"), 469, 470, 149, 49, () => Apply(seed.Text), true);
        clear = ActionButton(panel, Lang.Text("解除锁定"), 633, 470, 145, 49, () => Apply(null));
        seed.TextSubmitted += Apply;
        Refresh();

        void Apply(string? value)
        {
            if (!Available()) return;
            if (!TrainingSeed.Set(string.IsNullOrWhiteSpace(value) ? null : value))
            {
                note.Text = Lang.Text("请输入 1–12 位英文字母或数字。字母 O、I 会转为数字 0、1。");
                return;
            }
            seed.ReleaseFocus();
            Refresh();
            if (TrainingSeed.Selected == null) note.Text = Lang.Text("已解除种子锁定。指定牌序和锁定起手仍然有效。");
        }

        void Refresh()
        {
            var selected = TrainingSeed.Selected;
            seed.Text = selected ?? current ?? "";
            clear.Disabled = selected == null;
            apply.Text = selected == null ? Lang.Text("锁定种子") : Lang.Text("更新种子");
            note.Text = selected == null ? Lang.Text("默认填入本场种子。锁定后，重新挑战和切换构筑会复用开战前的随机状态。")
                : selected == current ? Lang.Text("已锁定本场种子。重新挑战会保留当前构筑，并重置开战前的随机状态。")
                : Lang.Text("种子已更新，下场战斗生效。回到本场开局仍使用原种子。");
        }
    }
}
