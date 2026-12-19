namespace Glance.Core.Tests;

public class ScorerPropertyTests
{
    private static readonly double[] RefreshRates = [60, 75, 120, 144, 165, 240];
    private static readonly int[] EightPerCorner = [8, 8, 8, 8];

    [Fact]
    public void Combine_stays_in_range_and_matches_the_weighted_formula()
    {
        for (var d = 0; d <= 50; d++)
        {
            for (var f = 0; f <= 50; f++)
            {
                var det = d / 50.0;
                var fix = f / 50.0;
                var raw = 1000 * ((0.65 * det) + (0.35 * fix));
                for (var fa = 0; fa <= 50; fa++)
                {
                    int score = Scorer.Combine(det, fix, fa);
                    Assert.InRange(score, 0, 1000);
                    // The specification does not choose a midpoint rounding convention.
                    if (Math.Abs((raw - Math.Floor(raw)) - 0.5) > 1e-10)
                    {
                        var expected = Math.Clamp((int)Math.Floor(raw + 0.5) - (40 * Math.Min(fa, 5)), 0, 1000);
                        Assert.Equal(expected, score);
                    }
                }
            }
        }
    }

    [Fact]
    public void Combine_is_monotone_and_each_uncapped_false_alarm_costs_40()
    {
        var rng = new SeededRandom(0x12345678);
        for (var i = 0; i < 20_000; i++)
        {
            var det = rng.NextDouble();
            var fix = rng.NextDouble();
            var higherDet = det + ((1 - det) * rng.NextDouble());
            var higherFix = fix + ((1 - fix) * rng.NextDouble());
            var fa = rng.NextInt(51);
            var score = Scorer.Combine(det, fix, fa);
            Assert.True(Scorer.Combine(higherDet, fix, fa) >= score);
            Assert.True(Scorer.Combine(det, higherFix, fa) >= score);
            Assert.True(Scorer.Combine(det, fix, fa + 1) <= score);
            if (fa < 5)
            {
                Assert.Equal(Math.Max(0, score - 40), Scorer.Combine(det, fix, fa + 1));
            }
        }
    }

    [Fact]
    public void False_alarm_penalty_caps_at_200_including_at_the_floor()
    {
        for (var d = 0; d <= 20; d++)
        {
            for (var f = 0; f <= 20; f++)
            {
                var det = d / 20.0;
                var fix = f / 20.0;
                var unpenalized = Scorer.Combine(det, fix, 0);
                var capped = Math.Max(0, unpenalized - 200);
                for (var fa = 5; fa <= 50; fa++)
                {
                    Assert.Equal(capped, Scorer.Combine(det, fix, fa));
                }
            }
        }
        Assert.Equal(800, Scorer.Combine(1, 1, 50));
    }

    [Fact]
    public void Stamps_use_strict_ring_boundary_and_unreliable_takes_precedence()
    {
        for (var fa = 0; fa <= 50; fa++)
        {
            foreach (var fix in new[] { 0.0, 0.4999, 0.5, 1.0 })
            {
                var expected = fa >= 5 ? Stamp.Unreliable : fix < 0.5 ? Stamp.RingLost : Stamp.None;
                Assert.Equal(expected, Scorer.StampFor(fa, fix));
            }
        }
        Assert.Equal(Stamp.None, Scorer.StampFor(4, 0.5));
        Assert.Equal(Stamp.RingLost, Scorer.StampFor(4, 0.4999));
        Assert.Equal(Stamp.Unreliable, Scorer.StampFor(5, 0.5));
        Assert.Equal(Stamp.Unreliable, Scorer.StampFor(5, 0.4999));
    }

    [Fact]
    public void Finished_runs_apply_eligibility_boundaries_and_withhold_ranking()
    {
        foreach (var fa in new[] { 4, 5 })
        {
            foreach (var inTicks in new[] { 1799, 1800 })
            {
                var run = new Run(123, 60);
                for (var i = 0; i < fa; i++)
                {
                    run.Click(6000 + i);
                }
                for (var i = 0; i < inTicks; i++)
                {
                    run.RingTick(true);
                }
                var result = run.Finish();
                var stamp = fa == 5 ? Stamp.Unreliable : inTicks < 1800 ? Stamp.RingLost : Stamp.None;
                Assert.Equal(fa, result.FalseAlarms);
                Assert.Equal(inTicks / 3600.0, result.Fix);
                Assert.Equal(stamp, result.Stamp);
                Assert.Equal(stamp == Stamp.None, result.Ranked);
            }
        }
    }

    [Fact]
    public void Perfect_runs_score_1000_with_exact_Det_one_across_seeds_and_refresh_rates()
    {
        foreach (var hz in RefreshRates)
        {
            double[]? firstDurations = null;
            for (ulong seed = 0; seed < 64; seed++)
            {
                var result = new BotPlayer(BotProfile.Perfect, seed).Play(seed * 1_000_003, hz);
                Assert.Equal(36, result.FlaresCaught);
                Assert.All(result.FlareHits, Assert.True);
                Assert.Equal(1.0, result.Det);
                Assert.Equal(1.0, result.Fix);
                Assert.Equal(0, result.FalseAlarms);
                Assert.Equal(1000, result.Score);
                Assert.Equal(Stamp.None, result.Stamp);
                Assert.True(result.Ranked);
                firstDurations ??= result.PresentedMs.ToArray();
                Assert.Equal(firstDurations, result.PresentedMs);
            }
        }
    }

    [Fact]
    public void Every_bot_profile_has_bounded_Det_zero_exactly_when_nothing_was_caught()
    {
        foreach (var hz in RefreshRates)
        {
            var perfect = new BotPlayer(BotProfile.Perfect, 0).Play(0, hz);
            var minimum = MinimumPresentedMs(hz);
            var perfectSum = perfect.PresentedMs.Sum(d => ReferenceWeight(d, minimum));
            foreach (var profile in Enum.GetValues<BotProfile>())
            {
                for (ulong seed = 0; seed < 12; seed++)
                {
                    var run = new BotPlayer(profile, seed ^ 0xB07UL).PlayRun(seed * 1_000_003, hz);
                    var result = run.Finish();
                    Assert.InRange(result.Det, 0, 1);
                    Assert.Equal(result.FlaresCaught == 0, result.Det == 0);
                    Assert.Equal(result.FlareHits.Count(hit => hit), result.FlaresCaught);
                    var caughtSum = result.PresentedMs.Zip(result.FlareHits)
                        .Where(pair => pair.Second)
                        .Sum(pair => ReferenceWeight(pair.First, minimum));
                    Assert.Equal(caughtSum / perfectSum, result.Det, 12);
                    Assert.Equal(3600, run.RingTicks);
                    Assert.Equal(run.RingInTicks / 3600.0, result.Fix);
                    Assert.Equal(result.Stamp == Stamp.None, result.Ranked);
                }
            }
        }
    }

    [Fact]
    public void Flare_weight_follows_the_log_formula_and_strictly_decreases_with_duration()
    {
        foreach (var hz in RefreshRates)
        {
            var minimum = MinimumPresentedMs(hz);
            Assert.Equal(40, Scorer.S(minimum, minimum), 12);
            Assert.Equal(2, Scorer.S(450, minimum), 12);
            Assert.Equal(40, Scorer.S(minimum / 2, minimum));
            Assert.Equal(2, Scorer.S(900, minimum));
            var previous = Scorer.S(minimum, minimum);
            for (var i = 1; i <= 400; i++)
            {
                var duration = minimum + ((450 - minimum) * i / 400);
                var weight = Scorer.S(duration, minimum);
                Assert.Equal(ReferenceWeight(duration, minimum), weight, 12);
                Assert.True(weight < previous);
                previous = weight;
            }
        }
    }

    [Fact]
    public void Every_corner_count_table_follows_the_independent_binomial_rule()
    {
        for (var a = 0; a <= 8; a++)
        {
            for (var b = 0; b <= 8; b++)
            {
                for (var c = 0; c <= 8; c++)
                {
                    for (var d = 0; d <= 8; d++)
                    {
                        int[] hits = [a, b, c, d];
                        var total = hits.Sum();
                        var tails = hits.Select(h => ReferenceTail(h, (total - h + 1) / 26.0)).ToArray();
                        var candidates = Enumerable.Range(0, 4)
                            .Where(q => 8 - hits[q] >= 2 && tails[q] < 0.01).ToArray();
                        var finding = Evidence.Find(hits, EightPerCorner, 37);
                        for (var q = 0; q < 4; q++)
                        {
                            Assert.Equal(tails[q], finding.Tails[q], 12);
                        }
                        if (total < 12)
                        {
                            Assert.Equal(FindingKind.TooFew, finding.Kind);
                            Assert.Null(finding.Corner);
                        }
                        else if (candidates.Length == 0)
                        {
                            Assert.Equal(FindingKind.EvenField, finding.Kind);
                            Assert.Null(finding.Corner);
                        }
                        else
                        {
                            Assert.Equal(FindingKind.Named, finding.Kind);
                            Assert.NotNull(finding.Corner);
                            var named = (int)finding.Corner.Value;
                            Assert.Contains(named, candidates);
                            Assert.InRange(hits[named], 0, 6);
                            Assert.True(tails[named] < 0.01);
                            Assert.Equal(candidates.Min(q => tails[q]), tails[named], 12);
                            Assert.Equal(hits.Min(), hits[named]);
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Corner_ties_are_reproducible_and_seed_dependent()
    {
        int[] hits = [1, 1, 8, 8];
        var picks = new HashSet<Corner>();
        for (ulong seed = 0; seed < 200; seed++)
        {
            var finding = Evidence.Find(hits, EightPerCorner, seed);
            Assert.Equal(FindingKind.Named, finding.Kind);
            Assert.NotNull(finding.Corner);
            Assert.Equal(finding.Corner, Evidence.Find(hits, EightPerCorner, seed).Corner);
            picks.Add(finding.Corner.Value);
        }
        Assert.Equal(2, picks.Count);
        Assert.Contains(Corner.LowerRight, picks);
        Assert.Contains(Corner.LowerLeft, picks);
    }

    [Fact]
    public void Perfect_edge_speed_is_the_geometric_mean_of_presentations_21_through_36()
    {
        foreach (var hz in RefreshRates)
        {
            for (ulong seed = 0; seed < 64; seed++)
            {
                var result = new BotPlayer(BotProfile.Perfect, seed).Play(seed * 1_000_003, hz);
                Assert.Equal(36, result.PresentedMs.Count);
                Assert.Equal(ReferenceEdgeSpeed(result.PresentedMs), result.EdgeSpeedMs);
            }
        }
    }

    [Fact]
    public void Edge_speed_uses_the_same_presentation_window_when_durations_vary()
    {
        foreach (var hz in RefreshRates)
        {
            for (ulong seed = 0; seed < 30; seed++)
            {
                var result = new BotPlayer(BotProfile.Median, seed).Play(seed * 1_000_003, hz);
                Assert.Equal(36, result.PresentedMs.Count);
                Assert.Equal(ReferenceEdgeSpeed(result.PresentedMs), result.EdgeSpeedMs);
            }
        }
    }

    private static double MinimumPresentedMs(double hz)
    {
        var frameMs = 1000 / hz;
        return Math.Max(3, (int)Math.Ceiling((50 / frameMs) - 1e-9)) * frameMs;
    }

    private static double ReferenceWeight(double duration, double minimum) =>
        Math.Clamp(40 * (0.05 + (0.95 * Math.Log(450 / duration) / Math.Log(450 / minimum))), 2, 40);

    private static double ReferenceTail(int hits, double probability)
    {
        int[] choose = [1, 8, 28, 56, 70, 56, 28, 8, 1];
        var sum = 0.0;
        for (var k = 0; k <= hits; k++)
        {
            sum += choose[k] * Math.Pow(probability, k) * Math.Pow(1 - probability, 8 - k);
        }
        return sum;
    }

    private static int ReferenceEdgeSpeed(IReadOnlyList<double> durations)
    {
        var last16 = durations.Skip(20).Take(16).ToArray();
        var product = last16.Aggregate(1.0, (current, duration) => current * duration);
        return (int)Math.Round(Math.Pow(product, 1.0 / 16), MidpointRounding.AwayFromZero);
    }
}