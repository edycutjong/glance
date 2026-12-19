using System.Globalization;
using System.Text;

namespace Glance.Core;

/// <summary>What the corner glyph on a leaderboard row shows (ui.md "Leaderboard").</summary>
public enum GlyphKind
{
    /// <summary>The evidence rule named a least-noticed corner: that wedge is drawn in red ink.</summary>
    Named,
    /// <summary>Enough flares caught and no corner stood out: four neutral wedges and the word "even".</summary>
    Even,
    /// <summary>Fewer than 12 of 32 polar flares caught: no comparison, a dash.</summary>
    TooFew,
}

/// <summary>One leaderboard row as the second screen draws it. Pure data, no engine types.</summary>
public sealed record BoardRow(
    string Id,
    string RankLabel,
    int Rank,
    string Callsign,
    int Score,
    int EdgeMs,
    GlyphKind Glyph,
    Corner? Corner,
    string CornerWord);

/// <summary>
/// The whole room's day, pooled: how many runs named each corner as least-noticed, and the pooled catch rate per corner
/// (caught / shown over every run today). <see cref="Top"/> is set only when one corner was named strictly most often.
/// </summary>
public sealed record RoomTally(int Runs, int NamedRuns, IReadOnlyList<int> NamedPerCorner, IReadOnlyList<int> Caught, IReadOnlyList<int> Shown, Corner? Top)
{
    public int TopCount => Top is { } c ? NamedPerCorner[(int)c] : 0;

    /// <summary>Pooled catch rate per corner (null where no flare was shown).</summary>
    public IReadOnlyList<double?> CatchRate => [.. Enumerable.Range(0, 4).Select(q => Shown[q] > 0 ? Caught[q] / (double)Shown[q] : (double?)null)];

    /// <summary>Pooled catch rate over the three other corners.</summary>
    public double? RateElsewhere(Corner c)
    {
        var caught = Enumerable.Range(0, 4).Where(q => q != (int)c).Sum(q => Caught[q]);
        var shown = Enumerable.Range(0, 4).Where(q => q != (int)c).Sum(q => Shown[q]);
        return shown > 0 ? caught / (double)shown : null;
    }
}

/// <summary>Pure helpers that turn stored entries into what monitor 2 shows and what the operator exports.</summary>
public static class Board
{
    public static GlyphKind GlyphOf(LeaderboardEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Corner is >= 0 and <= 3)
        {
            return GlyphKind.Named;
        }
        var polarCaught = e.CornerCounts.Sum(c => c[0]);
        return polarCaught < Constants.FindingMinPolarCaught ? GlyphKind.TooFew : GlyphKind.Even;
    }

    public static string CornerWord(LeaderboardEntry e) => GlyphOf(e) switch
    {
        GlyphKind.Named => Geometry.CornerName((Corner)e.Corner!.Value),
        GlyphKind.Even => "even",
        _ => "—",
    };

    /// <summary>Pools every run of the day into the room's least-noticed corner (no new evidence rule: it only counts each
    /// run's own finding, and sums the per-corner caught/shown counts already stored with it).</summary>
    public static RoomTally Room(IEnumerable<LeaderboardEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var named = new int[4];
        var caught = new int[4];
        var shown = new int[4];
        var runs = 0;
        foreach (var e in entries)
        {
            runs++;
            if (GlyphOf(e) == GlyphKind.Named)
            {
                named[e.Corner!.Value]++;
            }
            for (var q = 0; q < 4; q++)
            {
                caught[q] += e.CornerCounts[q][0];
                shown[q] += e.CornerCounts[q][1];
            }
        }
        var max = named.Max();
        Corner? top = max > 0 && named.Count(n => n == max) == 1 ? (Corner)Array.IndexOf(named, max) : null;
        return new RoomTally(runs, named.Sum(), named, caught, shown, top);
    }

    /// <summary>Competition ranks: a shared rank reads "=4" on every tied row.</summary>
    public static string RankLabel(int rank, bool shared) =>
        (shared ? "=" : "") + rank.ToString(CultureInfo.InvariantCulture);

    public static IReadOnlyList<BoardRow> Rows(IEnumerable<RankedLeaderboardEntry> ranked)
    {
        ArgumentNullException.ThrowIfNull(ranked);
        return ranked.Select(r => new BoardRow(
            r.Entry.Id, RankLabel(r.Rank, r.Shared), r.Rank, r.Entry.Callsign, r.Entry.Score, r.Entry.EdgeMs,
            GlyphOf(r.Entry), r.Entry.Corner is { } c and >= 0 and <= 3 ? (Corner)c : null, CornerWord(r.Entry))).ToArray();
    }

    public const string CsvHeader =
        "rank,callsign,score,edge_ms,corner,ranked,stamp,false_alarms,ring_losses,det,fix,rt_ms_median,flares_caught,flares_shown,time,id,bot";

    /// <summary>
    /// Today's runs as CSV for the operator (F4). Every run is listed in write order; rank is blank for runs
    /// that are not ranked (stamped). Callsigns are fixed word pairs, so no field needs quoting, but any
    /// comma or quote is escaped anyway.
    /// </summary>
    public static string Csv(IReadOnlyList<LeaderboardEntry> entries, IEnumerable<RankedLeaderboardEntry> ranked)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(ranked);
        var ranks = ranked.ToDictionary(r => r.Entry.Id, r => RankLabel(r.Rank, r.Shared), StringComparer.Ordinal);
        var sb = new StringBuilder(CsvHeader).Append('\n');
        foreach (var e in entries)
        {
            var fields = new[]
            {
                ranks.TryGetValue(e.Id, out var rank) ? rank : "",
                e.Callsign,
                e.Ranked ? e.Score.ToString(CultureInfo.InvariantCulture) : "",
                e.Ranked ? e.EdgeMs.ToString(CultureInfo.InvariantCulture) : "",
                CornerWord(e),
                e.Ranked ? "true" : "false",
                e.Stamp ?? "",
                e.FalseAlarms.ToString(CultureInfo.InvariantCulture),
                e.RingLosses.ToString(CultureInfo.InvariantCulture),
                e.Det.ToString("0.####", CultureInfo.InvariantCulture),
                e.Fix.ToString("0.####", CultureInfo.InvariantCulture),
                e.MedianReactionMs.ToString(CultureInfo.InvariantCulture),
                e.Hits.Sum().ToString(CultureInfo.InvariantCulture),
                e.Shown.Sum().ToString(CultureInfo.InvariantCulture),
                e.Ts.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                e.Id,
                e.Bot ? "true" : "false",
            };
            sb.Append(string.Join(',', fields.Select(Escape))).Append('\n');
        }
        return sb.ToString();
    }

    private static string Escape(string field) =>
        field.AsSpan().IndexOfAny(",\"\n\r") >= 0 ? "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : field;

    /// <summary>
    /// The replay gap the playtest protocol records: seconds from a run's Field Map appearing to the next run
    /// entering Countdown, joined on one run id from events.jsonl. Null when no next run followed.
    /// </summary>
    public static double? ReplayGapSeconds(long fieldMapShownMs, long? nextRunStartedMs) =>
        nextRunStartedMs is { } next && next >= fieldMapShownMs ? (next - fieldMapShownMs) / 1000.0 : null;
}
