using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glance.Core;

/// <summary>
/// The full input of one run: seed, refresh rate, click times (ms of play) and ring-in samples at 60 Hz,
/// run-length encoded (alternating, starting with "in"). <see cref="Run.Replay"/> rebuilds the exact result from it.
/// </summary>
public sealed record RunTrace(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("seed")] ulong Seed,
    [property: JsonPropertyName("refresh_hz")] double RefreshHz,
    [property: JsonPropertyName("clicks_ms")] IReadOnlyList<int> ClicksMs,
    [property: JsonPropertyName("ring_rle")] IReadOnlyList<int> RingRle)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static RunTrace FromJson(string json) =>
        JsonSerializer.Deserialize<RunTrace>(json, Options) ?? throw new JsonException("empty trace");
}
