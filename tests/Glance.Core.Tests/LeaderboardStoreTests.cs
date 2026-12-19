using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glance.Core.Tests;

public sealed class LeaderboardStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"glance-leaderboard-{Guid.NewGuid():N}");
    private DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly RunResult Played = new BotPlayer(BotProfile.Perfect, 42).Play(1234);

    private LeaderboardStore Open() => new(_directory, () => _now);

    private (string Id, LeaderboardEntry Entry) Record(LeaderboardStore store, string callsign, int score)
    {
        var id = NewId(store);
        var result = Played with { Score = score, Stamp = Stamp.None };
        var entry = LeaderboardEntry.From(result, id, _now, callsign, null, "test-build", false);
        store.Record(entry, result.Trace);
        return (id, entry);
    }

    [Fact]
    public void Empty_store_has_no_ranks_best_or_used_callsigns()
    {
        var store = Open();
        Assert.Equal(0, store.TodayCount);
        Assert.Null(store.BestToday);
        Assert.Empty(store.TopToday());
        Assert.Empty(store.UsedCallsigns);
        Assert.Null(store.RankOf("missing"));
    }

    [Fact]
    public void Records_survive_restart_with_order_ranks_best_and_callsigns()
    {
        var store = Open();
        var low = Record(store, "AMBER-OWL", 350);
        var high = Record(store, "AZURE-FOX", 900);
        var middle = Record(store, "CALM-LYNX", 600);

        var reopened = Open();
        Assert.Equal(3, reopened.TodayCount);
        Assert.Equal(new[] { high.Id, middle.Id, low.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        Assert.Equal(high.Id, reopened.BestToday!.Id);
        Assert.Equal((2, 3), reopened.RankOf(middle.Id));
        Assert.Null(reopened.RankOf("missing"));
        Assert.Contains("AMBER-OWL", reopened.UsedCallsigns);
        Assert.Contains("AZURE-FOX", reopened.UsedCallsigns);
        Assert.Contains("CALM-LYNX", reopened.UsedCallsigns);
    }

    [Fact]
    public void Factory_writes_the_versioned_schema_and_run_metadata()
    {
        var store = Open();
        var id = store.NewId();
        var previousId = store.NewId();
        var entry = LeaderboardEntry.From(Played, id, _now, "AMBER-OWL", previousId, "test-build", true);
        store.Record(entry, Played.Trace);

        using var document = JsonDocument.Parse(File.ReadAllLines(EntryFile(id)).Single());
        var row = document.RootElement;
        string[] fields = ["v", "id", "ts", "callsign", "seed", "score", "det", "fix", "fa", "catch_fa",
            "ring_losses", "edge_ms", "refresh_hz", "ranked", "stamp", "dbest_ms", "hits", "shown", "corner",
            "corner_counts", "minimap", "rt_ms_median", "again_of", "build", "bot"];
        Assert.Equal(fields.Order(), row.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(GlanceInfo.SchemaVersion, row.GetProperty("v").GetInt32());
        Assert.Equal(id, row.GetProperty("id").GetString());
        Assert.Equal(_now, row.GetProperty("ts").GetDateTimeOffset());
        Assert.Equal("AMBER-OWL", row.GetProperty("callsign").GetString());
        Assert.Equal(Played.Seed, row.GetProperty("seed").GetUInt64());
        Assert.Equal(Played.Score, row.GetProperty("score").GetInt32());
        Assert.Equal(previousId, row.GetProperty("again_of").GetString());
        Assert.Equal("test-build", row.GetProperty("build").GetString());
        Assert.True(row.GetProperty("bot").GetBoolean());
    }

    [Fact]
    public void Median_bot_entry_and_trace_round_trip_all_fields()
    {
        var result = new BotPlayer(BotProfile.Median, 1).Play(1);
        var store = Open();
        var entry = LeaderboardEntry.From(result, store.NewId(), _now, "AMBER-OWL", null, "git-sha", true);
        store.Record(entry, result.Trace);

        var stored = File.ReadAllText(EntryFile(entry.Id)).TrimEnd('\n');
        var restored = JsonSerializer.Deserialize<LeaderboardEntry>(stored)!;
        Assert.Equal(JsonSerializer.Serialize(entry), JsonSerializer.Serialize(restored));
        Assert.Equal(result.Trace.ToJson(), RunTrace.FromJson(File.ReadAllText(Path.Combine(_directory, "runs", entry.Id + ".json"))).ToJson());
        Assert.Equal(28, restored.BestMs.Length);
        Assert.Equal(28, restored.Hits.Length);
        Assert.Equal(28, restored.Shown.Length);
        Assert.Equal(4, restored.CornerCounts.Length);
        Assert.All(restored.CornerCounts, pair => Assert.Equal(2, pair.Length));
        Assert.Equal(2, restored.Minimap.Length);
        Assert.Equal(1, Open().TodayCount);
    }

    [Theory]
    [InlineData(Stamp.None, null, true)]
    [InlineData(Stamp.Unreliable, "UNRELIABLE", false)]
    [InlineData(Stamp.RingLost, "RING_LOST", false)]
    public void Factory_maps_stamps_corner_counts_and_rounded_durations(Stamp stamp, string? expectedStamp, bool ranked)
    {
        var best = Played.BestMs.ToArray();
        best[0] = 28.6;
        best[1] = null;
        var result = Played with
        {
            Stamp = stamp,
            BestMs = best,
            Finding = Played.Finding with { Kind = FindingKind.Named, Corner = Corner.UpperLeft },
        };
        var entry = LeaderboardEntry.From(result, "ID", _now, "AMBER-OWL", null, "build", false);
        Assert.Equal(expectedStamp, entry.Stamp);
        Assert.Equal(ranked, entry.Ranked);
        Assert.Equal(2, entry.Corner);
        Assert.Equal(29, entry.BestMs[0]);
        Assert.Null(entry.BestMs[1]);
        Assert.Equal(result.Hits, entry.Hits);
        Assert.Equal(result.Shown, entry.Shown);
        Assert.Equal(result.Finding.Corners.Select(c => new[] { c.Hits, c.Shown }), entry.CornerCounts);
        Assert.Equal(new[] { result.Minimap.Hits, result.Minimap.Shown }, entry.Minimap);
        var unnamed = result with { Finding = result.Finding with { Kind = FindingKind.TooFew } };
        Assert.Null(LeaderboardEntry.From(unnamed, "ID", _now, "AMBER-OWL", null, "build", false).Corner);
    }

    [Fact]
    public void Equal_score_order_uses_edge_then_timestamp_then_ordinal_id()
    {
        var store = Open();
        var template = LeaderboardEntry.From(Played, "A", _now, "AMBER-OWL", null, "build", false)
            with { Score = 500, Ranked = true, Stamp = null };
        LeaderboardEntry[] entries =
        [
            template with { Id = "Z", EdgeMs = 10, Ts = _now },
            template with { Id = "B", EdgeMs = 5, Ts = _now },
            template with { Id = "A", EdgeMs = 5, Ts = _now },
            template with { Id = "C", EdgeMs = 5, Ts = _now.AddSeconds(-1) },
        ];
        foreach (var entry in entries) { store.Record(entry, Played.Trace); }
        var top = Open().TopToday(2);
        Assert.Equal(new[] { "C", "A" }, top.Select(row => row.Entry.Id));
        Assert.All(top, row => { Assert.Equal(1, row.Rank); Assert.True(row.Shared); });
        Assert.Equal(new[] { "C", "A", "B", "Z" }, store.TopToday().Select(row => row.Entry.Id));
    }

    [Fact]
    public void Entries_returned_or_supplied_by_callers_cannot_mutate_persisted_state()
    {
        var store = Open();
        var entry = LeaderboardEntry.From(Played, store.NewId(), _now, "AMBER-OWL", null, "build", false)
            with { Ranked = true, Stamp = null };
        var originalHit = entry.Hits[0];
        var originalCorner = entry.CornerCounts[0][0];
        store.Record(entry, Played.Trace);
        entry.Hits[0] = -1;
        entry.CornerCounts[0][0] = -1;
        var exposed = store.TopToday()[0].Entry;
        Assert.Equal(originalHit, exposed.Hits[0]);
        Assert.Equal(originalCorner, exposed.CornerCounts[0][0]);
        exposed.Hits[0] = -2;
        exposed.CornerCounts[0][0] = -2;
        Assert.Equal(originalHit, store.TopToday()[0].Entry.Hits[0]);
        Assert.Equal(originalCorner, store.TopToday()[0].Entry.CornerCounts[0][0]);
    }

    [Fact]
    public void Invalid_entry_is_rejected_before_writing_a_trace()
    {
        var store = Open();
        var entry = LeaderboardEntry.From(Played, "ID", _now, "AMBER-OWL", null, "build", false)
            with { Hits = [] };
        Assert.Throws<JsonException>(() => store.Record(entry, Played.Trace));
        Assert.False(File.Exists(Path.Combine(_directory, "runs", "ID.json")));
        Assert.Equal(0, store.TodayCount);
    }

    [Fact]
    public void Missing_historical_trace_does_not_allow_reusing_its_id()
    {
        var store = Open();
        var run = Record(store, "AMBER-OWL", 700);
        File.Delete(Path.Combine(_directory, "runs", run.Id + ".json"));
        _now = _now.AddDays(1);
        var reopened = Open();
        Assert.Throws<ArgumentException>(() => reopened.Record(run.Entry, Played.Trace));
        Assert.False(File.Exists(Path.Combine(_directory, "runs", run.Id + ".json")));
        Assert.Equal(0, reopened.TodayCount);
    }

    [Fact]
    public void Stamped_runs_are_counted_and_reserve_callsigns_but_are_not_ranked()
    {
        var store = Open();
        var ranked = Record(store, "AMBER-OWL", 300);
        var id = store.NewId();
        var stamped = Played with { Score = 999, Stamp = Stamp.Unreliable };
        store.Record(LeaderboardEntry.From(stamped, id, _now, "AZURE-FOX", null, "test-build", false), stamped.Trace);

        var reopened = Open();
        Assert.Equal(2, reopened.TodayCount);
        Assert.Contains("AZURE-FOX", reopened.UsedCallsigns);
        Assert.Equal(ranked.Id, Assert.Single(reopened.TopToday()).Entry.Id);
        Assert.Null(reopened.RankOf(id));
        Assert.Equal((1, 1), reopened.RankOf(ranked.Id));
    }

    [Fact]
    public void Equal_scores_share_competition_rank_and_the_next_rank_skips_a_place()
    {
        var store = Open();
        var first = Record(store, "AMBER-OWL", 800);
        var second = Record(store, "AZURE-FOX", 800);
        var third = Record(store, "CALM-LYNX", 500);

        var reopened = Open();
        var rows = reopened.TopToday().ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal(new[] { 1, 1, 3 }, rows.Select(row => row.Rank));
        Assert.Equal(new[] { true, true, false }, rows.Select(row => row.Shared));
        Assert.Equal((1, 3), reopened.RankOf(first.Id));
        Assert.Equal((1, 3), reopened.RankOf(second.Id));
        Assert.Equal((3, 3), reopened.RankOf(third.Id));
    }

    [Fact]
    public void Top_today_respects_default_and_explicit_limits_without_changing_total_rank()
    {
        var store = Open();
        var ids = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add(Record(store, Callsigns.At(i), 100 + i).Id);
        }

        var reopened = Open();
        Assert.Equal(10, reopened.TopToday().Count);
        Assert.Equal(new[] { ids[11], ids[10], ids[9] }, reopened.TopToday(3).Select(row => row.Entry.Id));
        Assert.Empty(reopened.TopToday(0));
        Assert.Equal((12, 12), reopened.RankOf(ids[0]));
    }

    [Fact]
    public void BestToday_is_always_the_first_row_of_TopToday_including_ties_and_withheld_runs()
    {
        var store = Open();
        Assert.Null(store.BestToday);
        var rng = new Random(7);
        for (var i = 0; i < 60; i++)
        {
            _now = _now.AddSeconds(rng.Next(0, 3)); // equal timestamps happen, so the id tie-break is exercised too
            Record(store, "A-B", rng.Next(100, 400));
            var best = store.BestToday;
            Assert.NotNull(best);
            Assert.Equal(store.TopToday(1)[0].Entry.Id, best.Id);
        }
        // a withheld (stamped) run with the highest score of the day never becomes "today's best"
        var id = NewId(store);
        var withheld = Played with { Score = 999, Stamp = Stamp.Unreliable };
        store.Record(LeaderboardEntry.From(withheld, id, _now, "C-D", null, "test-build", false), withheld.Trace);
        Assert.NotEqual(id, store.BestToday!.Id);
        Assert.Equal(store.TopToday(1)[0].Entry.Id, store.BestToday.Id);
        // a copy: changing it cannot change the board
        Assert.NotSame(store.BestToday, store.BestToday);
    }

    [Fact]
    public void Callsign_reroll_changes_the_name_everywhere_survives_restart_and_retires_the_old_name()
    {
        var store = Open();
        var (id, _) = Record(store, "ZESTY-MESA", 400);
        Record(store, "POLAR-COMET", 300);

        store.RerollCallsign(id, "DUSKY-FJORD");

        Assert.Equal("DUSKY-FJORD", store.TopToday().First(r => r.Entry.Id == id).Entry.Callsign);
        Assert.Equal("DUSKY-FJORD", store.TodayEntries().Single(e => e.Id == id).Callsign);
        Assert.Contains("ZESTY-MESA", store.UsedCallsigns);   // never handed to someone else today
        Assert.Contains("DUSKY-FJORD", store.UsedCallsigns);

        var reopened = Open();
        Assert.Equal("DUSKY-FJORD", reopened.TodayEntries().Single(e => e.Id == id).Callsign);
        Assert.Contains("ZESTY-MESA", reopened.UsedCallsigns);
        Assert.Equal(2, reopened.TodayCount);
        var csv = Board.Csv(reopened.TodayEntries(), reopened.TopToday(int.MaxValue));
        Assert.Contains("DUSKY-FJORD", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("ZESTY-MESA", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void Callsign_reroll_of_an_unknown_run_or_blank_name_is_rejected_and_writes_nothing()
    {
        var store = Open();
        var (id, _) = Record(store, "ZESTY-MESA", 400);
        Assert.Throws<ArgumentException>(() => store.RerollCallsign("no-such-run", "DUSKY-FJORD"));
        Assert.Throws<ArgumentException>(() => store.RerollCallsign(id, " "));
        Assert.Equal("ZESTY-MESA", store.TodayEntries().Single().Callsign);
        var reopened = Open();
        Assert.Equal("ZESTY-MESA", reopened.TodayEntries().Single().Callsign);
    }

    [Fact]
    public void Crossing_midnight_resets_today_and_reopening_does_not_restore_yesterday()
    {
        var store = Open();
        var yesterday = Record(store, "AMBER-OWL", 900);
        _now = new DateTimeOffset(_now.Date.AddDays(1), _now.Offset);

        Assert.Equal(0, store.TodayCount);
        Assert.Null(store.BestToday);
        Assert.Empty(store.TopToday());
        Assert.Empty(store.UsedCallsigns);
        Assert.Null(store.RankOf(yesterday.Id));

        var today = Record(store, "AZURE-FOX", 400);
        var reopened = Open();
        Assert.Equal(1, reopened.TodayCount);
        Assert.Equal(today.Id, Assert.Single(reopened.TopToday()).Entry.Id);
        Assert.Equal((1, 1), reopened.RankOf(today.Id));
        Assert.DoesNotContain("AMBER-OWL", reopened.UsedCallsigns);
        Assert.True(File.Exists(Path.Combine(_directory, "runs", yesterday.Id + ".json")));
    }

    [Fact]
    public void Archiving_the_current_day_clears_today_but_preserves_the_archive()
    {
        var store = Open();
        var archived = Record(store, "AMBER-OWL", 900);
        store.ArchiveDay();
        Assert.Equal(0, store.TodayCount);
        Assert.Empty(Open().TopToday());
        var today = Record(store, "AZURE-FOX", 400);

        var reopened = Open();
        Assert.Equal(today.Id, Assert.Single(reopened.TopToday()).Entry.Id);
        var archive = Path.Combine(_directory, "archive");
        Assert.Contains(archived.Id, File.ReadAllText(Path.Combine(archive, "day-2026-12-19.jsonl")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(archive, "snapshot-2026-12-19.json")));
        Assert.True(File.Exists(Path.Combine(_directory, "runs", archived.Id + ".json")));
        reopened.ArchiveDay();
        Assert.Contains(today.Id, File.ReadAllText(Path.Combine(archive, "day-2026-12-19-1.jsonl")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_directory, "runs", today.Id + ".json")));
        Assert.Equal(0, Open().Recovery.OrphanTraces);
    }

    [Fact]
    public void Events_are_appended_to_disk_and_survive_reopening()
    {
        var store = Open();
        var run = Record(store, "AMBER-OWL", 700);
        store.AppendEvent(run.Id, "test-first", 123, "first-value", 45);
        Open().AppendEvent(run.Id, "test-second", 456, "second-value", 67);

        var lines = File.ReadAllLines(Path.Combine(_directory, "events.jsonl"));
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal(run.Id, first.RootElement.GetProperty("run_id").GetString());
        Assert.Equal("test-first", first.RootElement.GetProperty("type").GetString());
        Assert.Equal(123, first.RootElement.GetProperty("t_ms").GetInt32());
        Assert.Equal("first-value", first.RootElement.GetProperty("value").GetString());
        Assert.Equal(45, first.RootElement.GetProperty("skip_ms").GetInt32());
        Assert.Equal("test-second", second.RootElement.GetProperty("type").GetString());
        Assert.Equal((1, 1), Open().RankOf(run.Id));
    }

    [Fact]
    public void A_truncated_final_record_does_not_hide_committed_records_or_later_appends()
    {
        var store = Open();
        var first = Record(store, "AMBER-OWL", 700);
        var path = EntryFile(first.Id);
        File.AppendAllText(path, "{\"incomplete\":");

        var recovered = Open();
        Assert.Equal(1, recovered.Recovery.TruncatedLines);
        Assert.Equal((1, 1), recovered.RankOf(first.Id));
        var second = Record(recovered, "AZURE-FOX", 800);
        var reopened = Open();
        Assert.Equal(2, reopened.TodayCount);
        Assert.Equal((2, 2), reopened.RankOf(first.Id));
        Assert.Equal((1, 2), reopened.RankOf(second.Id));
    }

    [Fact]
    public void Valid_json_without_its_terminating_newline_is_not_committed()
    {
        var store = Open();
        var run = Record(store, "AMBER-OWL", 700);
        var path = EntryFile(run.Id);
        var uncommitted = run.Entry with { Id = "uncommitted" };
        File.AppendAllText(path, JsonSerializer.Serialize(uncommitted));
        var recovered = Open();
        Assert.Equal(1, recovered.Recovery.TruncatedLines);
        Assert.Equal(1, recovered.TodayCount);
        Assert.Null(recovered.RankOf(uncommitted.Id));
        Assert.Equal(0, Open().Recovery.TruncatedLines);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("stale")]
    public void Snapshot_is_rebuilt_from_the_authoritative_log(string damage)
    {
        var store = Open();
        var run = Record(store, "AMBER-OWL", 700);
        var snapshotPath = Path.Combine(_directory, "snapshot.json");
        var expected = JsonNode.Parse(File.ReadAllText(snapshotPath));
        if (damage == "missing") { File.Delete(snapshotPath); }
        else if (damage == "malformed") { File.WriteAllText(snapshotPath, "{"); }
        else { File.WriteAllText(snapshotPath, "{\"v\":1,\"count\":99}"); }
        var recovered = Open();
        Assert.Equal((1, 1), recovered.RankOf(run.Id));
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(File.ReadAllText(snapshotPath))));
    }

    [Fact]
    public void Missing_required_fields_and_null_ids_are_counted_as_garbage()
    {
        var store = Open();
        var run = Record(store, "AMBER-OWL", 700);
        var path = EntryFile(run.Id);
        var valid = File.ReadAllText(path);
        var missing = JsonNode.Parse(valid)!.AsObject();
        missing.Remove("score");
        var nullId = JsonNode.Parse(valid)!.AsObject();
        nullId["id"] = null;
        File.AppendAllText(path, missing.ToJsonString() + "\n" + nullId.ToJsonString() + "\n");
        var recovered = Open();
        Assert.Equal(2, recovered.Recovery.GarbageLines);
        Assert.Equal(1, recovered.TodayCount);
    }

    [Fact]
    public void A_bad_middle_line_does_not_hide_valid_records_after_it()
    {
        var store = Open();
        var first = Record(store, "AMBER-OWL", 700);
        var second = Record(store, "AZURE-FOX", 800);
        var path = EntryFile(first.Id, second.Id);
        var lines = File.ReadAllLines(path).ToList();
        var index = lines.FindIndex(line => line.Contains(first.Id, StringComparison.Ordinal));
        Assert.True(index >= 0);
        lines.Insert(index + 1, "{not-json}");
        File.WriteAllLines(path, lines);

        var recovered = Open();
        Assert.Equal(1, recovered.Recovery.GarbageLines);
        Assert.Equal((2, 2), recovered.RankOf(first.Id));
        Assert.Equal((1, 2), recovered.RankOf(second.Id));
        var third = Record(recovered, "CALM-LYNX", 600);
        Assert.Equal((3, 3), Open().RankOf(third.Id));
    }

    [Fact]
    public void Recovery_reports_wrong_versions_duplicates_missing_and_orphan_traces()
    {
        var store = Open();
        var run = Record(store, "AMBER-OWL", 700);
        var path = EntryFile(run.Id);
        var valid = File.ReadAllLines(path).Single();
        var wrong = JsonNode.Parse(valid)!.AsObject();
        wrong["v"] = GlanceInfo.SchemaVersion + 1;
        File.AppendAllText(path, valid + "\n" + wrong.ToJsonString() + "\n");
        var trace = Path.Combine(_directory, "runs", run.Id + ".json");
        var orphanId = store.NewId();
        File.Copy(trace, Path.Combine(_directory, "runs", orphanId + ".json"));
        File.Delete(trace);

        var recovered = Open();
        Assert.Equal(1, recovered.Recovery.WrongVersionLines);
        Assert.Equal(1, recovered.Recovery.DuplicateIds);
        Assert.Equal(1, recovered.Recovery.OrphanTraces);
        Assert.Equal(1, recovered.Recovery.MissingTraces);
        Assert.Equal((1, 1), recovered.RankOf(run.Id));
        Assert.Contains(Directory.EnumerateFiles(_directory, orphanId + "*.json", SearchOption.AllDirectories),
            file => File.ReadAllText(file) == Played.Trace.ToJson());
    }

    [Fact]
    public void New_ids_are_valid_unique_ulids_with_the_injected_timestamp()
    {
        var store = Open();
        var ids = Enumerable.Range(0, 1000).Select(_ => NewId(store)).ToArray();
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ids, ids.Order(StringComparer.Ordinal));
        foreach (var id in ids)
        {
            Assert.Matches("^[0-7][0-9A-HJKMNP-TV-Z]{25}$", id);
            Assert.Equal(_now.ToUnixTimeMilliseconds(), UlidTimestamp(id));
        }
    }

    [Fact]
    public void New_ids_sort_by_timestamp_across_millisecond_and_day_boundaries()
    {
        _now = new DateTimeOffset(2026, 12, 19, 23, 59, 59, 999, TimeSpan.Zero);
        var store = Open();
        var before = NewId(store);
        _now = _now.AddMilliseconds(1);
        var after = NewId(store);
        Assert.True(string.CompareOrdinal(before, after) < 0);
        Assert.Equal(_now.ToUnixTimeMilliseconds(), UlidTimestamp(after));
    }

    [Fact]
    public void Seeded_id_generation_is_reproducible_and_unique_within_one_millisecond()
    {
        var first = new LeaderboardStore(_directory, () => _now, new SeededRandom(17));
        var second = new LeaderboardStore(_directory, () => _now, new SeededRandom(17));
        var firstIds = Enumerable.Range(0, 20).Select(_ => first.NewId()).ToArray();
        var secondIds = Enumerable.Range(0, 20).Select(_ => second.NewId()).ToArray();
        Assert.Equal(firstIds, secondIds);
        Assert.Equal(firstIds.Length, firstIds.Distinct().Count());
    }

    private string EntryFile(params string[] ids) => Assert.Single(
        Directory.EnumerateFiles(_directory, "day-*.jsonl", SearchOption.TopDirectoryOnly),
        path => ids.All(id => File.ReadAllText(path).Contains(id, StringComparison.Ordinal)));

    private static string NewId(LeaderboardStore store) => store.NewId();

    private static long UlidTimestamp(string id)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        long timestamp = 0;
        foreach (var c in id.AsSpan(0, 10))
        {
            timestamp = (timestamp * 32) + alphabet.IndexOf(c, StringComparison.Ordinal);
        }
        return timestamp;
    }


    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}