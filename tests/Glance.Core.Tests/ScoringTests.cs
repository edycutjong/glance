namespace Glance.Core.Tests;

public class ScoringTests
{
    [Theory]
    [InlineData(60.0)]
    [InlineData(75.0)]
    [InlineData(120.0)]
    [InlineData(144.0)]
    public void A_perfect_run_scores_1000_with_Det_1_on_every_seed_and_refresh_rate(double hz)
    {
        for (ulong seed = 0; seed < 25; seed++)
        {
            var r = new BotPlayer(BotProfile.Perfect, seed).Play(seed * 1_000_003, hz);
            Assert.Equal(1000, r.Score);
            Assert.Equal(1.0, r.Det, 12);
            Assert.Equal(1.0, r.Fix);
            Assert.Equal(Stamp.None, r.Stamp);
            Assert.Equal(36, r.FlaresCaught);
        }
    }

    [Fact]
    public void S_runs_from_2_at_450_ms_to_40_at_D_min()
    {
        Assert.Equal(2, Scorer.S(450, 50), 9);
        Assert.Equal(40, Scorer.S(50, 50), 9);
        Assert.Equal(2, Scorer.S(500, 50)); // clamped
        Assert.True(Scorer.S(100, 50) > Scorer.S(150, 50));
    }

    [Theory]
    [InlineData(1.0, 1.0, 0, 1000)]
    [InlineData(0.0, 0.0, 0, 0)]
    [InlineData(0.0, 1.0, 0, 350)]
    [InlineData(1.0, 0.0, 0, 650)]
    [InlineData(1.0, 1.0, 2, 920)]
    [InlineData(1.0, 1.0, 9, 800)] // penalty capped at 5 x 40
    [InlineData(0.1, 0.1, 5, 0)] // clamped at 0
    public void Score_combines_Det_Fix_and_the_capped_false_alarm_penalty(double det, double fix, int fa, int expected) =>
        Assert.Equal(expected, Scorer.Combine(det, fix, fa));

    [Theory]
    [InlineData(4, 0.9, Stamp.None)]
    [InlineData(5, 0.9, Stamp.Unreliable)]
    [InlineData(0, 0.49, Stamp.RingLost)]
    [InlineData(0, 0.5, Stamp.None)]
    [InlineData(7, 0.2, Stamp.Unreliable)]
    public void Stamps_withhold_the_score_for_five_false_alarms_or_a_lost_ring(int fa, double fix, Stamp expected) =>
        Assert.Equal(expected, Scorer.StampFor(fa, fix));

    [Fact]
    public void Never_clicking_scores_only_the_ring_share_and_reads_too_few()
    {
        var r = new BotPlayer(BotProfile.NeverNotices, 9, ringIn: 0.95).Play(9);
        Assert.Equal(0, r.FlaresCaught);
        Assert.Equal(0, r.Det);
        Assert.Equal(0.95, r.Fix, 6);
        Assert.InRange(r.Score, 332, 333); // 1000 x 0.35 x 0.95 = 332.5 (binary rounding decides the last point)
        Assert.Equal(FindingKind.TooFew, r.Finding.Kind);
        Assert.Equal("Too few flares noticed to compare corners", r.Finding.Sentence());
        Assert.Equal(450, r.EdgeSpeedMs);
        Assert.All(r.BestMs, b => Assert.Null(b));
    }

    [Fact]
    public void Edge_speed_is_the_geometric_mean_of_flares_21_to_36()
    {
        var r = new BotPlayer(BotProfile.Perfect, 1).Play(1);
        var tail = Staircase.PerfectSequence(60).Skip(20).ToArray();
        var expected = (int)Math.Round(Math.Exp(tail.Average(Math.Log)));
        Assert.Equal(expected, r.EdgeSpeedMs);
        Assert.Equal(50, r.EdgeSpeedMs);
    }

    [Fact]
    public void Field_map_counts_add_up_to_the_budget()
    {
        var r = new BotPlayer(BotProfile.Median, 77).Play(77);
        Assert.Equal(36, r.Shown.Sum());
        Assert.Equal(r.FlaresCaught, r.Hits.Sum());
        Assert.Equal(32, r.Finding.Corners.Sum(c => c.Shown));
        Assert.Equal(4, r.Minimap.Shown);
        Assert.Equal(32, r.Eccentricity.Sum(e => e.Shown));
        Assert.Equal(r.Finding.PolarCaught, r.Eccentricity.Sum(e => e.Hits));
        Assert.All(r.Eccentricity, e => Assert.InRange(e.Shown, 8, 16)); // 8 first-pass spots per ring + 0..8 re-tests
        Assert.Matches("^inner \\d+ of \\d+ · middle \\d+ of \\d+ · outer \\d+ of \\d+$", r.EccentricityLine());
        Assert.All(r.Finding.Corners, c => Assert.Equal(8, c.Shown));
        for (var i = 0; i < 28; i++)
        {
            Assert.Equal(r.Hits[i] > 0, r.BestMs[i].HasValue);
        }
    }
}

public class EvidenceTests
{
    private static Finding Find(params int[] hits) => Evidence.Find(hits, [8, 8, 8, 8], 1);

    [Fact]
    public void A_clearly_weaker_corner_is_named_with_its_counts()
    {
        var f = Find(2, 8, 8, 8);
        Assert.Equal(FindingKind.Named, f.Kind);
        Assert.Equal(Corner.LowerRight, f.Corner);
        Assert.Equal("This run, lower right was your least-noticed corner: 2 of 8 flares there, 24 of 24 elsewhere", f.Sentence());
    }

    [Fact]
    public void One_miss_is_never_enough_to_name_a_corner()
    {
        Assert.Equal(FindingKind.EvenField, Find(8, 8, 7, 8).Kind);
    }

    [Fact]
    public void A_typical_spread_is_an_even_field_with_the_four_counts()
    {
        var f = Find(6, 5, 7, 6);
        Assert.Equal(FindingKind.EvenField, f.Kind);
        Assert.Equal("Even field this run: no corner stood out (every corner caught 5 to 7 of 8 flares)", f.Sentence());
    }

    [Fact]
    public void Below_12_of_32_caught_no_comparison_is_made()
    {
        Assert.Equal(FindingKind.TooFew, Find(0, 4, 4, 3).Kind);
        Assert.Equal(FindingKind.Named, Find(0, 4, 4, 4).Kind); // 12 caught: compared, and 0 of 8 vs 12 of 24 stands out
    }

    [Fact]
    public void Tail_is_the_one_sided_binomial_against_the_rest_of_the_field()
    {
        var f = Find(3, 8, 8, 7);
        var pr = (23 + 1.0) / (24 + 2.0);
        Assert.Equal(Evidence.BinomialCdf(3, 8, pr), f.Tails[0], 12);
    }

    [Fact]
    public void Binomial_cdf_matches_known_values()
    {
        Assert.Equal(0.5, Evidence.BinomialCdf(0, 1, 0.5), 12);
        Assert.Equal(0.144531250, Evidence.BinomialCdf(2, 8, 0.5), 9); // (1 + 8 + 28) / 256
        Assert.Equal(1, Evidence.BinomialCdf(8, 8, 0.3));
        Assert.Equal(0, Evidence.BinomialCdf(-1, 8, 0.3));
    }

    [Fact]
    public void When_several_corners_pass_the_smallest_tail_wins()
    {
        var f = Find(1, 3, 8, 8);
        Assert.Equal(Corner.LowerRight, f.Corner);
    }

    [Fact]
    public void Exact_ties_are_broken_by_the_seed_not_by_index()
    {
        var picks = Enumerable.Range(0, 200).Select(s => Evidence.Find([1, 1, 8, 8], [8, 8, 8, 8], (ulong)s).Corner).ToList();
        Assert.Contains(Corner.LowerRight, picks);
        Assert.Contains(Corner.LowerLeft, picks);
        Assert.DoesNotContain(Corner.UpperLeft, picks);
        Assert.Equal(picks, Enumerable.Range(0, 200).Select(s => Evidence.Find([1, 1, 8, 8], [8, 8, 8, 8], (ulong)s).Corner));
    }

    [Fact]
    public void The_fallback_threshold_is_stricter()
    {
        var hits = new[] { 4, 8, 8, 7 };
        var at01 = Evidence.Find(hits, [8, 8, 8, 8], 1, 0.01);
        var at005 = Evidence.Find(hits, [8, 8, 8, 8], 1, 0.005);
        Assert.True(at01.Tails[0] < 0.01);
        Assert.Equal(at01.Tails[0] < 0.005 ? FindingKind.Named : FindingKind.EvenField, at005.Kind);
    }
}
