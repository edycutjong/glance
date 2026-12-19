using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glance.Core.Tests;

public sealed class LeaderboardCrashSafetyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly RunResult Played = new BotPlayer(BotProfile.Perfect, 42).Play(1234);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"glance-crash-{Guid.NewGuid():N}");

    private string DayPath => Path.Combine(_directory, "day-2026-12-19.jsonl");
    private string RunsPath => Path.Combine(_directory, "runs");
    private string SnapshotPath => Path.Combine(_directory, "snapshot.json");
    private string EventsPath => Path.Combine(_directory, "events.jsonl");

    private LeaderboardStore Open() => new(_directory, () => Now);

    private static LeaderboardEntry Entry(string id, int score, bool ranked = true) =>
        LeaderboardEntry.From(Played, id, Now, "AMBER-OWL", null, "test-build", false) with
        {
            Score = score,
            Ranked = ranked,
            Stamp = null,
        };

    private void Prepare(params LeaderboardEntry[] entries)
    {
        Directory.CreateDirectory(RunsPath);
        File.WriteAllText(DayPath, string.Concat(entries.Select(entry => JsonSerializer.Serialize(entry) + "\n")));
        foreach (var entry in entries) { WriteTrace(entry.Id); }
    }

    private void WriteTrace(string id) => File.WriteAllText(Path.Combine(RunsPath, id + ".json"), Played.Trace.ToJson());

    [Theory]
    [InlineData("key")]
    [InlineData("number")]
    [InlineData("array")]
    [InlineData("newline")]
    public void Torn_tail_is_discarded_before_next_record_at_each_commit_boundary(string cut)
    {
        var first = Entry("first", 400);
        var unranked = Entry("unranked", 999, ranked: false);
        var torn = Entry("torn", 800);
        Prepare(first, unranked);
        WriteTrace(torn.Id);
        var json = JsonSerializer.Serialize(torn);
        var length = cut switch
        {
            "key" => json.IndexOf("\"callsign\"", StringComparison.Ordinal) + 4,
            "number" => json.IndexOf("\"score\":", StringComparison.Ordinal) + "\"score\":".Length + 1,
            "array" => json.IndexOf("\"dbest_ms\":[", StringComparison.Ordinal) + "\"dbest_ms\":[".Length + 2,
            "newline" => json.Length,
            _ => throw new ArgumentOutOfRangeException(nameof(cut)),
        };
        Assert.InRange(length, 1, json.Length);
        File.AppendAllText(DayPath, json[..length]);

        var recovered = Open();
        Assert.Equal(new RecoveryReport(1, 0, 0, 0, 1, 0), recovered.Recovery);
        Assert.Equal(2, recovered.TodayCount);
        Assert.Equal(first.Id, Assert.Single(recovered.TopToday()).Entry.Id);
        Assert.True(File.Exists(Path.Combine(RunsPath, "orphans", torn.Id + ".json")));

        var next = Entry("next", 600);
        recovered.Record(next, Played.Trace);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), reopened.Recovery);
        Assert.Equal(3, reopened.TodayCount);
        Assert.Equal(new[] { next.Id, first.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        AssertCommittedLines(first.Id, unranked.Id, next.Id);
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("invalid-utf8")]
    [InlineData("array")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    [InlineData("missing-field")]
    [InlineData("wrong-version")]
    public void Damaged_middle_line_is_counted_without_hiding_later_entries_or_appends(string damage)
    {
        var first = Entry("first", 400);
        var second = Entry("second", 600);
        Prepare(first, second);
        var badObject = JsonNode.Parse(JsonSerializer.Serialize(Entry("bad", 900)))!.AsObject();
        badObject.Remove("score");
        var wrongVersion = JsonNode.Parse(JsonSerializer.Serialize(Entry("wrong", 900)))!.AsObject();
        wrongVersion["v"] = 2;
        byte[] bad = damage switch
        {
            "binary" => [0, 1, 2, 127],
            "invalid-utf8" => [0xc3, 0x28],
            "array" => Encoding.UTF8.GetBytes("[]"),
            "null" => Encoding.UTF8.GetBytes("null"),
            "empty" => [],
            "whitespace" => Encoding.UTF8.GetBytes(" \t\r"),
            "missing-field" => Encoding.UTF8.GetBytes(badObject.ToJsonString()),
            "wrong-version" => Encoding.UTF8.GetBytes(wrongVersion.ToJsonString()),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        var prefix = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(first) + "\n");
        var suffix = Encoding.UTF8.GetBytes("\n" + JsonSerializer.Serialize(second) + "\n");
        File.WriteAllBytes(DayPath, prefix.Concat(bad).Concat(suffix).ToArray());

        var recovered = Open();
        var expected = new RecoveryReport(0, damage == "wrong-version" ? 0 : 1,
            damage == "wrong-version" ? 1 : 0, 0, 0, 0);
        Assert.Equal(expected, recovered.Recovery);
        Assert.Equal(2, recovered.TodayCount);
        Assert.Equal(new[] { second.Id, first.Id }, recovered.TopToday().Select(row => row.Entry.Id));
        var next = Entry("next", 500);
        recovered.Record(next, Played.Trace);

        var reopened = Open();
        Assert.Equal(expected, reopened.Recovery);
        Assert.Equal(3, reopened.TodayCount);
        Assert.Equal(new[] { second.Id, next.Id, first.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        var bytes = File.ReadAllBytes(DayPath);
        Assert.Equal((byte)'\n', bytes[^1]);
        using var last = JsonDocument.Parse(File.ReadAllLines(DayPath)[^1]);
        Assert.Equal(next.Id, last.RootElement.GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("counts")]
    [InlineData("foreign-id")]
    [InlineData("day")]
    public void Snapshot_damage_is_rebuilt_from_ranked_and_unranked_jsonl_truth(string damage)
    {
        var low = Entry("low", 100);
        var high = Entry("high", 800);
        var unranked = Entry("unranked", 999, ranked: false);
        Prepare(low, high, unranked);
        var snapshot = new JsonObject
        {
            ["v"] = 1,
            ["day"] = "2026-12-19",
            ["count"] = 3,
            ["ranked_count"] = 2,
            ["top"] = new JsonArray
            {
                new JsonObject { ["entry"] = JsonNode.Parse(JsonSerializer.Serialize(high)), ["rank"] = 1, ["shared"] = false },
                new JsonObject { ["entry"] = JsonNode.Parse(JsonSerializer.Serialize(low)), ["rank"] = 2, ["shared"] = false },
            },
        };
        var expected = snapshot.DeepClone();
        switch (damage)
        {
            case "missing": break;
            case "empty": File.WriteAllText(SnapshotPath, ""); break;
            case "truncated": File.WriteAllText(SnapshotPath, "{\"v\":1,\"top\":["); break;
            case "counts":
                snapshot["count"] = 2;
                snapshot["ranked_count"] = 1;
                File.WriteAllText(SnapshotPath, snapshot.ToJsonString());
                break;
            case "foreign-id":
                snapshot["top"]![0]!["entry"]!["id"] = "not-in-log";
                File.WriteAllText(SnapshotPath, snapshot.ToJsonString());
                break;
            case "day":
                snapshot["day"] = "2026-12-18";
                File.WriteAllText(SnapshotPath, snapshot.ToJsonString());
                break;
            default: throw new ArgumentOutOfRangeException(nameof(damage));
        }

        var recovered = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), recovered.Recovery);
        Assert.Equal(3, recovered.TodayCount);
        Assert.Equal(new[] { high.Id, low.Id }, recovered.TopToday().Select(row => row.Entry.Id));
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(File.ReadAllText(SnapshotPath))));
        Assert.Equal(new[] { high.Id, low.Id }, Open().TopToday().Select(row => row.Entry.Id));
        recovered.Record(Entry("next", 500), Played.Trace);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), reopened.Recovery);
        Assert.Equal(4, reopened.TodayCount);
        Assert.Equal(new[] { high.Id, "next", low.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        AssertCommittedLines(low.Id, high.Id, unranked.Id, "next");
    }

    [Fact]
    public void Leftover_trace_and_snapshot_temporary_files_are_not_committed_data()
    {
        var committed = Entry("committed", 300);
        Prepare(committed);
        File.WriteAllText(Path.Combine(RunsPath, "pending.json.tmp"), "{unfinished trace");
        File.WriteAllText(SnapshotPath + ".tmp", "{unfinished snapshot");

        var recovered = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), recovered.Recovery);
        Assert.Equal(committed.Id, Assert.Single(recovered.TopToday()).Entry.Id);
        Assert.True(File.Exists(Path.Combine(RunsPath, "pending.json.tmp")));
        Assert.False(File.Exists(Path.Combine(RunsPath, "pending.json")));
        Assert.False(Directory.Exists(Path.Combine(RunsPath, "orphans")));
        using var snapshot = JsonDocument.Parse(File.ReadAllText(SnapshotPath));
        Assert.Equal(1, snapshot.RootElement.GetProperty("count").GetInt32());
        Assert.False(File.Exists(SnapshotPath + ".tmp"));
        recovered.Record(Entry("next", 400), Played.Trace);
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), Open().Recovery);
        AssertCommittedLines(committed.Id, "next");
    }

    [Fact]
    public void Duplicate_id_keeps_first_committed_value_even_when_later_score_is_higher()
    {
        var first = Entry("duplicate", 100);
        var edited = first with { Score = 999 };
        var other = Entry("other", 500);
        Prepare(first, other);
        File.WriteAllText(DayPath, JsonSerializer.Serialize(first) + "\n" + JsonSerializer.Serialize(edited) + "\n" + JsonSerializer.Serialize(other) + "\n");

        // First committed line wins, matching the rule that entries are never edited in place.
        foreach (var recovered in new[] { Open(), Open() })
        {
            Assert.Equal(new RecoveryReport(0, 0, 0, 1, 0, 0), recovered.Recovery);
            Assert.Equal(2, recovered.TodayCount);
            Assert.Equal(new[] { other.Id, first.Id }, recovered.TopToday().Select(row => row.Entry.Id));
            Assert.Equal(100, recovered.TopToday()[1].Entry.Score);
        }
        var writer = Open();
        writer.Record(Entry("next", 700), Played.Trace);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 1, 0, 0), reopened.Recovery);
        Assert.Equal(3, reopened.TodayCount);
        Assert.Equal(new[] { "next", other.Id, first.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        AssertCommittedLines(first.Id, edited.Id, other.Id, "next");
    }

    [Fact] // J3 finding (fixed in P1c): AppendEvent glues a new event to an unterminated event tail.
    public void Torn_event_tail_does_not_consume_the_next_appended_event()
    {
        Prepare(Entry("run", 300));
        File.WriteAllText(EventsPath, "{\"run_id\":\"run\",\"type\":\"prior\"}\n{\"run_id\":\"run\",\"type\":\"tor");

        var recovered = Open();
        recovered.AppendEvent("run", "after-crash");
        var lines = File.ReadAllLines(EventsPath);
        Assert.True(lines.Length >= 2);
        using var prior = JsonDocument.Parse(lines[0]);
        Assert.Equal("prior", prior.RootElement.GetProperty("type").GetString());
        using var appended = JsonDocument.Parse(lines[^1]);
        Assert.Equal("run", appended.RootElement.GetProperty("run_id").GetString());
        Assert.Equal("after-crash", appended.RootElement.GetProperty("type").GetString());
        Assert.Equal((byte)'\n', File.ReadAllBytes(EventsPath)[^1]);
        Assert.Equal(1, Open().TodayCount);
    }

    [Fact]
    public void Torn_event_tail_does_not_prevent_opening_the_leaderboard()
    {
        var entry = Entry("run", 300);
        Prepare(entry);
        File.WriteAllText(EventsPath, "{\"run_id\":\"run\",\"type\":\"tor");

        var recovered = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), recovered.Recovery);
        Assert.Equal(entry.Id, Assert.Single(recovered.TopToday()).Entry.Id);
    }

    [Fact] // J3 finding (fixed in P1c): A ranked out-of-range JSON number makes snapshot serialization throw on open.
    public void Ranked_out_of_range_number_is_counted_as_garbage_without_preventing_open() =>
        CheckOutOfRangeNumber(ranked: true);

    [Fact] // J3 finding (fixed in P1c): An unranked out-of-range JSON number is accepted instead of counted as garbage.
    public void Unranked_out_of_range_number_is_counted_as_garbage_without_preventing_open() =>
        CheckOutOfRangeNumber(ranked: false);

    private void CheckOutOfRangeNumber(bool ranked)
    {
        var committed = Entry("committed", 300);
        var invalid = JsonNode.Parse(JsonSerializer.Serialize(Entry("overflow", 900, ranked)))!.AsObject();
        invalid["det"] = JsonNode.Parse("1e9999");
        Prepare(committed);
        File.AppendAllText(DayPath, invalid.ToJsonString() + "\n");

        var recovered = Open();
        Assert.Equal(new RecoveryReport(0, 1, 0, 0, 0, 0), recovered.Recovery);
        Assert.Equal(1, recovered.TodayCount);
        Assert.Equal(committed.Id, Assert.Single(recovered.TopToday()).Entry.Id);
        recovered.Record(Entry("next", 400), Played.Trace);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 1, 0, 0, 0, 0), reopened.Recovery);
        Assert.Equal(2, reopened.TodayCount);
        Assert.Equal(new[] { "next", committed.Id }, reopened.TopToday().Select(row => row.Entry.Id));
    }

    [Fact]
    public void Terminated_garbage_event_does_not_consume_the_next_appended_event()
    {
        Prepare(Entry("run", 300));
        File.WriteAllBytes(EventsPath, [0xff, 0xfe, (byte)'\n']);
        var recovered = Open();
        recovered.AppendEvent("run", "after-garbage");

        var bytes = File.ReadAllBytes(EventsPath);
        Assert.Equal(new byte[] { 0xff, 0xfe, (byte)'\n' }, bytes[..3]);
        Assert.Equal((byte)'\n', bytes[^1]);
        using var appended = JsonDocument.Parse(bytes.AsMemory(3, bytes.Length - 4));
        Assert.Equal("after-garbage", appended.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, Open().TodayCount);
    }

    [Fact]
    public void Five_hundred_entries_have_deterministic_competition_ranks_across_fresh_opens()
    {
        Directory.CreateDirectory(RunsPath);
        var entries = Enumerable.Range(0, 500).Select(i => Entry(
            "run-" + i.ToString("D3", CultureInfo.InvariantCulture),
            i == 499 ? 1000 : i < 3 ? 1000 - i : 997 - ((i - 3) / 2),
            ranked: i != 499) with { EdgeMs = i % 2 }).ToArray();
        File.WriteAllText(DayPath, string.Concat(entries.Reverse().Select(entry => JsonSerializer.Serialize(entry) + "\n")));

        var first = Open();
        var second = Open();
        Assert.Equal(500, first.TodayCount);
        Assert.Equal(500, first.Recovery.MissingTraces);
        Assert.Equal(500, second.Recovery.MissingTraces);
        var firstRows = first.TopToday(500);
        var secondRows = second.TopToday(500);
        Assert.Equal(499, firstRows.Count);
        Assert.Equal(firstRows.Select(row => (row.Entry.Id, row.Entry.Score, row.Rank, row.Shared)),
            secondRows.Select(row => (row.Entry.Id, row.Entry.Score, row.Rank, row.Shared)));
        Assert.Equal(new[] { 1, 2, 3, 4, 4, 6 }, firstRows.Take(6).Select(row => row.Rank));
        Assert.Equal(new[] { false, false, false, true, true, true }, firstRows.Take(6).Select(row => row.Shared));
        Assert.Equal(new[] { "run-000", "run-001", "run-002", "run-004", "run-003", "run-006" },
            firstRows.Take(6).Select(row => row.Entry.Id));
        for (var i = 0; i < firstRows.Count; i++)
        {
            var score = firstRows[i].Entry.Score;
            Assert.Equal(1 + firstRows.Count(row => row.Entry.Score > score), firstRows[i].Rank);
            Assert.Equal(firstRows.Count(row => row.Entry.Score == score) > 1, firstRows[i].Shared);
        }
        Assert.Equal(10, first.TopToday().Count);
        Assert.Null(first.RankOf("run-499"));
    }

    [Fact]
    public void Missing_runs_directory_is_recreated_and_existing_entry_is_kept_as_missing_trace()
    {
        Directory.CreateDirectory(_directory);
        var entry = Entry("missing-trace", 300);
        File.WriteAllText(DayPath, JsonSerializer.Serialize(entry) + "\n");

        var recovered = Open();
        Assert.True(Directory.Exists(RunsPath));
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 1), recovered.Recovery);
        Assert.Equal(entry.Id, Assert.Single(recovered.TopToday()).Entry.Id);
        var next = Entry("next", 400);
        recovered.Record(next, Played.Trace);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 1), reopened.Recovery);
        Assert.Equal(new[] { next.Id, entry.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        AssertCommittedLines(entry.Id, next.Id);
    }

    [Fact]
    public void Orphan_move_does_not_overwrite_existing_orphan_and_is_idempotent()
    {
        Prepare(Entry("committed", 300));
        var orphanDir = Path.Combine(RunsPath, "orphans");
        Directory.CreateDirectory(orphanDir);
        File.WriteAllText(Path.Combine(orphanDir, "orphan.json"), "older trace");
        File.WriteAllText(Path.Combine(RunsPath, "orphan.json"), "newer trace");

        var recovered = Open();
        Assert.Equal(1, recovered.Recovery.OrphanTraces);
        Assert.Equal("older trace", File.ReadAllText(Path.Combine(orphanDir, "orphan.json")));
        Assert.Equal("newer trace", File.ReadAllText(Path.Combine(orphanDir, "orphan-1.json")));
        Assert.False(File.Exists(Path.Combine(RunsPath, "orphan.json")));
        recovered.Record(Entry("next", 400), Played.Trace);
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), Open().Recovery);
        AssertCommittedLines("committed", "next");
    }

    [Fact]
    public void Recovery_preserves_archived_day_and_its_trace_when_today_has_a_torn_tail()
    {
        var today = Entry("today", 300);
        var archived = Entry("archived", 900) with { Ts = Now.AddDays(-1) };
        Prepare(today);
        WriteTrace(archived.Id);
        var archiveDir = Path.Combine(_directory, "archive");
        Directory.CreateDirectory(archiveDir);
        var archivePath = Path.Combine(archiveDir, "day-2026-12-18.jsonl");
        var archivedBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(archived) + "\n{\"partial\":");
        File.WriteAllBytes(archivePath, archivedBytes);
        File.AppendAllText(DayPath, "{\"partial\":");

        var recovered = Open();
        Assert.Equal(new RecoveryReport(1, 0, 0, 0, 0, 0), recovered.Recovery);
        Assert.Equal(today.Id, Assert.Single(recovered.TopToday()).Entry.Id);
        Assert.Equal(archivedBytes, File.ReadAllBytes(archivePath));
        Assert.True(File.Exists(Path.Combine(RunsPath, archived.Id + ".json")));
        recovered.Record(Entry("next", 400), Played.Trace);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), reopened.Recovery);
        Assert.Equal(new[] { "next", today.Id }, reopened.TopToday().Select(row => row.Entry.Id));
        Assert.Equal(archivedBytes, File.ReadAllBytes(archivePath));
        Assert.True(File.Exists(Path.Combine(RunsPath, archived.Id + ".json")));
        AssertCommittedLines(today.Id, "next");
    }

    [Fact]
    public void Trace_write_failure_before_rename_does_not_commit_a_leaderboard_entry()
    {
        Prepare(Entry("committed", 300));
        var store = Open();
        var next = Entry("next", 400);
        Directory.CreateDirectory(Path.Combine(RunsPath, next.Id + ".json.tmp"));

        var error = Record.Exception(() => store.Record(next, Played.Trace));
        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected error: {error}");
        Assert.False(File.Exists(Path.Combine(RunsPath, next.Id + ".json")));
        Assert.Equal(1, store.TodayCount);
        var reopened = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), reopened.Recovery);
        AssertCommittedLines("committed");
    }

    [Fact]
    public void Snapshot_write_failure_after_log_commit_preserves_entry_and_trace_on_restart()
    {
        Prepare(Entry("committed", 300));
        var store = Open();
        var next = Entry("next", 400);
        Directory.CreateDirectory(SnapshotPath + ".tmp");

        var error = Record.Exception(() => store.Record(next, Played.Trace));
        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected error: {error}");
        Assert.True(File.Exists(Path.Combine(RunsPath, next.Id + ".json")));
        AssertCommittedLines("committed", next.Id);
        Directory.Delete(SnapshotPath + ".tmp");
        var recovered = Open();
        Assert.Equal(new RecoveryReport(0, 0, 0, 0, 0, 0), recovered.Recovery);
        Assert.Equal(2, recovered.TodayCount);
        Assert.Equal(new[] { next.Id, "committed" }, recovered.TopToday().Select(row => row.Entry.Id));
        using var snapshot = JsonDocument.Parse(File.ReadAllText(SnapshotPath));
        Assert.Equal(2, snapshot.RootElement.GetProperty("count").GetInt32());
    }

    private void AssertCommittedLines(params string[] ids)
    {
        var bytes = File.ReadAllBytes(DayPath);
        Assert.NotEmpty(bytes);
        Assert.Equal((byte)'\n', bytes[^1]);
        var lines = File.ReadAllLines(DayPath);
        Assert.Equal(ids.Length, lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var entry = JsonSerializer.Deserialize<LeaderboardEntry>(lines[i]);
            Assert.NotNull(entry);
            Assert.Equal(ids[i], entry.Id);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }
}