using MegaCrit.Sts2.Core.Models;

namespace TrainingGround;

internal static class MonsterPreviewTiming
{
    // v0.115.0, seconds on the clip's own clock. Match GenerateAnimator's
    // exact clip to the first hit of a standard-speed WithAttackerAnim.
    // Shared clips with different delays (e.g. SoulNexus attack) stay unknown.
    internal static double? Impact(MonsterModel monster, string clip)
    {
        var type = monster.GetType();
        if (type.Assembly != typeof(MonsterModel).Assembly ||
            type.Namespace != "MegaCrit.Sts2.Core.Models.Monsters") return null;

        return (type.Name, clip) switch
        {
            ("BygoneEffigy" or "InfestedPrism" or "LivingFog" or "SneakyGremlin", "attack") => 0.10,
            ("Exoskeleton" or "FakeMerchantMonster" or "HauntedShip" or "LeafSlimeM" or
             "LeafSlimeS" or "Nibbit" or "Parafright" or "Seapunk" or "TheAdversaryMkOne" or
             "TheAdversaryMkThree" or "TheAdversaryMkTwo" or "TheForgotten" or "TheLost" or
             "TwigSlimeM" or "TwigSlimeS", "attack") => 0.15,
            ("WaterfallGiant", "attack_buff") => 0.15,
            ("GremlinMerc" or "LagavulinMatriarch", "attack_double") => 0.15,
            ("FakeMerchantMonster" or "Seapunk", "attack_multi") => 0.15,
            ("GremlinMerc" or "Toadpole", "attack_single") => 0.15,
            ("Toadpole", "attack_single_buffed") => 0.15,
            ("FakeMerchantMonster", "attack_throw") => 0.15,
            ("HauntedShip", "attack_triple") => 0.15,
            ("CalcifiedCultist" or "DampCultist" or "FossilStalker" or "LouseProgenitor" or
             "ScrollOfBiting" or "SlimedBerserker" or "SlitheringStrangler" or "TerrorEel" or
             "ToughEgg", "attack") => 0.20,
            ("KinFollower", "attack_boomerang" or "attack_slash") => 0.20,
            ("SlitheringStrangler", "attack_defend") => 0.20,
            ("FossilStalker" or "InfestedPrism" or "PunchConstruct" or "ScrollOfBiting",
             "attack_double") => 0.20,
            ("TestSubject", "attack_double1" or "attack_double2" or "attack_double3") => 0.20,
            ("LouseProgenitor", "attack_web") => 0.20,
            ("CrossbowRubyRaider" or "Entomancer" or "PunchConstruct" or "ShrinkerBeetle" or
             "Tunneler" or "TwoTailedRat", "attack") => 0.25,
            ("TestSubject", "attack_big1" or "attack_big2" or "attack_big3") => 0.25,
            ("TheInsatiable", "attack_bite") => 0.25,
            ("InfestedPrism", "attack_block") => 0.25,
            ("SpectralKnight", "attack_flame" or "attack_sword") => 0.25,
            ("SkulkingColony", "attack_heavy") => 0.25,
            ("TerrorEel", "attack_triple") => 0.25,
            ("SnappingJaxfruit", "cast") => 0.25,
            ("BowlbugEgg" or "BowlbugNectar" or "BowlbugSilk" or "Chomper" or "DevotedSculptor" or
             "Flyconid" or "HunterKiller" or "LivingShield" or "Ovicopter" or "PhantasmalGardener" or
             "TheObscura" or "ThievingHopper" or "WaterfallGiant", "attack") => 0.30,
            ("WaterfallGiant", "attack_debuff") => 0.30,
            ("CorpseSlug", "attack_double") => 0.30,
            ("Inklet", "attack_fast") => 0.30,
            ("Aeonglass" or "CorpseSlug" or "Exoskeleton", "attack_heavy") => 0.30,
            ("ThievingHopper", "attack_hover") => 0.30,
            ("PhantasmalGardener", "attack_multi") => 0.30,
            ("Entomancer", "attack_ranged") => 0.30,
            ("TheInsatiable", "attack_thrash") => 0.30,
            ("FrogKnight", "attack_tongue") => 0.30,
            ("HunterKiller" or "Toadpole", "attack_triple") => 0.30,
            ("Axebot" or "Mawler" or "Vantom", "attack") => 0.35,
            ("Byrdonis" or "TurretOperator", "attack") => 0.40,
            ("VineShambler", "attack_chomp" or "attack_swipe") => 0.40,
            ("MechaKnight", "attack_cleave") => 0.40,
            ("Aeonglass" or "Vantom", "attack_double") => 0.40,
            ("KinPriest", "attack_laser") => 0.40,
            ("SewerClam", "attack") => 0.45,
            ("SkulkingColony", "attack_double") => 0.45,
            ("SoulFysh", "attack_heavy") => 0.45,
            ("AssassinRubyRaider" or "AxeRubyRaider" or "Fogmog" or "FrogKnight" or "GlobeHead" or
             "Myte", "attack") => 0.50,
            ("SkulkingColony", "attack_buff") => 0.50,
            ("OwlMagistrate", "attack_dive" or "attack_peck") => 0.50,
            ("FlailKnight", "attack_flail" or "attack_ram") => 0.50,
            ("KnowledgeDemon", "attack_medium") => 0.50,
            ("VineShambler", "attack_vines") => 0.50,
            ("GlobeHead", "cast") => 0.50,
            ("PhrogParasite", "attack") => 0.55,
            ("BruteRubyRaider" or "Fabricator" or "Queen" or "Stabbot" or "TorchHeadAmalgam" or
             "Zapbot", "attack") => 0.60,
            ("SoulFysh", "attack_beckon") => 0.60,
            ("SoulFysh", "attack_debuff") => 0.65,
            ("Inklet", "attack") => 0.75,
            ("Axebot", "special") => 0.80,
            ("KnowledgeDemon", "attack_heavy") => 0.85,
            ("FuzzyWurmCrawler", "attack") => 1.00,
            // Both grenade moves use a zero windup followed by WithWaitBeforeHit(1, 1).
            ("KinPriest", "attack_grenade") => 1.00,
            ("SoulNexus", "cast") => 1.00,
            ("MagiKnight", "attack_bomb" or "attack_ram") => 1.20,
            ("MechaKnight", "attack_flame") => 1.50,
            _ => null
        };
    }
}
