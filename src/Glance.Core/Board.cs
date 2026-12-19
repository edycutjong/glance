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
