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
    public void Room_pools_the_day_and_names_the_corner_named_most_often()
    {
        var store = Open();
        var entries = new List<LeaderboardEntry>();
        for (ulong seed = 1; seed <= 6; seed++)
        {
            entries.Add(Record(store, Play(BotProfile.BlindLowerRight, seed), "BLIND-" + seed));
        }
        entries.Add(Record(store, Play(BotProfile.Perfect, 99), "PERFECT"));
        var room = Board.Room(store.TodayEntries());
        Assert.Equal(7, room.Runs);
        Assert.Equal(entries.Count(e => Board.GlyphOf(e) == GlyphKind.Named), room.NamedRuns);
        Assert.Equal(room.NamedRuns, room.NamedPerCorner.Sum());
        Assert.Equal(Corner.LowerRight, room.Top);
        Assert.Equal(room.NamedPerCorner[(int)Corner.LowerRight], room.TopCount);
        var lr = room.CatchRate[(int)Corner.LowerRight]!.Value;
        Assert.All(new[] { Corner.LowerLeft, Corner.UpperLeft, Corner.UpperRight }, c => Assert.True(room.CatchRate[(int)c] > lr));
        var caught = entries.Sum(e => e.CornerCounts[(int)Corner.LowerRight][0]);
        var shown = entries.Sum(e => e.CornerCounts[(int)Corner.LowerRight][1]);
        Assert.Equal(caught / (double)shown, lr, 9);
        var others = entries.Sum(e => e.CornerCounts.Where((_, q) => q != (int)Corner.LowerRight).Sum(c => c[0]));
        var othersShown = entries.Sum(e => e.CornerCounts.Where((_, q) => q != (int)Corner.LowerRight).Sum(c => c[1]));
        Assert.Equal(others / (double)othersShown, room.RateElsewhere(Corner.LowerRight)!.Value, 9);
    }

    [Fact]
    public void Room_has_no_top_corner_when_empty_or_tied()
    {
        var empty = Board.Room([]);
        Assert.Equal(0, empty.Runs);
        Assert.Null(empty.Top);
        Assert.All(empty.CatchRate, r => Assert.Null(r));
        var store = Open();
        var a = Enumerable.Range(1, 30).Select(seed => Record(store, Play(BotProfile.BlindLowerRight, (ulong)seed), "A" + seed))
            .First(e => Board.GlyphOf(e) == GlyphKind.Named);
        var b = a with { Id = "b", Corner = ((a.Corner!.Value + 1) % 4) };
        var tied = Board.Room([a, b]);
        Assert.Equal(2, tied.NamedRuns);
        Assert.Null(tied.Top);
        Assert.Equal(0, tied.TopCount);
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
    public void A_rerolled_away_callsign_stays_used_for_the_day_after_a_restart()
    {
        var store = Open();
        var entry = Record(store, Play(BotProfile.Perfect, 8), "AMBER-OWL");
        store.RerollCallsign(entry.Id, "QUIET-HERON");
        Assert.Contains("AMBER-OWL", store.UsedCallsigns);
        Assert.Contains("AMBER-OWL", Open().UsedCallsigns);
        var deck = new CallsignDeck(20261219, Open().UsedCallsigns);
        for (var i = 0; i < 300; i++) { Assert.NotEqual("AMBER-OWL", deck.Draw()); }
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

/// <summary>P1c playtest kit: the measured columns of the playtest sheet.</summary>
public sealed class PlaytestTests
{
    [Fact]
    public void First_hit_from_the_trace_matches_the_live_click_outcomes()
    {
        for (ulong seed = 1; seed <= 40; seed++)
        {
            var run = BotPlayer.Demo(seed, BotProfile.BlindLowerRight, 60);
            var trace = run.Trace();
            var replay = new Run(trace.Seed, trace.RefreshHz);
            int? expected = null;
            foreach (var c in trace.ClicksMs)
            {
                if (replay.Click(c) is ClickOutcome.Hit or ClickOutcome.WarmupHit) { expected = c; break; }
            }
            Assert.Equal(expected, Playtest.FirstHitMs(trace));
        }
    }

    [Fact]
    public void No_clicks_means_no_first_hit()
    {
        var trace = new RunTrace(1, 7, 60, [], [3600]);
        Assert.Null(Playtest.FirstHitMs(trace));
    }

    [Fact]
    public void Rows_join_the_replay_gap_on_the_run_whose_map_was_shown()
    {
        var r = new BotPlayer(BotProfile.Perfect, 3).Play(3);
        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var a = LeaderboardEntry.From(r, "A1", t0, "AMBER-OWL", null, "t", false);
        var b = LeaderboardEntry.From(r, "B2", t0.AddMinutes(2), "CALM-FOX", "A1", "t", false);
        var rows = Playtest.Rows([a, b], _ => r.Trace,
            [("A1", "field_map_shown", 10_000L), ("A1", "next_run_started", 14_500L), ("B2", "field_map_shown", 90_000L)]);
        Assert.Equal(4.5, rows[0].ReplayGapSeconds);
        Assert.Null(rows[1].ReplayGapSeconds);
        Assert.Equal("A1", rows[1].AgainOf);
        Assert.NotNull(rows[0].FirstHitMs);
    }
}
