using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Rooms;

namespace TrainingGround;

internal static partial class BattleRules
{
    // Match the compendium's first map for monsters shared by several acts.
    // Ignore foreign summons that happen to appear in another mod's encounters.
    private static readonly Lazy<Dictionary<ModelId, ActModel>> MonsterMaps = new(() =>
    {
        var maps = new Dictionary<ModelId, ActModel>();
        foreach (var act in ModelDb.Acts.OrderByDescending(a => a.GetType().Assembly == typeof(ActModel).Assembly))
        {
            try
            {
                foreach (var encounter in act.AllEncounters)
                    foreach (var member in encounter.AllPossibleMonsters)
                        if (member.GetType().Assembly == encounter.GetType().Assembly)
                            maps.TryAdd(member.Id, act);
            }
            catch (Exception e)
            {
                Plugin.Log.Warn($"无法读取地图 {act.Id} 的怪物背景 {e.GetBaseException().Message}");
            }
        }
        return maps;
    });

    private static ActModel? BackgroundAct(MonsterModel monster, EncounterModel encounter)
    {
        // Events and optional encounters can be absent from ActModel.AllEncounters.
        if (encounter is BattlewornDummyEventV1Encounter or BattlewornDummyEventV2Encounter or BattlewornDummyEventV3Encounter)
            return ModelDb.Act<Glory>();
        if (encounter is MysteriousKnightEventEncounter) return ModelDb.Act<Hive>();
        return monster.Id.Entry switch
        {
            "THINGS_HANGING_WORM" or "THINGS_HANGING_COCOON" or "THINGS_BLOODWING_MOTH" => ModelDb.Act<Overgrowth>(),
            "THINGS_LAGAVULIN_HATCHLING" or "THINGS_SOUL_ROE" or "THINGS_SOUL_ROES" or
                "THINGS_GRAVETIDE_CORPSE_SLUG" or "THINGS_GRAVETIDE_SLUG_CORPSE" => ModelDb.Act<Underdocks>(),
            "THINGS_QUIRKY_HOPPER" or "THINGS_GILDED_SCARAB" => ModelDb.Act<Hive>(),
            _ => MonsterMaps.Value.GetValueOrDefault(monster.Id)
        };
    }

    private static TrainingBackground? _loadingBackground;
    private static BackgroundAssets? _lastScenery;
    private static bool _automaticScenery;

    // Only keep layer paths, never a scene node or an encounter from a previous room.
    private sealed class TrainingBackground : IDisposable
    {
        internal readonly EncounterModel Encounter;
        internal readonly ActModel? Act;
        internal readonly bool Fixed;
        internal bool Automatic;
        internal BackgroundAssets? Assets;

        internal TrainingBackground(EncounterModel encounter, MonsterModel pick, int picks)
        {
            Encounter = encounter;
            bool custom = AccessTools.Property(typeof(EncounterModel), "HasCustomBackground").GetValue(encounter) is true;
            Fixed = RequiresBackdrop(encounter) || (custom && encounter.GetType().Assembly != typeof(EncounterModel).Assembly);
            if (picks == 1 && !custom && !Fixed) Act = Arena.LineupMap ?? BackgroundAct(pick, encounter);
            if (Fixed || (picks == 1 && custom) || Act != null)
                Automatic = true;
            else
            {
                Assets = _lastScenery;
                Automatic = _automaticScenery;
            }
            _loadingBackground = this;
        }

        internal void Commit()
        {
            if (Fixed || _loadingBackground != this || Assets == null) return;
            _lastScenery = Assets;
            _automaticScenery = Automatic;
        }

        public void Dispose()
        {
            if (_loadingBackground == this) _loadingBackground = null;
        }
    }

    internal static bool UsesTrainingBackground(EncounterModel encounter) =>
        Arena.Active && _loadingBackground is { Automatic: true } pending && ReferenceEquals(pending.Encounter, encounter);

    internal static void ManualBackground(string key)
    {
        if (string.Equals(Arena.Player?.RunState.Act.Id.Entry, key, StringComparison.OrdinalIgnoreCase))
            _automaticScenery = false;
    }

    internal static void ResetTrainingBackground()
    {
        _loadingBackground = null;
        _lastScenery = null;
        _automaticScenery = false;
    }

    // Preloading and rendering ask the same mutable encounter for its assets.
    // Supply the previous layers or the picked monster's act without editing RunState.
    [HarmonyPrefix, HarmonyPatch(typeof(EncounterModel), "GetBackgroundAssets")]
    private static void PrepareBackground(EncounterModel __instance, ref BackgroundAssets? ____backgroundAssets,
        MegaCrit.Sts2.Core.Random.Rng rng)
    {
        if (!Arena.Active || _loadingBackground is not { } pending ||
            !ReferenceEquals(pending.Encounter, __instance) || ____backgroundAssets != null) return;
        if (pending.Act == null)
        {
            ____backgroundAssets = pending.Assets;
            return;
        }
        try { ____backgroundAssets = pending.Act.GenerateBackgroundAssets(rng); }
        catch (Exception e)
        {
            // Third-party maps may not ship the game's standard layer directory.
            Plugin.Log.Warn($"地图 {pending.Act.Id} 缺少背景，沿用原场景 {e.GetBaseException().Message}");
            ____backgroundAssets = _lastScenery;
            pending.Automatic = _automaticScenery;
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(EncounterModel), "GetBackgroundAssets")]
    private static void RememberBackground(EncounterModel __instance, BackgroundAssets __result)
    {
        if (Arena.Active && _loadingBackground is { } pending && ReferenceEquals(pending.Encounter, __instance))
            pending.Assets = __result;
    }
}
