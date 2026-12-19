namespace Glance.Core.Tests;

/// <summary>The soak harnesses' shared pieces: the seeded crowd (BotMix) and the store's crash-injection stage hook (H4).</summary>
public sealed class SoakSeamTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"glance-soakseam-{Guid.NewGuid():N}");
    private readonly DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); }
    }

    [Fact]
    public void Mix_weights_total_one_hundred_percent()
    {
        Assert.Equal(1.0, BotMix.TotalWeight, 9);
    }

    [Fact]
    public void Mix_over_a_thousand_seeds_matches_the_soak_shares_and_is_reproducible()
    {
        var counts = new Dictionary<BotProfile, int>();
        for (var i = 1; i <= 20_000; i++)
        {
            var p = BotMix.Pick(new SeededRandom(0xC0FFEEUL ^ (0x9E3779B97F4A7C15UL * (ulong)i)));
            counts[p] = counts.GetValueOrDefault(p) + 1;
        }
        double Share(params BotProfile[] ps) => ps.Sum(p => counts.GetValueOrDefault(p)) / 20_000.0;
        Assert.InRange(Share(BotProfile.Median), 0.48, 0.52);
        Assert.InRange(Share(BotProfile.Novice), 0.18, 0.22);
        Assert.InRange(Share(BotProfile.Strong), 0.09, 0.11);
        Assert.InRange(Share(BotProfile.BlindLowerRight, BotProfile.BlindUpperLeft), 0.04, 0.06);
        Assert.InRange(Share(BotProfile.WalkAway), 0.04, 0.06);
        Assert.InRange(Share(BotProfile.Clicker), 0.02, 0.04);
        Assert.InRange(Share(BotProfile.RhythmClicker), 0.012, 0.028);
        Assert.Equal(BotMix.Pick(new SeededRandom(7)), BotMix.Pick(new SeededRandom(7)));
    }

    [Fact]
    public void Only_walk_away_players_stop_and_always_before_thirty_two_seconds()
    {
        for (var i = 1; i <= 200; i++)
        {
            var stop = BotMix.StopAtMs(BotProfile.WalkAway, new SeededRandom((ulong)i));
            Assert.InRange(stop, 6_000, 32_000);
            Assert.Equal(double.MaxValue, BotMix.StopAtMs(BotProfile.Median, new SeededRandom((ulong)i)));
        }
    }

    [Fact]
    public void Stage_hook_fires_the_seven_named_write_stages_in_order_for_one_recorded_run()
    {
        var stages = new List<string>();
        var store = new LeaderboardStore(_directory, () => _now) { StageHook = stages.Add };
        var result = new BotPlayer(BotProfile.Median, 5).Play(99);
        var id = store.NewId();
        store.Record(LeaderboardEntry.From(result, id, _now, "SEAM", null, "test", true), result.Trace);
        store.AppendEvent(id, "field_map_shown", 1);
        Assert.Equal(
            ["trace-temp-mid", "trace-renamed", "jsonl-mid", "jsonl-pre-fsync", "snapshot-temp-mid", "snapshot-temp-written", "events-mid"],
            stages);
    }

    [Fact]
    public void Splitting_the_write_for_the_hook_does_not_change_the_bytes_on_disk()
    {
        var plain = new LeaderboardStore(Path.Combine(_directory, "a"), () => _now);
        var hooked = new LeaderboardStore(Path.Combine(_directory, "b"), () => _now) { StageHook = _ => { } };
        var result = new BotPlayer(BotProfile.Median, 5).Play(99);
        foreach (var store in new[] { plain, hooked })
        {
            var entry = LeaderboardEntry.From(result, "01JTESTSEAM0000000000000A", _now, "SEAM", null, "test", true);
            store.Record(entry, result.Trace);
        }
        Assert.Equal(File.ReadAllText(Directory.GetFiles(Path.Combine(_directory, "a"), "day-*.jsonl").Single()), File.ReadAllText(Directory.GetFiles(Path.Combine(_directory, "b"), "day-*.jsonl").Single()));
        Assert.Equal(File.ReadAllText(Path.Combine(_directory, "a", "snapshot.json")), File.ReadAllText(Path.Combine(_directory, "b", "snapshot.json")));
        Assert.Equal(File.ReadAllText(Path.Combine(_directory, "a", "runs", "01JTESTSEAM0000000000000A.json")), File.ReadAllText(Path.Combine(_directory, "b", "runs", "01JTESTSEAM0000000000000A.json")));
    }
}
