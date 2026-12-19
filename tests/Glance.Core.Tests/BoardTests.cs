namespace Glance.Core.Tests;

/// <summary>P1c: what monitor 2 shows, the operator CSV, callsign rerolls folded from events, and trace reload.</summary>
public sealed class BoardTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"glance-board-{Guid.NewGuid():N}");
    private readonly DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private LeaderboardStore Open() => new(_directory, () => _now);

    private static RunResult Play(BotProfile profile, ulong seed) => new BotPlayer(profile, seed).Play(seed);

    private LeaderboardEntry Record(LeaderboardStore store, RunResult result, string callsign, bool bot = false)
    {
        var entry = LeaderboardEntry.From(result, store.NewId(), _now, callsign, null, "test", bot);
        store.Record(entry, result.Trace);
        return entry;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); }
    }

    [Fact]
    public void Glyph_follows_the_evidence_rule_named_even_too_few()
    {
        var sawNamed = false;
        var sawEven = false;
        var sawTooFew = false;
        for (ulong seed = 1; seed <= 60; seed++)
        {
            foreach (var profile in new[] { BotProfile.BlindLowerRight, BotProfile.Perfect, BotProfile.Clicker })
            {
                var r = Play(profile, seed);
                var e = LeaderboardEntry.From(r, "id" + seed, _now, "AMBER-OWL", null, "t", true);
                var glyph = Board.GlyphOf(e);
                var expected = r.Finding.Kind switch
                {
                    FindingKind.Named => GlyphKind.Named,
                    FindingKind.TooFew => GlyphKind.TooFew,
                    _ => GlyphKind.Even,
                };
                Assert.Equal(expected, glyph);
                sawNamed |= glyph == GlyphKind.Named;
                sawEven |= glyph == GlyphKind.Even;
                sawTooFew |= glyph == GlyphKind.TooFew;
                if (glyph == GlyphKind.Named)
                {
                    Assert.Equal(Geometry.CornerName(r.Finding.Corner!.Value), Board.CornerWord(e));
                }
            }
        }
        Assert.True(sawNamed && sawEven && sawTooFew, "the seeds must exercise all three glyphs");
    }

    [Theory]
    [InlineData(4, true, "=4")]
    [InlineData(4, false, "4")]
    [InlineData(1, false, "1")]
    public void Rank_label_marks_shared_ranks(int rank, bool shared, string label) =>
        Assert.Equal(label, Board.RankLabel(rank, shared));

    [Fact]
    public void Rows_mirror_the_store_ranking_and_skip_stamped_runs()
    {
        var store = Open();
        var good = Play(BotProfile.Perfect, 7);
        Record(store, good, "AMBER-OWL");
        Record(store, good with { Score = 700 }, "CALM-FOX");
        Record(store, good with { Score = 700 }, "BRIGHT-ELK");
        Record(store, Play(BotProfile.Clicker, 9), "LOUD-CROW"); // stamped UNRELIABLE: never on the board
        var rows = Board.Rows(store.TopToday());
        Assert.Equal(["1", "=2", "=2"], rows.Select(r => r.RankLabel).ToArray());
        Assert.DoesNotContain(rows, r => r.Callsign == "LOUD-CROW");
        Assert.Equal(4, store.TodayCount);
    }

    [Fact]
    public void Csv_lists_every_run_with_rank_blank_for_stamped_runs()
    {
        var store = Open();
        Record(store, Play(BotProfile.Perfect, 3), "AMBER-OWL");
        Record(store, Play(BotProfile.Clicker, 4), "LOUD-CROW");
        var csv = Board.Csv(store.TodayEntries(), store.TopToday(int.MaxValue));
        var lines = csv.TrimEnd('\n').Split('\n');
        Assert.Equal(Board.CsvHeader, lines[0]);
        Assert.Equal(3, lines.Length);
        var columns = Board.CsvHeader.Split(',').Length;
        Assert.All(lines, l => Assert.Equal(columns, l.Split(',').Length));
        Assert.StartsWith("1,AMBER-OWL,1000,", lines[1], StringComparison.Ordinal);
        Assert.StartsWith(",LOUD-CROW,,,", lines[2], StringComparison.Ordinal);
        Assert.Contains(",UNRELIABLE,", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Reroll_is_an_event_folded_on_reload_and_the_day_file_is_never_edited()
    {
        var store = Open();
        var entry = Record(store, Play(BotProfile.Perfect, 5), "AMBER-OWL");
        var dayFile = Directory.GetFiles(_directory, "day-*.jsonl").Single();
        var before = File.ReadAllText(dayFile);
        store.RerollCallsign(entry.Id, "QUIET-HERON");
        Assert.Equal("QUIET-HERON", store.TopToday()[0].Entry.Callsign);
        Assert.Equal(before, File.ReadAllText(dayFile));
        var reopened = Open();
        Assert.Equal("QUIET-HERON", reopened.TopToday()[0].Entry.Callsign);
        Assert.Contains("QUIET-HERON", reopened.UsedCallsigns);
    }

    [Fact]
    public void Reroll_fold_survives_a_torn_events_line()
    {
        var store = Open();
        var entry = Record(store, Play(BotProfile.Perfect, 6), "AMBER-OWL");
        store.RerollCallsign(entry.Id, "QUIET-HERON");
        File.AppendAllText(Path.Combine(_directory, "events.jsonl"), "{\"run_id\":\"" + entry.Id + "\",\"type\":\"callsign_re");
        Assert.Equal("QUIET-HERON", Open().TopToday()[0].Entry.Callsign);
    }

    [Fact]
    public void Trace_reloads_and_replays_to_the_same_result()
    {
        var store = Open();
        var result = Play(BotProfile.BlindLowerRight, 20261227);
        var entry = Record(store, result, "AMBER-OWL");
        var trace = Open().LoadTrace(entry.Id);
        Assert.NotNull(trace);
        var replayed = Run.Replay(trace!);
        Assert.Equal(result.Score, replayed.Score);
        Assert.Equal(result.Hits, replayed.Hits);
        Assert.Null(store.LoadTrace("../escape"));
        Assert.Null(store.LoadTrace("01UNKNOWN"));
    }

    [Theory]
    [InlineData(1000, 4500L, 3.5)]
    [InlineData(1000, null, null)]
    [InlineData(5000, 4000L, null)]
    public void Replay_gap_is_seconds_from_field_map_to_next_countdown(long shown, long? next, double? expected) =>
        Assert.Equal(expected, Board.ReplayGapSeconds(shown, next));
}
