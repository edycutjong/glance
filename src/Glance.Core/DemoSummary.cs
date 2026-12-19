using System.Globalization;
using System.Text.Json.Serialization;

namespace Glance.Core;

/// <summary>A compact, stable summary of a run for bench/demo-run.json and the headless game's printout.</summary>
public sealed record DemoSummary(
    [property: JsonPropertyName("note")] string Note,
    [property: JsonPropertyName("seed")] ulong Seed,
    [property: JsonPropertyName("bot")] string Bot,
    [property: JsonPropertyName("refresh_hz")] double RefreshHz,
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("stamp")] string Stamp,
    [property: JsonPropertyName("det")] double Det,
    [property: JsonPropertyName("fix")] double Fix,
    [property: JsonPropertyName("fa")] int FalseAlarms,
    [property: JsonPropertyName("ring_losses")] int RingLosses,
    [property: JsonPropertyName("edge_ms")] int EdgeMs,
    [property: JsonPropertyName("caught")] int Caught,
    [property: JsonPropertyName("finding")] string Finding,
    [property: JsonPropertyName("corner_counts")] int[][] CornerCounts,
    [property: JsonPropertyName("minimap")] int[] Minimap,
    [property: JsonPropertyName("dbest_ms")] int?[] BestMs)
{
    public static DemoSummary From(RunResult r, BotProfile profile)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new DemoSummary(
            "bot run, a stress model, not a human; captioned \"bot run (seed N)\" wherever shown",
            r.Seed,
            profile.Slug(),
            r.RefreshHz,
            r.Score,
            r.Stamp.ToString(),
            Math.Round(r.Det, 4),
            Math.Round(r.Fix, 4),
            r.FalseAlarms,
            r.RingLosses,
            r.EdgeSpeedMs,
            r.FlaresCaught,
            r.Finding.Sentence(),
            r.Finding.Corners.Select(c => new[] { c.Hits, c.Shown }).ToArray(),
            [r.Minimap.Hits, r.Minimap.Shown],
            r.BestMs.Select(b => b is { } v ? (int?)Math.Round(v) : null).ToArray());
    }

    /// <summary>One grep-able line: what the headless game prints at the end of a run.</summary>
    public static string Line(RunResult r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return string.Create(CultureInfo.InvariantCulture,
            $"RUN seed={r.Seed} score={r.Score} stamp={r.Stamp} det={r.Det:0.0000} fix={r.Fix:0.0000} fa={r.FalseAlarms} ring_losses={r.RingLosses} edge_ms={r.EdgeSpeedMs} caught={r.FlaresCaught}/36 finding=\"{r.Finding.Sentence()}\" minimap={r.Minimap.Hits}/{r.Minimap.Shown}");
    }
}
