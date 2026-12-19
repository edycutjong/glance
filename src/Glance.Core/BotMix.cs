namespace Glance.Core;

/// <summary>The soak's seeded bot-profile mix (soak.md): shared by the H1 logic soak and the scene soak (H2/H3) so every harness plays the same crowd.</summary>
public static class BotMix
{
    /// <summary>Cumulative-weight order. The blind-corner share is split by seed between the two blind profiles.</summary>
    private static readonly (double Weight, BotProfile Profile)[] Weights =
    [
        (0.50, BotProfile.Median), (0.20, BotProfile.Novice), (0.10, BotProfile.Strong), (0.05, BotProfile.BlindLowerRight),
        (0.03, BotProfile.Clicker), (0.02, BotProfile.RhythmClicker), (0.05, BotProfile.WalkAway),
        (0.025, BotProfile.Hesitant), (0.025, BotProfile.Noisy),
    ];

    public static double TotalWeight => Weights.Sum(w => w.Weight);

    public static BotProfile Pick(SeededRandom rng)
    {
        ArgumentNullException.ThrowIfNull(rng);
        var u = rng.NextDouble();
        var acc = 0.0;
        foreach (var (w, p) in Weights)
        {
            acc += w;
            if (u < acc)
            {
                return p == BotProfile.BlindLowerRight && rng.NextDouble() < 0.5 ? BotProfile.BlindUpperLeft : p;
            }
        }
        return BotProfile.Median;
    }

    /// <summary>Walk-away players stop moving and clicking at a random moment before 32 s of play; everyone else never stops (ms of play).</summary>
    public static double StopAtMs(BotProfile profile, SeededRandom rng)
    {
        ArgumentNullException.ThrowIfNull(rng);
        return profile == BotProfile.WalkAway ? 6_000 + (rng.NextDouble() * 26_000) : double.MaxValue;
    }
}
