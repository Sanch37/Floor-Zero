using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

internal static partial class Program
{
    static void StartPreviewChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        bool Loaded(string owner, string field = "Catalog")
        {
            var lazy = mod.GetType("TrainingGround." + owner, true)!.GetField(field, flags)!.GetValue(null)!;
            return (bool)lazy.GetType().GetProperty("IsValueCreated")!.GetValue(lazy)!;
        }
        var type = mod.GetType("TrainingGround.Presets+StartPreview", true)!;
        var read = type.GetMethod("Read", flags)!;
        (string Hero, int Level, string? Build, string Detail) Preview(string? json)
        {
            using var input = json == null ? null : new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
            var tip = read.Invoke(null, [input])!;
            object? Get(string name) => type.GetProperty(name)!.GetValue(tip);
            return (((CharacterModel)Get("Character")!).Id.Entry, (int)Get("Level")!,
                (string?)Get("BuildName"), (string)Get("Detail")!);
        }
        var initial = Preview(null);
        Check(initial.Hero == "IRONCLAD" && initial.Level == 10 && initial.Build == null &&
            initial.Detail.Contains("BATTLE_FRIEND_V3"), "menu preview uses the default without loading encounters");
        const string saved = """
            {"Hero":"REGENT","Level":4,"Enemies":["CORPSE_SLUG"],"Build":{"Name":"A·构筑","Field":"ignored"}}
            """;
        var custom = Preview(saved);
        Check(custom.Hero == "REGENT" && custom.Level == 4 && custom.Build == "A·构筑" &&
            custom.Detail.Contains("CORPSE_SLUG"), "menu preview reads displayed fields only");
        Check(Preview(saved.Replace("CORPSE_SLUG", "CORPSE_SLUG\",\"CORPSE_SLUG")).Detail.Contains("×2"),
            "menu preview keeps repeated picks");
        const string dread = """
            {"Hero":"REGENT","Level":11,"Enemies":["CORPSE_SLUG"],"Dominions":["AEONGLASS_DOMINION"]}
            """;
        var dreadTip = Preview(dread);
        Check(dreadTip.Level == 11 && dreadTip.Detail == custom.Detail,
            "valid dread dominion keeps the opponent visible without building the boss list");
        Check(Preview(saved.Replace("CORPSE_SLUG", "CORPSE_SLUG\",\"MISSING_ENEMY")).Detail.Contains("MISSING_ENEMY") &&
            Preview(saved.Replace("REGENT", "MISSING_HERO")).Detail.Contains("MISSING_HERO") &&
            Preview(dread.Replace("AEONGLASS_DOMINION", "MISSING_POWER")).Detail.Contains("MISSING_POWER"),
            "menu preview reports missing mod IDs");
        Check(Preview("{").Detail.Contains("开场设置不可用"), "broken settings keep a fallback menu preview");
        Check(!Loaded("BattleRules") && !Loaded("BattleRules", "Roster") && !Loaded("Difficulty"),
            "first hover leaves monster, encounter and dominion catalogs cold");
    }

    private sealed record SkinFixture(string Id, string[] Assets, bool IsRuntimeProvider = false,
        bool IsBaselinePartOverride = false, bool IsTextOnly = false, bool IsCharacterIconOnly = false,
        bool IsMerchantVariantFallback = false);

    static void MonsterShelfChecks(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var shelf = mod.GetType("TrainingGround.MonsterShelf", true)!;
        foreach (int width in new[] { 1440, 1920, 2560 })
        {
            var pos = (Godot.Vector2)shelf.GetMethod("FilterPosition", flags)!
                .Invoke(null, [new Godot.Vector2(width, 1080)])!;
            Check(pos.X + 768 / 2 == width / 2 && pos.Y >= 0 && pos.Y + 46 < 72,
                "centered tabs and search clear the Skin Changer header at " + width);
            Godot.Vector2 HintAt(float? trayTop) => (Godot.Vector2)shelf.GetMethod("HintPosition", flags)!
                .Invoke(null, [new Godot.Vector2(width, 1080), trayTop])!;
            Check(HintAt(null).Y == 1028 && HintAt(860f).Y + 38 < 860 && HintAt(900f).Y + 38 < 900,
                "bestiary status fits above the tray or at the foot of an empty book");
        }
        var foldType = shelf.GetNestedType("MapFolds", BindingFlags.NonPublic)!;
        var folds = Activator.CreateInstance(foldType, true)!;
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        void Toggle(string title) => foldType.GetMethod("Toggle", instance)!.Invoke(folds, [title]);
        void Query(string text) => foldType.GetMethod("SetQuery", instance)!.Invoke(folds, [text]);
        (bool, float) State(string title) =>
            ((bool, float))foldType.GetMethod("State", instance)!.Invoke(folds, [title])!;
        Check(State("密林") == (false, 0f), "closed map points right");
        Toggle("密林");
        Check(State("密林") == (true, 90f) && State("暗港") == (false, 0f),
            "expanded map points down without affecting its neighbor");
        Query("  ");
        Check(State("暗港") == (false, 0f), "blank searches keep normal browsing state");
        Query("BOSS");
        Check(State("暗港") == (true, 90f), "matching groups automatically open in search");
        Toggle("密林");
        Query(" boss ");
        Check(State("密林") == (false, 0f), "retaining a query keeps manually folded results");
        Query("虫");
        Check(State("密林") == (true, 90f), "new query opens matching groups");
        Toggle("密林");
        Query("");
        Check(State("密林") == (true, 90f) && State("暗港") == (false, 0f),
            "clearing search restores original folds");
        Toggle("密林");
        Check(State("密林") == (false, 0f), "folding restores the unrotated arrow");
        var catalog = mod.GetType("TrainingGround.MonsterCatalog", true)!;
        var rows = ((IEnumerable)catalog.GetProperty("Rows", flags)!.GetValue(null)!).Cast<object>().ToArray();
        var rowType = rows[0].GetType();
        MonsterModel Get(object row) => (MonsterModel)rowType.GetProperty("Monster")!.GetValue(row)!;
        var index = catalog.GetProperty("ById", flags)!;
        var lookup = (IDictionary)index.GetValue(null)!;
        Check(ReferenceEquals(lookup, index.GetValue(null)) && rows.All(r => ReferenceEquals(lookup[Get(r).Id], r)),
            "reopening reuses the localized catalog index, retaining every canonical row");
        var tabs = (string[])shelf.GetProperty("Types", flags)!.GetValue(null)!;
        Check(tabs.SequenceEqual(new[] { "全部", "普通", "精英", "BOSS", "外观" }),
            "appearance filter replaces only the event tab and has no counts");
        bool Matches(object row, string text, int tab, HashSet<ModelId>? installed = null) =>
            (bool)shelf.GetMethod("Matches", flags)!.Invoke(null, [row, text, tab, installed])!;
        Check(rows.All(r => Matches(r, "", 0)), "all tab includes all monsters");
        Check(rows.All(r => Enumerable.Range(1, 3).Count(i => Matches(r, "", i)) ==
            ((int)rowType.GetProperty("Kind")!.GetValue(r)! == 4 ? 0 : 1)), "map tabs preserve event sections");
        var queen = rows.First(r => Get(r).Id.Entry == "QUEEN");
        var architect = rows.First(r => Get(r).Id.Entry == "ARCHITECT");
        var shared = rows.First(r => Get(r).Id.Entry == "CUBEX_CONSTRUCT");
        var glory = Activator.CreateInstance(rowType, [Get(shared), "构装体", "荣耀", 1])!;
        var itemType = shelf.GetNestedType("Item", BindingFlags.NonPublic)!;
        var entries = Array.CreateInstance(itemType, 3);
        object Item(object row) => Activator.CreateInstance(itemType, [row, null])!;
        entries.SetValue(Item(queen), 0);
        entries.SetValue(Item(shared), 1);
        entries.SetValue(Item(glory), 2);
        object? Find(object row, string? group) => shelf.GetMethod("FindRow", flags)!
            .Invoke(null, [entries, Get(row).Id, group]);
        Check(ReferenceEquals(Find(shared, "荣耀"), entries.GetValue(2)) &&
              ReferenceEquals(Find(shared, null), entries.GetValue(1)) &&
              ReferenceEquals(Find(shared, "不存在的地图"), entries.GetValue(1)) && Find(architect, "荣耀") == null,
            "reopening and previewing a draft retain the picked map, falling back to the same monster only");
        var title = Activator.CreateInstance(rowType, [Get(queen), "测试王后", "测试地图", 3])!;
        Check(Matches(title, "ueEn", 3) && Matches(title, "王后", 3) && !Matches(title, "王后", 4) &&
            !Matches(title, "不存在", 0), "search localized name or internal ID within the chosen tab");
        var installed = new HashSet<ModelId> { Get(queen).Id, Get(architect).Id };
        Check(rows.Where(r => Matches(r, "", 4, installed)).Select(r => Get(r).Id).ToHashSet().SetEquals(installed) &&
            Matches(title, "王后", 4, installed) && Matches(architect, "aRch", 4, installed) &&
            !Matches(title, "aRch", 4, installed), "appearance tab crosses groups and intersects search");
        Check((string)shelf.GetMethod("KindLabel", flags)!.Invoke(null, [architect])! ==
              (string)catalog.GetProperty("EventGroup", flags)!.GetValue(null)! &&
            !Matches(architect, "", 4) && !Matches(architect, "", 4, new()),
            "event label survives without installed skins or Skin Changer");
        var skins = mod.GetType("TrainingGround.MonsterSkins", true)!;
        Check(!(bool)skins.GetProperty("Available", flags)!.GetValue(null)! &&
            !(bool)skins.GetMethod("HasSkin", flags)!.Invoke(null, [Get(queen)])!,
            "offline book requires no Skin Changer assembly");
        var readerType = skins.GetNestedType("OptionReader", BindingFlags.NonPublic)!;
        var reader = Activator.CreateInstance(readerType, [typeof(SkinFixture)])!;
        bool CanShow(SkinFixture? option) => (bool)readerType.GetMethod("IsReplacement", instance)!
            .Invoke(reader, [option])!;
        Check(CanShow(new("normal", ["model"])) && CanShow(new("dynamic", [], IsRuntimeProvider: true)) &&
            CanShow(new("parts", [], IsBaselinePartOverride: true)), "installed PCK, DLL and partial replacements");
        Check(!CanShow(null) && !CanShow(new("empty", [])) && !CanShow(new("text", ["title"], IsTextOnly: true)) &&
            !CanShow(new("icon", ["icon"], IsCharacterIconOnly: true)) &&
            !CanShow(new("merchant", [], IsMerchantVariantFallback: true, IsRuntimeProvider: true)) &&
            new[] { "__base__", "__workshop__", "__monster_category__" }.All(id => !CanShow(new(id, ["x"]))),
            "nonvisual options and commands cannot expose unskinned monsters");
        var draft = (IList)shelf.GetField("Draft", flags)!.GetValue(null)!;
        bool Add(object row) => (bool)shelf.GetMethod("TryAddPick", flags)!.Invoke(null, [row])!;
        var clear = shelf.GetMethod("ClearDraft", flags)!;
        var visitType = shelf.GetNestedType("Visit", BindingFlags.NonPublic)!;
        var stored = shelf.GetField("_lastVisit", flags)!;
        Toggle("荣耀");
        Query("cubex");
        Toggle("暗港");
        var visit = Activator.CreateInstance(visitType, [77UL, true, "zhs", 4, "cubex", folds, 280f,
            Get(shared).Id, "荣耀", false])!;
        object? Recall(ulong room, bool native = true, string language = "zhs") =>
            shelf.GetMethod("PreviousVisit", flags)!.Invoke(null, [room, native, language]);
        try
        {
            stored.SetValue(null, visit);
            Check(ReferenceEquals(Recall(77), visit) && State("暗港") == (false, 0f),
                "reopening in the same room retains the selected map, skin filter, search folds and scroll");
            Check(Recall(78) == null && Recall(0) == null && Recall(77, false) == null &&
                  Recall(77, true, "eng") == null, "never reuse a browser position for a different room, book or language");
            Query("");
            Check(State("荣耀") == (true, 90f), "prior browsing folds survive clearing the restored search");
        }
        finally { clear.Invoke(null, null); }
        Check(Recall(77) == null, "leaving training discards the last browser position");
        var startMenu = mod.GetType("TrainingGround.StartMenu", true)!;
        bool Search(string query) => (bool)startMenu.GetMethod("Matches", flags)!
            .Invoke(null, ["战斗好伙伴", "BATTLE_FRIEND_V3", query])!;
        Check(Search("") && Search("伙伴") && Search("friend_v3") && Search("伙伴 battle") && !Search("queen"),
            "start menu searches by title and case-insensitive model ID");
        string Feedback(int tab, bool changed) => (string)startMenu.GetMethod("SelectionHint", flags)!
            .Invoke(null, [tab, changed, "测试"])!;
        Check(Feedback(0, true).Contains("初始构筑") && Feedback(0, false).Contains("测试") &&
              Feedback(3, true).Contains("测试"), "only explicitly changing heroes announces the starter build");
        void Move(int a, int b) => shelf.GetMethod("MovePick", flags)!.Invoke(null, [draft, a, b]);
        var example = rows.Take(3).Append(queen).Append(queen).ToArray();
        try
        {
            foreach (var item in example) Check(Add(item), "up to five picks accepted");
            Check(!Add(architect) && !Add(queen) && draft.Cast<object>().SequenceEqual(example),
                "a sixth selection never replaces or reorders an existing pick");
            var committed = draft.Cast<object>().ToArray();
            Move(4, 0);
            Check(draft.Cast<object>().SequenceEqual(example.Take(4).Prepend(queen)), "drag from fifth slot to first");
            Move(0, 4);
            Check(draft.Cast<object>().SequenceEqual(example), "drag across the entire lineup in both directions");
            Move(8, -1);
            Move(3, 20);
            Move(2, 2);
            Check(draft.Cast<object>().SequenceEqual(example), "out-of-range or cancelled drag leaves picks untouched");
            draft.RemoveAt(3);
            Check(draft.Count == 4 && draft[3] == queen, "remove one duplicate by index");
            Check(Add(architect) && draft[4] == architect && !Add(queen), "one deletion frees exactly one slot");
            clear.Invoke(null, null);
            Check(draft.Count == 0 && committed.SequenceEqual(example), "clearing draft leaves the active snapshot unchanged");
        }
        finally { clear.Invoke(null, null); }
    }
}
