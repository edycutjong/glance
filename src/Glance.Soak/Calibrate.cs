using System.Diagnostics;
using System.Globalization;
using System.Text;
using Glance.Core;

namespace Glance.Soak;

/// <summary>
/// Measures the pre-registered P1b acceptance bars (specs: seed-data "Acceptance for P1b") on the shipped Core code:
/// N bot runs per profile, every bar printed with its measured value and PASS/FAIL. Bars are never edited to pass;
/// the only pre-registered switch is the alpha fallback (0.01 -> 0.005), which is applied and logged when triggered.
/// </summary>
internal static class Calibrate
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static int Run(int runsPerProfile, ulong baseSeed, string? outPath, string build)
    {
        var sw = Stopwatch.StartNew();
        var results = new Dictionary<BotProfile, RunResult[]>();
        foreach (var profile in Enum.GetValues<BotProfile>())
        {
            if (profile == BotProfile.NeverNotices)
            {
                continue; // measured below at two fixed ring-in levels
            }
            var n = profile == BotProfile.Perfect ? 100 : runsPerProfile;
            results[profile] = Enumerable.Range(0, n).Select(i => Play(profile, baseSeed, i)).ToArray();
        }
        var nnLow = Enumerable.Range(0, 100).Select(i => PlayNeverNotices(baseSeed, i, Constants.RingLostCut - 0.1)).ToArray();
        var nnHigh = Enumerable.Range(0, 100).Select(i => PlayNeverNotices(baseSeed, i, 0.95)).ToArray();
        var mix = Mix(baseSeed, 1000);
        var elapsed = sw.Elapsed;

        var bars = new List<(string Bar, string Measured, bool Pass)>();
        var alpha = Constants.FindingAlpha;
        var evenRows = EvenFieldRows(results, alpha);
        var fallback = evenRows.Any(r => r.Total > 0.08 || r.MaxCorner > 0.025);
        if (fallback)
        {
            alpha = Constants.FindingAlphaFallback;
            evenRows = EvenFieldRows(results, alpha);
        }

        // 1. perfect + never-notices
        var perfect = results[BotProfile.Perfect];
        bars.Add(("`perfect` scores 1000 on 100 different seeds", $"{perfect.Count(r => r.Score == 1000)} of {perfect.Length}", perfect.All(r => r.Score == 1000)));
        bars.Add(($"`never-notices`, ring-in {Constants.RingLostCut - 0.1:0.00} (0.1 below the cut {Constants.RingLostCut:0.00}), stamped RING LOST", $"{nnLow.Count(r => r.Stamp == Stamp.RingLost)} of {nnLow.Length}", nnLow.All(r => r.Stamp == Stamp.RingLost)));
        bars.Add(("`never-notices`, ring-in 0.95, \"Too few flares noticed\" in 100%", $"{nnHigh.Count(r => r.Finding.Kind == FindingKind.TooFew)} of {nnHigh.Length}", nnHigh.All(r => r.Finding.Kind == FindingKind.TooFew)));

        // 2. noisy
        bars.Add(RankedBar(results, BotProfile.Noisy, 0.90, ranked: true));

        // 3. even field
        foreach (var r in evenRows)
        {
            bars.Add(($"`{r.Profile.Slug()}`: a corner named in <= 8% of runs", Pct(r.Total), r.Total <= 0.08));
            bars.Add(($"`{r.Profile.Slug()}`: each single corner <= 2.5%", $"max {Pct(r.MaxCorner)} ({string.Join(" · ", r.PerCorner.Select(Pct))})", r.MaxCorner <= 0.025));
        }
        var pooled = new int[4];
        foreach (var p in BotProfiles.EvenField)
        {
            foreach (var res in results[p])
            {
                var f = Refind(res, alpha);
                if (f.Kind == FindingKind.Named)
                {
                    pooled[(int)f.Corner!.Value]++;
                }
            }
        }
        var ratio = pooled.Min() == 0 ? double.PositiveInfinity : (double)pooled.Max() / pooled.Min();
        bars.Add(("even-field profiles pooled: no corner named more than 2x as often as another", $"named per corner (LR · LL · UL · UR) {string.Join(" · ", pooled)}; max/min {ratio.ToString("0.00", Inv)}", ratio <= 2.0));

        // 4. blind corners
        bars.AddRange(BlindBars(results, BotProfile.BlindLowerRight, Corner.LowerRight, alpha));
        bars.AddRange(BlindBars(results, BotProfile.BlindUpperLeft, Corner.UpperLeft, alpha));

        // 5. ranked / unranked
        bars.Add(RankedBar(results, BotProfile.Clicker, 0.95, ranked: false));
        bars.Add(RankedBar(results, BotProfile.RhythmClicker, 0.95, ranked: false));
        bars.Add(RankedBar(results, BotProfile.DoubleClicker, 0.95, ranked: true));
        bars.Add(RankedBar(results, BotProfile.Hesitant, 0.95, ranked: true));
        bars.Add(RankedBar(results, BotProfile.Median, 0.95, ranked: true));

        // 6. spread and numerals
        var mixScores = mix.Where(r => r.Ranked).Select(r => (double)r.Score).Order().ToArray();
        var p10 = Percentile(mixScores, 0.10);
        var p90 = Percentile(mixScores, 0.90);
        var medianScores = results[BotProfile.Median].Where(r => r.Ranked).Select(r => (double)r.Score).Order().ToArray();
        var withinMedian = Percentile(medianScores, 0.9) - Percentile(medianScores, 0.1);
        bars.Add(("the 1,000-run soak mix (ranked runs) spans >= 150 points between p10 and p90", string.Create(Inv, $"p10 {p10:0} · p90 {p90:0} · spread {p90 - p10:0} (n = {mixScores.Length} ranked of {mix.Count} recorded); for scale, one `median` profile alone spreads {withinMedian:0}"), p90 - p10 >= 150));
        var spots = results[BotProfile.Median].Select(r => (double)r.SpotsWithNumeral).Order().ToArray();
        var spotsMedian = Percentile(spots, 0.5);
        bars.Add(("`median`: at least 14 of 28 spots carry a numeral in a median run", $"median run {spotsMedian:0} of 28 (p10 {Percentile(spots, 0.1):0}, p90 {Percentile(spots, 0.9):0})", spotsMedian >= 14));

        var md = Report(bars, results, evenRows, alpha, fallback, runsPerProfile, baseSeed, elapsed, build, mix);
        if (outPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, md);
        }
        Console.Write(md);
        var failed = bars.Count(b => !b.Pass);
        Console.WriteLine(string.Create(Inv, $"CALIBRATION {(failed == 0 ? "PASS" : "FAIL")} bars={bars.Count} failed={failed} alpha={alpha} runs={runsPerProfile} wall_s={elapsed.TotalSeconds:0.0}"));
        return failed == 0 ? 0 : 1;
    }

    internal static ulong RunSeed(ulong baseSeed, int stream, int i)
    {
        var s = baseSeed + ((ulong)stream * 1_000_003UL) + (ulong)i;
        return SeededRandom.SplitMix64(ref s);
    }

    private static RunResult Play(BotProfile profile, ulong baseSeed, int i) =>
        new BotPlayer(profile, RunSeed(baseSeed, 100 + (int)profile, i)).Play(RunSeed(baseSeed, (int)profile, i));

    private static RunResult PlayNeverNotices(ulong baseSeed, int i, double ringIn) =>
        new BotPlayer(BotProfile.NeverNotices, RunSeed(baseSeed, 200, i), ringIn).Play(RunSeed(baseSeed, 201, i));

    /// <summary>The soak mix (soak.md): walk-away runs are aborted by the session and not recorded.</summary>
    private static List<RunResult> Mix(ulong baseSeed, int n)
    {
        var pick = new SeededRandom(baseSeed ^ 0x51_0A_4B_1CUL);
        var list = new List<RunResult>();
        for (var i = 0; i < n; i++)
        {
            var u = pick.NextDouble();
            var profile = u switch
            {
                < 0.50 => BotProfile.Median,
                < 0.70 => BotProfile.Novice,
                < 0.80 => BotProfile.Strong,
                < 0.85 => i % 2 == 0 ? BotProfile.BlindLowerRight : BotProfile.BlindUpperLeft,
                < 0.88 => BotProfile.Clicker,
                < 0.90 => BotProfile.RhythmClicker,
                < 0.95 => BotProfile.WalkAway,
                < 0.975 => BotProfile.Hesitant,
                _ => BotProfile.Noisy,
            };
            if (profile == BotProfile.WalkAway)
            {
                continue;
            }
            list.Add(new BotPlayer(profile, RunSeed(baseSeed, 300, i)).Play(RunSeed(baseSeed, 301, i)));
        }
        return list;
    }

    private static Finding Refind(RunResult r, double alpha) =>
        alpha == r.Finding.Alpha
            ? r.Finding
            : Evidence.Find(r.Finding.Corners.Select(c => c.Hits).ToArray(), r.Finding.Corners.Select(c => c.Shown).ToArray(), r.Seed, alpha);

    private sealed record EvenRow(BotProfile Profile, double Total, double MaxCorner, double[] PerCorner);

    private static List<EvenRow> EvenFieldRows(Dictionary<BotProfile, RunResult[]> results, double alpha)
    {
        var rows = new List<EvenRow>();
        foreach (var p in BotProfiles.EvenField)
        {
            var runs = results[p];
            var per = new double[4];
            var named = 0;
            foreach (var r in runs)
            {
                var f = Refind(r, alpha);
                if (f.Kind == FindingKind.Named)
                {
                    named++;
                    per[(int)f.Corner!.Value]++;
                }
            }
            for (var q = 0; q < 4; q++)
            {
                per[q] /= runs.Length;
            }
            rows.Add(new EvenRow(p, (double)named / runs.Length, per.Max(), per));
        }
        return rows;
    }

    private static IEnumerable<(string, string, bool)> BlindBars(Dictionary<BotProfile, RunResult[]> results, BotProfile profile, Corner corner, double alpha)
    {
        var runs = results[profile];
        var right = 0;
        var wrong = 0;
        foreach (var r in runs)
        {
            var f = Refind(r, alpha);
            if (f.Kind == FindingKind.Named)
            {
                if (f.Corner == corner)
                {
                    right++;
                }
                else
                {
                    wrong++;
                }
            }
        }
        var pr = (double)right / runs.Length;
        var pw = (double)wrong / runs.Length;
        yield return ($"`{profile.Slug()}` names {Geometry.CornerName(corner)} in >= 60%", Pct(pr), pr >= 0.60);
        yield return ($"`{profile.Slug()}` names a wrong corner in <= 3%", Pct(pw), pw <= 0.03);
    }

    private static (string, string, bool) RankedBar(Dictionary<BotProfile, RunResult[]> results, BotProfile profile, double bar, bool ranked)
    {
        var runs = results[profile];
        var k = runs.Count(r => r.Ranked == ranked);
        var rate = (double)k / runs.Length;
        var word = ranked ? "ranked" : "unranked, score withheld,";
        var stamps = string.Join(", ", runs.GroupBy(r => r.Stamp).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));
        return ($"`{profile.Slug()}`: {word} in >= {bar * 100:0}%", $"{Pct(rate)} ({stamps})", rate >= bar);
    }

    private static string Pct(double v) => (v * 100).ToString("0.00", Inv) + "%";

    private static double Percentile(double[] sorted, double q)
    {
        if (sorted.Length == 0)
        {
            return double.NaN;
        }
        var pos = q * (sorted.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * (pos - lo));
    }

    private static string Report(
        List<(string Bar, string Measured, bool Pass)> bars,
        Dictionary<BotProfile, RunResult[]> results,
        List<EvenRow> evenRows,
        double alpha,
        bool fallback,
        int runs,
        ulong baseSeed,
        TimeSpan elapsed,
        string build,
        List<RunResult> mix)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Finding calibration — P1b acceptance bars on the shipped Core code");
        sb.AppendLine();
        sb.AppendLine(string.Create(Inv, $"Generated by `dotnet run --project src/Glance.Soak -c Release -- --calibrate {runs} --seed {baseSeed}` (build `{build}`). "));
        sb.AppendLine(string.Create(Inv, $"{runs:N0} bot runs per profile (`perfect`: 100; `never-notices`: 100 per ring-in level), schedule seeds and bot seeds derived from base seed {baseSeed} by SplitMix64; wall time {elapsed.TotalSeconds:0.0} s on the build machine."));
        sb.AppendLine();
        sb.AppendLine("Bots are a stress model (logistic detection over flare duration and eccentricity, log-normal reaction time; `specs` bot model, code in `src/Glance.Core/Bots.cs`), never a claim about human perception. These bars were written before any code ran; none was edited to pass.");
        sb.AppendLine();
        sb.AppendLine(string.Create(Inv, $"**Finding threshold in use: p < {alpha}.** ") + (fallback
            ? "The pre-registered fallback FIRED: at p < 0.01 an even-field profile exceeded 8% total or 2.5% for one corner, so the threshold switched to p < 0.005 and every bar below is measured at 0.005."
            : "The pre-registered fallback (p < 0.005) was not needed: every even-field profile stayed within 8% total and 2.5% per corner at p < 0.01."));
        sb.AppendLine();
        var passed = bars.Count(b => b.Pass);
        sb.AppendLine(string.Create(Inv, $"## Bars: {passed} of {bars.Count} PASS"));
        sb.AppendLine();
        sb.AppendLine("| Bar (pre-registered) | Measured | Result |");
        sb.AppendLine("|---|---|---|");
        foreach (var (bar, measured, pass) in bars)
        {
            sb.AppendLine(Inv, $"| {bar} | {measured} | {(pass ? "PASS" : "**FAIL**")} |");
        }
        sb.AppendLine();
        var pooledRuns = evenRows.Count * runs;
        var pooledNamed = evenRows.Sum(r => r.Total * runs);
        var worst = evenRows.OrderByDescending(r => r.Total).First();
        sb.AppendLine(string.Create(Inv, $"**finding.false_rate** (pooled over the {evenRows.Count} even-field profiles, {pooledRuns:N0} runs): {Pct(pooledNamed / pooledRuns)}; worst single profile `{worst.Profile.Slug()}` {Pct(worst.Total)}."));
        sb.AppendLine();
        sb.AppendLine("## Per-profile summary");
        sb.AppendLine();
        sb.AppendLine("| Profile | Runs | Ranked | Score p10 · p50 · p90 (ranked) | Edge speed p50 (ms) | Caught p50 (of 36) | Named / even / too few | Named per corner LR · LL · UL · UR (max/min) | FA p50 |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var (p, rs) in results)
        {
            var ranked = rs.Where(r => r.Ranked).Select(r => (double)r.Score).Order().ToArray();
            var edge = rs.Select(r => (double)r.EdgeSpeedMs).Order().ToArray();
            var caught = rs.Select(r => (double)r.FlaresCaught).Order().ToArray();
            var fa = rs.Select(r => (double)r.FalseAlarms).Order().ToArray();
            var findings = rs.Select(r => Refind(r, alpha)).ToArray();
            var named = findings.Count(f => f.Kind == FindingKind.Named);
            var perCorner = new int[4];
            foreach (var f in findings.Where(f => f.Kind == FindingKind.Named))
            {
                perCorner[(int)f.Corner!.Value]++;
            }
            var cornerCol = string.Join(" · ", perCorner) + (named == 0 ? "" : perCorner.Min() == 0 ? " (∞)" : string.Create(Inv, $" ({(double)perCorner.Max() / perCorner.Min():0.00})"));
            var even = findings.Count(f => f.Kind == FindingKind.EvenField);
            var few = rs.Count(r => r.Finding.Kind == FindingKind.TooFew);
            var scoreCol = ranked.Length == 0 ? "— (none ranked)" : $"{Percentile(ranked, .1):0} · {Percentile(ranked, .5):0} · {Percentile(ranked, .9):0}";
            sb.AppendLine(string.Create(Inv,
                $"| `{p.Slug()}` | {rs.Length:N0} | {Pct((double)rs.Count(r => r.Ranked) / rs.Length)} | {scoreCol} | {Percentile(edge, .5):0} | {Percentile(caught, .5):0} | {named} / {even} / {few} | {cornerCol} | {Percentile(fa, .5):0} |"));
        }
        sb.AppendLine();
        sb.AppendLine(string.Create(Inv, $"Soak mix (soak.md proportions, 1,000 draws, walk-away runs aborted and not recorded): {mix.Count} recorded, {mix.Count(r => r.Ranked)} ranked."));
        sb.AppendLine();
        sb.AppendLine("Interpretations stated, not tuned: \"no corner named more than 2x as often as another\" is measured on the eight even-field profiles pooled (the per-profile rows above show each corner as well); \"at least 14 of 28 spots in a median run\" is the median, over `median`-profile runs, of the number of spots that carry a numeral; the p10-p90 spread is over the ranked runs of the 1,000-draw soak mix. Per-profile corner ratios on even-field profiles are small-count noise (tens of named runs out of thousands) and are shown for transparency, not as a bar.");
        return sb.ToString();
    }
}
