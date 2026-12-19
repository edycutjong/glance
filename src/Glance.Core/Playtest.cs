namespace Glance.Core;

/// <summary>One stored run as the playtest sheet records it; every number is measured from the run's own files.</summary>
public sealed record PlaytestRow(
    string Id,
    DateTimeOffset Ts,
    string Callsign,
    bool Ranked,
    string? Stamp,
    int Score,
    string Finding,
    int? FirstHitMs,
    double? ReplayGapSeconds,
    string? AgainOf,
    bool Bot);

/// <summary>
/// The measured half of the playtest protocol: cold-start comprehension (first hit on any flare, warm-ups count,
/// in ms of play) from the stored trace, and the replay gap (Field Map shown -> next run's Countdown) from
/// events.jsonl. Who the player was and whether they were prompted stay on the human's sheet.
/// </summary>
public static class Playtest
{
    /// <summary>Replays the trace click by click and returns the play time of the first click that caught a flare.</summary>
    public static int? FirstHitMs(RunTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var run = new Run(trace.Seed, trace.RefreshHz);
        var ring = RingRecorder.Expand(trace.RingRle);
        var tick = 0;
        foreach (var c in trace.ClicksMs)
        {
            while (tick < ring.Length && Run.TickTimeMs(tick) <= c)
            {
                run.RingTick(ring[tick++]);
            }
            if (run.Click(c) is ClickOutcome.Hit or ClickOutcome.WarmupHit)
            {
                return c;
            }
        }
        return null;
    }

    public static string FindingWord(LeaderboardEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return Board.GlyphOf(e) switch
        {
            GlyphKind.Named => Board.CornerWord(e),
            GlyphKind.Even => "even field",
            _ => "too few",
        };
    }

    public static IReadOnlyList<PlaytestRow> Rows(
        IReadOnlyList<LeaderboardEntry> entries,
        Func<string, RunTrace?> traces,
        IEnumerable<(string RunId, string Type, long TMs)> events)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(traces);
        ArgumentNullException.ThrowIfNull(events);
        var shown = new Dictionary<string, long>(StringComparer.Ordinal);
        var next = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (runId, type, tMs) in events)
        {
            // the first fact of each kind per run counts (a run's map is shown once; the next run starts once)
            if (type == "field_map_shown") { shown.TryAdd(runId, tMs); }
            else if (type == "next_run_started") { next.TryAdd(runId, tMs); }
        }
        return entries.Select(e =>
        {
            var trace = traces(e.Id);
            double? gap = shown.TryGetValue(e.Id, out var s) ? Board.ReplayGapSeconds(s, next.TryGetValue(e.Id, out var n) ? n : null) : null;
            return new PlaytestRow(e.Id, e.Ts, e.Callsign, e.Ranked, e.Stamp, e.Score, FindingWord(e),
                trace is null ? null : FirstHitMs(trace), gap, e.AgainOf, e.Bot);
        }).ToArray();
    }
}
