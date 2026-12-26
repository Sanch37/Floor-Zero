using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Rooms;

namespace TrainingGround;

internal static class MonsterCatalog
{
    internal sealed record Row(MonsterModel Monster, string Title, string Group, int Kind);
    private sealed record Source(EncounterModel Encounter, string Group, int Kind);
    private static readonly Assembly Native = typeof(MonsterModel).Assembly;
    private static readonly Dictionary<ModelId, Source> Sources = new();
    private static Row[]? _rows;
    private static Dictionary<ModelId, Row>? _byId;
    private static string? _language;

    internal static string EventGroup
    {
        get
        {
            try
            {
                if (LocManager.Instance != null)
                    return new LocString("bestiary", "EVENTS.title").GetFormattedText();
            }
            catch { }
            return Lang.Text("事件");
        }
    }

    // 只给原生图鉴没有单独列出的怪物补分组。已有行保留图鉴自己的标题、
    // 跨地图归属和顺序。琐事只在创建图鉴时临时开放全部遭遇。
    internal static string SupplementGroup(MonsterModel m)
    {
        switch (m.Id.Entry)
        {
            case "ARCHITECT":
            case "THINGS_GILDED_SCARAB":
                return EventGroup;
            case "THINGS_GRAVETIDE_CORPSE_SLUG":
            case "THINGS_GRAVETIDE_SLUG_CORPSE":
                return ActName(ModelDb.Act<Underdocks>());
            case "DECIMILLIPEDE_SEGMENT_FRONT":
            case "DECIMILLIPEDE_SEGMENT_MIDDLE":
            case "DECIMILLIPEDE_SEGMENT_BACK":
                return ActName(ModelDb.Act<Hive>());
        }

        var encounter = BattleRules.EncounterFor(m);
        foreach (var act in ModelDb.Acts)
        {
            try
            {
                if (act.AllEncounters.Any(e => e.Id == encounter.Id)) return ActName(act);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"图鉴无法读取地图 {act.Id} 的补充遭遇 {ex.Message}");
            }
        }
        return encounter.Id.Entry.Contains("_EVENT_", StringComparison.Ordinal) ||
               ModelDb.EventEncounters.Any(e => e.Id == encounter.Id) ? EventGroup : Lang.Text("其他");
    }

    internal static IReadOnlyList<Row> Rows
    {
        get
        {
            var language = LocManager.Instance?.Language;
            if (_rows == null || _language != language)
            {
                try { _rows = Build(); }
                catch (Exception ex)
                {
                    // Broken mod metadata should not strand the user in an
                    // empty book. The combat catalog is independent of maps.
                    Plugin.Log.Warn("无法按地图整理图鉴 " + ex.Message);
                    Sources.Clear();
                    _rows = BattleRules.Monsters.Select(m => new Row(m, SelectionUi.NameOf(m),
                        Lang.Text("全部怪物"), Kind(BattleRules.Kind(m)))).ToArray();
                }
                _byId = null;
                _language = language;
            }
            return _rows;
        }
    }

    internal static IReadOnlyDictionary<ModelId, Row> ById
    {
        get
        {
            var rows = Rows; // Refresh localized rows before using the index.
            return _byId ??= rows.ToDictionary(r => r.Monster.Id);
        }
    }

    private static Row[] Build()
    {
        Sources.Clear();
        var roster = BattleRules.Monsters;
        var ids = roster.Select(m => m.Id).ToHashSet();
        var groups = new List<string>();
        string events = EventGroup;
        var mods = roster.Select(m => m.GetType().Assembly).Where(a => a != Native)
            .Distinct().ToDictionary(a => a, ModGroup);

        // 和图鉴一样按地图、遭遇声明顺序归类。跨图怪只放在首次出现的地图。
        // 保留图鉴合并显示的分段和召唤物，最终条目始终以训练场可选全集为准。
        void Collect(EncounterModel encounter, string? map, bool isEvent = false)
        {
            try
            {
                if (encounter.IsMock || encounter.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss))
                    return;
                var owner = encounter.GetType().Assembly;
                foreach (var m in encounter.AllPossibleMonsters)
                {
                    if (!ids.Contains(m.Id) || Sources.ContainsKey(m.Id) || m.GetType().Assembly != owner)
                        continue;
                    string group = owner != Native ? mods[owner] : isEvent ? events : map ?? Lang.Text("其他");
                    Sources.Add(m.Id, new Source(encounter, group, isEvent ? 4 : Kind(encounter.RoomType)));
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"图鉴跳过异常遭遇 {encounter.Id} {ex.Message}");
            }
        }

        foreach (var act in ModelDb.Acts.Where(a => a.GetType().Assembly == Native))
        {
            string group = ActName(act);
            groups.Add(group);
            try
            {
                foreach (var encounter in act.AllEncounters)
                    if (encounter.GetType().Assembly == Native)
                        Collect(encounter, group);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"图鉴无法读取地图 {act.Id} 的全部遭遇 {ex.Message}");
            }
        }
        groups.Add(events);
        groups.Add(Lang.Text("其他"));
        foreach (var encounter in ModelDb.EventEncounters) Collect(encounter, null, true);

        // 建筑师和部分模组事件没有登记在 EventEncounters。普通地图已收录的
        // 怪物（如扭虫、拳击构装体）不会因事件复用而改类。
        foreach (var encounter in ModelDb.All.OfType<EncounterModel>().OrderBy(e => e.Id.Entry, StringComparer.Ordinal))
        {
            var id = encounter.Id.Entry;
            bool isEvent = id.Contains("_EVENT_", StringComparison.Ordinal) ||
                           id == "THINGS_GILDED_SCARAB_ENCOUNTER";
            if (isEvent || encounter.GetType().Assembly != Native)
                Collect(encounter, null, isEvent);
        }

        Row ToRow(MonsterModel m)
        {
            string title = LocManager.Instance == null ? m.Id.Entry : SelectionUi.NameOf(m);
            title += m.Id.Entry switch
            {
                "DECIMILLIPEDE_SEGMENT_FRONT" => Lang.Text(" · 前段"),
                "DECIMILLIPEDE_SEGMENT_MIDDLE" => Lang.Text(" · 中段"),
                "DECIMILLIPEDE_SEGMENT_BACK" => Lang.Text(" · 后段"),
                _ => ""
            };
            if (Sources.TryGetValue(m.Id, out var source))
                return new Row(m, title, source.Group, source.Kind);
            return new Row(m, title, mods.GetValueOrDefault(m.GetType().Assembly, Lang.Text("其他")), Kind(BattleRules.Kind(m)));
        }

        groups.AddRange(mods.Values.OrderBy(s => s, StringComparer.Ordinal));
        return roster.Select(ToRow).OrderBy(r => groups.IndexOf(r.Group)).ThenBy(r => r.Kind)
            .ThenBy(r => r.Title, LocManager.Instance?.StringComparer ?? StringComparer.Ordinal)
            .ThenBy(r => r.Monster.Id.Entry, StringComparer.Ordinal).ToArray();
    }

    private static int Kind(RoomType room) => room switch { RoomType.Elite => 2, RoomType.Boss => 3, _ => 1 };

    // The same model can have separate rows in two different native acts.
    internal static ActModel? MapFor(Row row) =>
        ModelDb.Acts.FirstOrDefault(act => ActName(act) == row.Group);

    internal static string ActName(ActModel act)
    {
        try
        {
            if (LocManager.Instance != null) return act.Title.GetFormattedText();
        }
        catch { }
        return act.Id.Entry;
    }

    private static string ModGroup(Assembly assembly)
    {
        var name = ModManager.Mods.FirstOrDefault(m => m.assemblies?.Contains(assembly) == true)?.manifest?.name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = assembly.GetName().Name ?? Lang.Text("其他");
            if (name.StartsWith("STS2_Things", StringComparison.OrdinalIgnoreCase)) name = Lang.Text("尖塔：琐事");
        }
        return Lang.Text("模组 · ") + name;
    }

    internal static Texture2D? Portrait(MonsterModel monster)
    {
        // 只读原生战绩图标。没有专属图标时按类型回退，不实例化场景或拆分 Spine 图集。
        if (LocManager.Instance == null) return null;
        _ = Rows;
        try
        {
            const string root = "res://images/ui/run_history/";
            if (Sources.TryGetValue(monster.Id, out var source))
            {
                string path = root + source.Encounter.Id.Entry.ToLowerInvariant() + ".png";
                if (ResourceLoader.Exists(path) && ResourceLoader.Load<Texture2D>(path) is { } icon)
                    return icon;
            }
            string fallback = source?.Kind switch
            {
                2 => root + "elite.png",
                3 => "res://images/atlases/ui_atlas.sprites/map/icons/map_burly_monster.tres",
                4 => root + "event.png",
                _ => root + "monster.png"
            };
            return ResourceLoader.Load<Texture2D>(fallback);
        }
        catch { return null; }
    }
}
