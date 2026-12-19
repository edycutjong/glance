using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glance.Core;

/// <summary>Version 1 persisted summary of a finished run.</summary>
public sealed record LeaderboardEntry(
    [property: JsonPropertyName("v"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int Version,
    [property: JsonPropertyName("id"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string Id,
    [property: JsonPropertyName("ts"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset Ts,
    [property: JsonPropertyName("callsign"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string Callsign,
    [property: JsonPropertyName("seed"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] ulong Seed,
    [property: JsonPropertyName("score"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int Score,
    [property: JsonPropertyName("det"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] double Det,
    [property: JsonPropertyName("fix"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] double Fix,
    [property: JsonPropertyName("fa"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int FalseAlarms,
    [property: JsonPropertyName("catch_fa"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int CatchFalseAlarms,
    [property: JsonPropertyName("ring_losses"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int RingLosses,
    [property: JsonPropertyName("edge_ms"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int EdgeMs,
    [property: JsonPropertyName("refresh_hz"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] double RefreshHz,
    [property: JsonPropertyName("ranked"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool Ranked,
    [property: JsonPropertyName("stamp"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Stamp,
    [property: JsonPropertyName("dbest_ms"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int?[] BestMs,
    [property: JsonPropertyName("hits"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int[] Hits,
    [property: JsonPropertyName("shown"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int[] Shown,
    [property: JsonPropertyName("corner"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Corner,
    [property: JsonPropertyName("corner_counts"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int[][] CornerCounts,
    [property: JsonPropertyName("minimap"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int[] Minimap,
    [property: JsonPropertyName("rt_ms_median"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] int MedianReactionMs,
    [property: JsonPropertyName("again_of"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? AgainOf,
    [property: JsonPropertyName("build"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] string Build,
    [property: JsonPropertyName("bot"), JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool Bot) : IJsonOnDeserialized
{
    public static LeaderboardEntry From(RunResult r, string id, DateTimeOffset ts, string callsign, string? againOf, string build, bool bot)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!IsValidId(id)) { throw new ArgumentException("Invalid run id.", nameof(id)); }
        ArgumentException.ThrowIfNullOrWhiteSpace(callsign);
        if (againOf is not null && !IsValidId(againOf)) { throw new ArgumentException("Invalid previous run id.", nameof(againOf)); }
        ArgumentException.ThrowIfNullOrWhiteSpace(build);

        return new LeaderboardEntry(
            1, id, ts, callsign, r.Seed, r.Score, Math.Round(r.Det, 4), Math.Round(r.Fix, 4),
            r.FalseAlarms, r.CatchFalseAlarms, r.RingLosses, r.EdgeSpeedMs, r.RefreshHz, r.Ranked,
            r.Stamp switch
            {
                Glance.Core.Stamp.None => null,
                Glance.Core.Stamp.Unreliable => "UNRELIABLE",
                Glance.Core.Stamp.RingLost => "RING_LOST",
                _ => throw new ArgumentOutOfRangeException(nameof(r), "Unknown stamp."),
            },
            r.BestMs.Select(b => b is { } v ? (int?)Math.Round(v) : null).ToArray(),
            r.Hits.ToArray(), r.Shown.ToArray(),
            r.Finding.Kind == FindingKind.Named ? (int?)r.Finding.Corner : null,
            r.Finding.Corners.Select(c => new[] { c.Hits, c.Shown }).ToArray(),
            [r.Minimap.Hits, r.Minimap.Shown], r.MedianReactionMs, againOf, build, bot);
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Version != 1 || !IsValidId(Id) || string.IsNullOrWhiteSpace(Callsign) ||
            string.IsNullOrWhiteSpace(Build) || (AgainOf is not null && !IsValidId(AgainOf)) ||
            Stamp is not (null or "UNRELIABLE" or "RING_LOST") || Corner is < 0 or > 3 ||
            BestMs is null || BestMs.Length != Constants.Locations ||
            Hits is null || Hits.Length != Constants.Locations ||
            Shown is null || Shown.Length != Constants.Locations ||
            CornerCounts is null || CornerCounts.Length != 4 || CornerCounts.Any(c => c is null || c.Length != 2) ||
            Minimap is null || Minimap.Length != 2 ||
            // numbers a run can actually produce; anything else (1e9999 -> Infinity, a negative count) is a
            // corrupt line, counted as garbage instead of breaking the snapshot on open (J3 finding)
            !double.IsFinite(Det) || Det is < 0 or > 1 || !double.IsFinite(Fix) || Fix is < 0 or > 1 ||
            !double.IsFinite(RefreshHz) || RefreshHz is <= 0 or > 1000 ||
            Score is < 0 or > 1000 || EdgeMs < 0 || MedianReactionMs < 0 ||
            FalseAlarms < 0 || CatchFalseAlarms < 0 || RingLosses < 0 ||
            Hits.Any(h => h < 0) || Shown.Any(n => n < 0) || BestMs.Any(b => b is < 0) ||
            CornerCounts.Any(c => c[0] < 0 || c[1] < c[0]) || Minimap[0] < 0 || Minimap[1] < Minimap[0])
        {
            throw new JsonException("Invalid leaderboard entry.");
        }
    }

    private static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}