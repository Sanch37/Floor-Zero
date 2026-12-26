using System;
using System.Linq;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Monsters;
using Formation = System.Collections.Generic.IReadOnlyList<(MegaCrit.Sts2.Core.Models.MonsterModel Monster, string? Slot)>;

namespace TrainingGround;

// AllPossibleMonsters 还包含召唤物和后续形态，不一定能从 GenerateMonsters 抽到。
// Slot 指定该形态的原生槽位。Partner 只保留一个必要同伴，其余编队沿用原生初始化。
internal readonly record struct Opening(string? Slot = null, bool KeepParty = false, string? Partner = null)
{
    internal bool Group => KeepParty || Partner != null;

    internal static Opening For(EncounterModel encounter, MonsterModel monster, int kinds)
    {
        if (encounter.GetType().Assembly != typeof(EncounterModel).Assembly)
        {
            if (encounter.GetType().Assembly.GetName().Name == "STS2_Things")
                return Things(monster.Id.Entry);
            // 其他模组可能在生成时将成员彼此绑定，不拆分未经核实的多种怪物编队。
            return new(KeepParty: kinds > 1);
        }

        return monster switch
        {
            Crusher or Rocket or Queen or TorchHeadAmalgam or DecimillipedeSegment => new(KeepParty: true),
            KinFollower => new(Partner: "leaderSlot"),
            FatGremlin => new("fat"),
            SneakyGremlin => new("sneaky"),
            Guardbot => new("bot1", KeepParty: true),
            Stabbot or Noisebot or Zapbot => new("bot1"),
            ToughEgg => new("egg1"),
            GasBomb => new("bomb1", KeepParty: true),
            EyeWithTeeth or Parafright => new("illusion", KeepParty: true),
            BowlbugEgg or BowlbugNectar when encounter is BowlbugsWeak => new("even"),
            _ => default
        };
    }

    // 依照 STS2_Things 的 0.115 实现选择生成位置。无需引用或加载该模组。
    private static Opening Things(string id) => id switch
    {
        "THINGS_SUN_CELESTIAL" => new("sun_boss"),
        "THINGS_ECLIPSE_CELESTIAL" => new("eclipse_boss"),
        "THINGS_CHROMATIC_SLIME_MEDIUM_AMBER" or "THINGS_CHROMATIC_SLIME_MEDIUM_AZURE"
            or "THINGS_CHROMATIC_SLIME_MEDIUM_CRIMSON" => new("med_1"),
        "THINGS_CHROMATIC_SLIME_SMALL_AMBER" or "THINGS_CHROMATIC_SLIME_SMALL_AZURE"
            or "THINGS_CHROMATIC_SLIME_SMALL_CRIMSON" => new("small_2"),
        "THINGS_SOUL_ROE" => new("soul_roe_1"),
        // 人面柱和人面塔的原生实例持有整组控制器。新实例在进房时自动走 ForStandalone。
        "THINGS_HUMAN_FACE_COLUMN" => new("column_bottom"),
        "THINGS_HUMAN_FACE_TOWER_WRATH" => new("wrath"),
        "THINGS_HUMAN_FACE_TOWER_LAMENT" => new("lament"),
        "THINGS_HUMAN_FACE_TOWER_BASTION" => new("bastion"),
        "THINGS_HUMAN_FACE_TOWER_MOCKERY" => new("mockery"),
        // 原遭遇将石柱标记为石匠的随从，未绑定石匠的新实例可独立站立和倒塌。
        "THINGS_CRUMBLING_PILLAR" => new("pillar"),
        // 触手、洞神双手和索道是场景的一部分，保留与背景同步的原始组件。
        "THINGS_ABYSSAL_INKMAW" or "THINGS_ABYSSAL_CRUSHING_TENTACLE" or "THINGS_ABYSSAL_INK_TENTACLE"
            or "THINGS_CAVE_GOD_BODY" or "THINGS_CAVE_GOD_LEFT_HAND" or "THINGS_CAVE_GOD_RIGHT_HAND"
            or "THINGS_CORSAIR_GALLEON" or "THINGS_CORSAIR_ZIPLINE" => new(KeepParty: true),
        "THINGS_ABYSSAL_GLAND_TENTACLE" or "THINGS_ABYSSAL_SHELL_TENTACLE"
            or "THINGS_ABYSSAL_SPIKE_TENTACLE" => new("outer_left_tentacle", KeepParty: true),
        "THINGS_CAVE_GOD_CAPTIVE_CLAW" => new("captive_hand", KeepParty: true),
        "THINGS_CORSAIR_BOSUN_BOT" or "THINGS_CORSAIR_BULWARK_BOT" or "THINGS_CORSAIR_CUTLASS_BOT"
            or "THINGS_CORSAIR_GUNNER_BOT" or "THINGS_CORSAIR_POWDER_BOT" => new("bot_1", KeepParty: true),
        // 随从不能作为唯一的敌人，否则战斗会直接结束。
        "THINGS_DINING_CART" => new(KeepParty: true),
        "THINGS_GRAVETIDE_CORPSE_SLUG" => new(Partner: "gravetide_slug"),
        "THINGS_GRAVETIDE_SLUG_CORPSE" => new("gravetide_corpse_slug_1", Partner: "gravetide_slug"),
        "THINGS_ORIGIN_EYE_WITH_TEETH" => new("illusion1", KeepParty: true),
        _ => default
    };

    internal Formation? Select(EncounterModel encounter, MonsterModel selected)
    {
        Formation original = encounter.MonstersWithSlots;
        var target = original.FirstOrDefault(pair => pair.Monster.Id == selected.Id);
        if (Slot != null)
        {
            // 部分本体场景只在 tscn 声明固定槽位。若有对外公开的列表，先校验再离开旧战场。
            if (!encounter.HasScene || encounter.Slots.Count > 0 && !encounter.Slots.Contains(Slot))
                throw new InvalidOperationException(Lang.Fmt($"{encounter.Id} 缺少槽位 {Slot}"));
            target = (selected.ToMutable(), Slot);
        }
        else if (target.Monster == null)
        {
            // 本体的随机劫掠者、史莱姆等使用自动站位，直接放置选中的种类。
            if (Group || encounter.HasScene || encounter.GetType().Assembly != typeof(EncounterModel).Assembly)
                return null;
            target = (selected.ToMutable(), null);
        }

        if (Partner is { } required)
        {
            var partner = original.Single(pair => pair.Slot == required);
            return selected is KinFollower ? [target, partner] : [partner, target];
        }
        if (!KeepParty) return [target];
        if (Slot == null) return original;
        var slot = Slot;
        if (original.Any(pair => pair.Slot == slot))
            throw new InvalidOperationException(Lang.Fmt($"{encounter.Id} 的槽位 {slot} 已被占用"));
        return [.. original, target];
    }
}
