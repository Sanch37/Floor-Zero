using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

namespace TrainingGround;

// Store switches, never live balances, combat objects or a paused/hidden UI.
internal static class TrainingPreferences
{
    internal sealed record Options
    {
        public string? FixedSeed { get; set; }
        public bool Enabled { get; set; }
        public bool LockHero { get; set; } = true;
        public bool LockEnemies { get; set; } = true;
        public bool Top { get; set; }
        public float BattleRate { get; set; } = 1;
        public double PreviewRate { get; set; } = .5;
        public bool PreviewVisuals { get; set; } = true;
        public bool PreviewSound { get; set; } = true;
        public int HiddenParts { get; set; }
        public HashSet<string> Infinite { get; set; } = [];
    }

    private static Options _options = new();
    private static bool _pending;
    private static string FileName => ProjectSettings.GlobalizePath("user://TrainingGround/preferences.json");
    internal static bool Enabled => _options.Enabled;
    internal static string? FixedSeed
    {
        get => _options.FixedSeed;
        set { _options.FixedSeed = value; Save(); }
    }
    // The preview shares these values for the current training session.
    // Save() already guards disk writes, and Load() reads fresh defaults on entry.
    internal static double PreviewRate
    {
        get => _options.PreviewRate;
        set { _options.PreviewRate = value; Save(); }
    }
    internal static bool PreviewVisuals
    {
        get => _options.PreviewVisuals;
        set { _options.PreviewVisuals = value; Save(); }
    }
    internal static bool PreviewSound
    {
        get => _options.PreviewSound;
        set { _options.PreviewSound = value; Save(); }
    }

    // Menu edits are a detached draft. Never read live run state or call
    // Save() here, as it samples the current combat UI.
    internal static Options Read()
    {
        try
        {
            if (File.Exists(FileName) && JsonSerializer.Deserialize<Options>(File.ReadAllText(FileName)) is { Enabled: true } saved)
            {
                if (saved.BattleRate is not (.25f or .5f or 1f or 2f)) saved.BattleRate = 1f;
                if (saved.PreviewRate is not (.1 or .25 or .5 or 1 or 2)) saved.PreviewRate = .5;
                saved.Infinite ??= [];
                saved.FixedSeed = TrainingSeed.Normalize(saved.FixedSeed);
                saved.HiddenParts &= 31;
                return saved;
            }
        }
        catch (Exception e) { Plugin.Log.Warn("读取训练设置失败 " + e.Message); }
        return new();
    }

    internal static void Store(Options options) =>
        Presets.WriteLocal(FileName, JsonSerializer.Serialize(options.Enabled ? options : new Options()));

    internal static void Load()
    {
        _pending = false;
        _options = Read();
        BattleRules.LockPlayer = _options.LockHero;
        BattleRules.LockEnemies = _options.LockEnemies;
        StageView.HiddenParts = _options.HiddenParts;
    }

    internal static void Toggle()
    {
        _options.Enabled = !Enabled;
        _pending = false;
        if (Save(force: true))
            Arena.Notify(Enabled ? Lang.Text("已记住训练设置，资源开关按角色保存") : Lang.Text("已关闭设置记忆，本场操作不受影响"));
        else _options.Enabled = !Enabled;
    }

    internal static void Changed() => Save();

    private static bool Save(bool force = false)
    {
        if (!force && !Enabled) return true;
        try
        {
            _options.LockHero = BattleRules.LockPlayer;
            _options.LockEnemies = BattleRules.LockEnemies;
            _options.BattleRate = Presentation.Rate;
            _options.HiddenParts = StageView.HiddenParts;
            if (Arena.Player is { PlayerCombatState: { } state } p)
            {
                _options.Top = TopMode.Enabled;
                SetResource(p, "energy", ResourceRules.Infinite(state, PlayerTools.Tool.Energy));
                SetResource(p, "stars", ResourceRules.Infinite(state, PlayerTools.Tool.Stars));
                SetResource(p, "arrows", ArrowSupply.Infinite(p));
            }
            Store(_options);
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.Warn("写入训练设置失败 " + e.Message);
            Arena.Notify(Lang.Text("训练设置未能保存，请检查用户目录"));
            return false;
        }
    }

    private static string Key(Player p, string id) => p.Character.Id.Entry + "/" + id;
    private static void SetResource(Player p, string id, bool on)
    {
        if (on) _options.Infinite.Add(Key(p, id));
        else _options.Infinite.Remove(Key(p, id));
    }
    internal static void SetExtra(Player p, string id, bool on)
    {
        SetResource(p, id, on);
        Save();
    }
    internal static bool Includes(Player p, string id) => Enabled && _options.Infinite.Contains(Key(p, id));

    internal static void BeginFight() => _pending = Enabled;

    // During room loading the previous combat can still have an active state.
    // Bind only once the new player and the current combat ID are both ready.
    internal static void Tick()
    {
        if (!_pending || !Arena.Ready || Arena.Player is not { PlayerCombatState: { } state } player ||
            CombatManager.Instance.CurrentCombatId == null || !CombatManager.Instance.IsInProgress) return;
        _pending = false;
        ResourceRules.Restore(state, Includes(player, "energy"), Includes(player, "stars"));
        if (Includes(player, "arrows")) ArrowSupply.Restore(state);
        if (_options.Top && !TopMode.Enabled) TopMode.Toggle();
        if (_options.BattleRate != 1) Presentation.RestoreRate(_options.BattleRate);
    }
}
