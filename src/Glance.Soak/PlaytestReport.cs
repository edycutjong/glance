using System.Globalization;
using System.Text.Json;
using Glance.Core;

namespace Glance.Soak;

/// <summary>
/// `--playtest-report DIR [--day YYYY-MM-DD]`: prints one Markdown row per stored run of that day, measured from the
/// run's own files (score, finding, first hit from the replayed trace, replay gap from events.jsonl), for the human
/// to paste beside their notes in submission/playtest.md. Prints aggregates of the booth's own runs only.
/// </summary>
public static class PlaytestReport
{
    public static int Run(string dir, string? day)
    {
        if (!Directory.Exists(dir))
        {
            Console.Error.WriteLine($"playtest-report: no leaderboard directory at {dir}");
            return 2;
        }
        var date = day is null ? DateOnly.FromDateTime(DateTime.Now) : DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var clock = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeZoneInfo.Local.GetUtcOffset(date.ToDateTime(new TimeOnly(12, 0))));
        var store = new LeaderboardStore(dir, () => clock);
        var rows = Playtest.Rows(store.TodayEntries(), store.LoadTrace, ReadEvents(Path.Combine(dir, "events.jsonl")));
        var inv = CultureInfo.InvariantCulture;
        Console.WriteLine(string.Create(inv, $"# GLANCE playtest report: {date:yyyy-MM-dd}, {rows.Count} runs ({rows.Count(r => r.Bot)} bot)"));
        Console.WriteLine();
        Console.WriteLine("| # | time | callsign | score | finding | first hit (s of play) | next run after (s) | again of |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|");
        var i = 0;
        foreach (var r in rows)
        {
            i++;
            var score = r.Ranked ? r.Score.ToString(inv) : $"withheld ({r.Stamp})";
            var first = r.FirstHitMs is { } f ? (f / 1000.0).ToString("0.0", inv) : "no hit";
            var gap = r.ReplayGapSeconds is { } g ? g.ToString("0.0", inv) : "—";
            var again = r.AgainOf is null ? "" : "#" + (rows.ToList().FindIndex(x => x.Id == r.AgainOf) + 1).ToString(inv);
            Console.WriteLine(string.Create(inv, $"| {i} | {r.Ts.ToLocalTime():HH:mm:ss} | {r.Callsign}{(r.Bot ? " (bot)" : "")} | {score} | {r.Finding} | {first} | {gap} | {again} |"));
        }
        var humans = rows.Where(r => !r.Bot).ToList();
        Console.WriteLine();
        Console.WriteLine(string.Create(inv, $"cold start (first hit <= 6.0 s of play): {humans.Count(r => r.FirstHitMs is <= 6_000)} of {humans.Count} human runs"));
        Console.WriteLine(string.Create(inv, $"next run started within 30 s of the Field Map: {humans.Count(r => r.ReplayGapSeconds is <= 30)} of {humans.Count} human runs (who started it, and whether prompted, is on your sheet)"));
        Console.WriteLine(string.Create(inv, $"store recovery on open: {store.Recovery}"));
        return 0;
    }

    private static IEnumerable<(string, string, long)> ReadEvents(string path)
    {
        if (!File.Exists(path))
        {
            yield break;
        }
        foreach (var line in File.ReadLines(path))
        {
            (string, string, long)? item = null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("run_id", out var id) && root.TryGetProperty("type", out var type) &&
                    root.TryGetProperty("t_ms", out var t) && t.TryGetInt64(out var ms))
                {
                    item = (id.GetString() ?? "", type.GetString() ?? "", ms);
                }
            }
            catch (JsonException)
            {
                // torn or garbage line: skipped
            }
            if (item is { } x)
            {
                yield return x;
            }
        }
    }
}
