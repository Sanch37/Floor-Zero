using System;
using System.Linq;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;

namespace TrainingGround;

// Persist only the user's seed. The opening already owns detached pre-fight
// streams and is released along with the temporary run.
internal static class TrainingSeed
{
    internal static string? Current => Arena.Player?.RunState.Rng.StringSeed;
    internal static string? Selected => Normalize(TrainingPreferences.FixedSeed);

    internal static string? Normalize(string? value)
    {
        var seed = value?.Trim();
        if (seed is not { Length: > 0 and <= SeedHelper.seedDefaultLength } ||
            !seed.All(char.IsAsciiLetterOrDigit)) return null;
        return SeedHelper.CanonicalizeSeed(seed);
    }

    internal static bool Valid(string? value) => Normalize(value) != null;

    internal static bool Set(string? seed)
    {
        var normalized = Normalize(seed);
        if (seed != null && normalized == null) return false;
        TrainingPreferences.FixedSeed = normalized;
        return true;
    }

    // A freshly entered seed starts a new sequence. Subsequent rematches
    // restore its exact cursor, not a previous inventory or a recorded deal.
    internal static bool RestoreIfMatching(Player player, OpeningSnapshot? opening)
    {
        if (Selected is not { } locked || opening?.Seed != locked ||
            player.RunState.Rng.StringSeed != locked) return false;
        opening.RestoreRandomness(player);
        return true;
    }
}
