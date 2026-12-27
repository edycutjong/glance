namespace Glance.Core;

public enum Stamp
{
    None,
    /// <summary>FA >= 5 (echoes excluded, throttled clicks included): score withheld, not ranked.</summary>
    Unreliable,
    /// <summary>Ring-in fraction below the RING LOST cut: score withheld, not ranked.</summary>
    RingLost,
}

public enum FindingKind
{
    /// <summary>Fewer than 12 of the 32 polar flares caught: no comparison is made.</summary>
    TooFew,
    /// <summary>No corner passed the evidence rule.</summary>
    EvenField,
    /// <summary>One corner passed the evidence rule (>= 2 misses there and a binomial tail below alpha).</summary>
    Named,
}

public sealed record CornerCount(int Hits, int Shown);

public sealed record Finding(FindingKind Kind, Corner? Corner, IReadOnlyList<CornerCount> Corners, IReadOnlyList<double> Tails, double Alpha)
{
    public int PolarCaught => Corners.Sum(c => c.Hits);

    /// <summary>The one counted sentence of the Field Map (always "this run", n always shown).</summary>
    public string Sentence()
    {
        switch (Kind)
        {
            case FindingKind.TooFew:
                return "Too few flares noticed to compare corners";
            case FindingKind.EvenField:
                var lo = Corners.Min(c => c.Hits);
                var hi = Corners.Max(c => c.Hits);
                var span = lo == hi ? lo.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{lo} to {hi}");
                return $"Even field this run: no corner stood out (every corner caught {span} of 8 flares)";
            default:
                var q = (int)Corner!.Value;
                var here = Corners[q];
                var restHits = PolarCaught - here.Hits;
                var restShown = Corners.Sum(c => c.Shown) - here.Shown;
                return $"This run, {Geometry.CornerName(Corner.Value)} was your least-noticed corner: "
                    + $"{here.Hits} of {here.Shown} flares there, {restHits} of {restShown} elsewhere";
        }
    }
}

/// <summary>Everything the Field Map, the leaderboard row and the trace need from one finished run.</summary>
public sealed record RunResult(
    ulong Seed,
    double RefreshHz,
    int Score,
    double Det,
    double Fix,
    int FalseAlarms,
    int CatchFalseAlarms,
    int RingLosses,
    int EdgeSpeedMs,
    Stamp Stamp,
    IReadOnlyList<double?> BestMs,
    IReadOnlyList<int> Hits,
    IReadOnlyList<int> Shown,
    Finding Finding,
    CornerCount Minimap,
    int MedianReactionMs,
    int FlaresCaught,
    IReadOnlyList<double> PresentedMs,
    IReadOnlyList<bool> FlareHits,
    RunTrace Trace,
    IReadOnlyList<CornerCount> Eccentricity)
{
    public bool Ranked => Stamp == Stamp.None;

    private static readonly string[] RingNames = ["inner", "middle", "outer"];

    /// <summary>Descriptive read-out by distance from the centre: "inner 11 of 12 · middle 9 of 11 · outer 6 of 9".</summary>
    public string EccentricityLine() => string.Join(" · ", RingNames
        .Select((name, i) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{name} {Eccentricity[i].Hits} of {Eccentricity[i].Shown}")));

    /// <summary>Spots with a numeral (caught at least once).</summary>
    public int SpotsWithNumeral => BestMs.Count(b => b.HasValue);
}

/// <summary>Scoring (specs: seed-data "Scoring"): Det from the hit sequence, Fix from ring time, false-alarm penalty, stamps, edge speed, field map, finding.</summary>
public static class Scorer
{
    /// <summary>S(D) = 40 (0.05 + 0.95 ln(450/D) / ln(450/D_min)), clamped to [2, 40].</summary>
    public static double S(double presentedMs, double minMs)
    {
        var v = 40 * (0.05 + (0.95 * Math.Log(Constants.MaxDurationMs / presentedMs) / Math.Log(Constants.MaxDurationMs / minMs)));
        return Math.Clamp(v, 2, 40);
    }

    public static int Combine(double det, double fix, int falseAlarms) =>
        Math.Clamp(
            (int)Math.Round(1000 * ((Constants.DetWeight * det) + (Constants.FixWeight * fix)), MidpointRounding.AwayFromZero)
                - (Constants.FalseAlarmPenalty * Math.Min(falseAlarms, Constants.FalseAlarmPenaltyCap)),
            0,
            1000);

    public static Stamp StampFor(int falseAlarms, double fix, double ringLostCut = Constants.RingLostCut) =>
        falseAlarms >= Constants.UnreliableFalseAlarms ? Stamp.Unreliable
        : fix < ringLostCut ? Stamp.RingLost
        : Stamp.None;

    public static RunResult Score(Run run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var flares = run.Flares;
        var minMs = run.Staircase.MinMs;

        var perfect = Staircase.PerfectSequence(run.RefreshHz);
        var perfectSum = perfect.Sum(d => S(d, minMs));
        var caughtSum = flares.Where(f => f.Hit).Sum(f => S(f.PresentedMs, minMs));
        var det = caughtSum / perfectSum;
        var fix = run.RingTicks == 0 ? 0 : (double)run.RingInTicks / run.RingTicks;
        var score = Combine(det, fix, run.FalseAlarms);

        var logSum = 0.0;
        var n = 0;
        foreach (var f in flares.Where(f => f.Slot.FlareIndex >= Constants.EdgeSpeedFirstFlare - 1))
        {
            logSum += Math.Log(f.PresentedMs);
            n++;
        }
        var edge = (int)Math.Round(Math.Exp(logSum / n), MidpointRounding.AwayFromZero);

        var best = new double?[Constants.Locations];
        var hits = new int[Constants.Locations];
        var shown = new int[Constants.Locations];
        foreach (var f in flares)
        {
            var loc = f.Slot.Location;
            shown[loc]++;
            if (f.Hit)
            {
                hits[loc]++;
                best[loc] = best[loc] is { } b ? Math.Min(b, f.PresentedMs) : f.PresentedMs;
            }
        }

        var cornerHits = new int[4];
        var cornerShown = new int[4];
        var mmHits = 0;
        var mmShown = 0;
        foreach (var f in flares)
        {
            if (Geometry.CornerOf(f.Slot.Location) is { } c)
            {
                cornerShown[(int)c]++;
                if (f.Hit)
                {
                    cornerHits[(int)c]++;
                }
            }
            else
            {
                mmShown++;
                if (f.Hit)
                {
                    mmHits++;
                }
            }
        }
        var finding = Evidence.Find(cornerHits, cornerShown, run.Seed);
        var ringHits = new int[3];
        var ringShown = new int[3];
        foreach (var f in flares.Where(f => !Geometry.IsMinimap(f.Slot.Location)))
        {
            var e = Geometry.EccentricityRing(f.Slot.Location);
            ringShown[e]++;
            if (f.Hit)
            {
                ringHits[e]++;
            }
        }

        var rts = flares.Where(f => f.Hit).Select(f => f.ReactionMs).Order().ToArray();
        var medianRt = rts.Length == 0 ? 0 : rts.Length % 2 == 1 ? rts[rts.Length / 2] : (rts[(rts.Length / 2) - 1] + rts[rts.Length / 2]) / 2;

        return new RunResult(
            run.Seed,
            run.RefreshHz,
            score,
            det,
            fix,
            run.FalseAlarms,
            run.CatchFalseAlarms,
            run.RingLosses,
            edge,
            StampFor(run.FalseAlarms, fix),
            best,
            hits,
            shown,
            finding,
            new CornerCount(mmHits, mmShown),
            medianRt,
            flares.Count(f => f.Hit),
            flares.Select(f => f.PresentedMs).ToArray(),
            flares.Select(f => f.Hit).ToArray(),
            run.Trace(),
            Enumerable.Range(0, 3).Select(e => new CornerCount(ringHits[e], ringShown[e])).ToArray());
    }
}

/// <summary>
/// The evidence rule for naming a corner (specs: seed-data "The finding"): a one-sided binomial screen per corner
/// against the rest of the field's rate p_r = (h_rest + 1) / (n_rest + 2); named only with >= 2 misses there and a
/// tail below alpha; below 12 of 32 polar flares caught, no comparison at all.
/// </summary>
public static class Evidence
{
    public static Finding Find(IReadOnlyList<int> cornerHits, IReadOnlyList<int> cornerShown, ulong seed, double alpha = Constants.FindingAlpha)
    {
        ArgumentNullException.ThrowIfNull(cornerHits);
        ArgumentNullException.ThrowIfNull(cornerShown);
        var counts = Enumerable.Range(0, 4).Select(q => new CornerCount(cornerHits[q], cornerShown[q])).ToArray();
        var totalHits = cornerHits.Sum();
        var totalShown = cornerShown.Sum();
        var tails = new double[4];
        for (var q = 0; q < 4; q++)
        {
            var hRest = totalHits - cornerHits[q];
            var nRest = totalShown - cornerShown[q];
            var pr = (hRest + 1.0) / (nRest + 2.0);
            tails[q] = BinomialCdf(cornerHits[q], cornerShown[q], pr);
        }
        if (totalHits < Constants.FindingMinPolarCaught)
        {
            return new Finding(FindingKind.TooFew, null, counts, tails, alpha);
        }
        var candidates = Enumerable.Range(0, 4)
            .Where(q => cornerShown[q] - cornerHits[q] >= Constants.FindingMinMisses && tails[q] < alpha)
            .ToList();
        if (candidates.Count == 0)
        {
            return new Finding(FindingKind.EvenField, null, counts, tails, alpha);
        }
        var min = candidates.Min(q => tails[q]);
        var tied = candidates.Where(q => tails[q] == min).ToList();
        var pick = tied.Count == 1 ? tied[0] : tied[Schedule.TieBreaker(seed).NextInt(tied.Count)];
        return new Finding(FindingKind.Named, (Corner)pick, counts, tails, alpha);
    }

    /// <summary>P(X &lt;= k) for X ~ Binomial(n, p).</summary>
    public static double BinomialCdf(int k, int n, double p)
    {
        if (k < 0)
        {
            return 0;
        }
        if (k >= n)
        {
            return 1;
        }
        var sum = 0.0;
        for (var i = 0; i <= k; i++)
        {
            sum += Math.Exp(LogChoose(n, i) + (i * Math.Log(p)) + ((n - i) * Math.Log(1 - p)));
        }
        return Math.Min(1, sum);
    }

    private static double LogChoose(int n, int k)
    {
        var r = 0.0;
        for (var i = 1; i <= k; i++)
        {
            r += Math.Log(n - k + i) - Math.Log(i);
        }
        return r;
    }
}
