using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Glance.Core;

/// <summary>Problems encountered on opening the current day; missing traces do not remove entries.</summary>
public sealed record RecoveryReport(
    int TruncatedLines,
    int GarbageLines,
    int WrongVersionLines,
    int DuplicateIds,
    int OrphanTraces,
    int MissingTraces);

/// <summary>Competition rank: tied scores share a rank and consume their positions.</summary>
public sealed record RankedLeaderboardEntry(LeaderboardEntry Entry, int Rank, bool Shared);

public interface ILeaderboardStore
{
    RecoveryReport Recovery { get; }
    int TodayCount { get; }
    LeaderboardEntry? BestToday { get; }
    IReadOnlyCollection<string> UsedCallsigns { get; }
    IReadOnlyList<RankedLeaderboardEntry> TopToday(int count = 10);
    (int Rank, int Total)? RankOf(string id);
    void Record(LeaderboardEntry entry, RunTrace trace);
    void AppendEvent(string runId, string type, long? tMs = null, object? value = null, long? skipMs = null);
    void ArchiveDay();
    string NewId();
    /// <summary>All of today's entries in write order (callsign rerolls folded in), for the CSV export.</summary>
    IReadOnlyList<LeaderboardEntry> TodayEntries();
    /// <summary>The stored input trace of a run, or null when it is missing or unreadable.</summary>
    RunTrace? LoadTrace(string id);
    /// <summary>Records a one-time callsign reroll as a later fact (events.jsonl); the JSONL entry is never edited.</summary>
    void RerollCallsign(string runId, string callsign);
}

/// <summary>
/// Offline, single-writer store. One instance serializes its operations; multiple instances must not write
/// the same directory concurrently. The JSONL log is authoritative and a newline commits each entry.
/// </summary>
public sealed class LeaderboardStore : ILeaderboardStore
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _runs;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SeededRandom? _random;
    private readonly List<LeaderboardEntry> _entries = [];
    private readonly HashSet<string> _reservedIds = new(StringComparer.Ordinal);
    /// <summary>Callsigns rerolled away today: still "used", so the deck never hands them to someone else.</summary>
    private readonly HashSet<string> _retiredCallsigns = new(StringComparer.Ordinal);
    private DateOnly _day;
    private bool _dayLoaded;
    private long _lastIdMs = -1;
    private readonly byte[] _randomPart = new byte[10];

    public LeaderboardStore(string directory, Func<DateTimeOffset> clock, SeededRandom? random = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(clock);
        _directory = directory;
        _runs = Path.Combine(directory, "runs");
        _clock = clock;
        _random = random;
        Directory.CreateDirectory(_directory);
        Directory.CreateDirectory(_runs);
        _day = DateOnly.FromDateTime(_clock().DateTime);
        Recovery = LoadDay();
        _dayLoaded = true;
    }

    public RecoveryReport Recovery { get; private set; }

    /// <summary>
    /// Crash-injection seam for the soak's H4 harness only (soak.md M8): called at each named write stage so a parent
    /// process can <c>kill -9</c> this one at exactly that point. Null in the game and in every other caller.
    /// </summary>
    public Action<string>? StageHook { get; set; }

    /// <summary>The directory this store reads and writes.</summary>
    public string DataDirectory => _directory;

    public int TodayCount
    {
        get { lock (_gate) { EnsureDay(); return _entries.Count; } }
    }

    /// <summary>
    /// Today's top ranked entry. The attract screen reads this every frame, so it is one pass over the entries
    /// (same order as <see cref="TopToday"/>: score, then edge speed, then time, then id) with no sort and no rank objects.
    /// </summary>
    public LeaderboardEntry? BestToday
    {
        get
        {
            lock (_gate)
            {
                EnsureDay();
                LeaderboardEntry? best = null;
                foreach (var e in _entries)
                {
                    if (e.Ranked && (best is null || Precedes(e, best))) { best = e; }
                }
                return best is null ? null : CopyEntry(best);
            }
        }
    }

    private static bool Precedes(LeaderboardEntry a, LeaderboardEntry b)
    {
        if (a.Score != b.Score) { return a.Score > b.Score; }
        if (a.EdgeMs != b.EdgeMs) { return a.EdgeMs < b.EdgeMs; }
        if (a.Ts != b.Ts) { return a.Ts < b.Ts; }
        return string.CompareOrdinal(a.Id, b.Id) < 0;
    }

    public IReadOnlyCollection<string> UsedCallsigns
    {
        get { lock (_gate) { EnsureDay(); return _entries.Select(e => e.Callsign).Concat(_retiredCallsigns).Distinct(StringComparer.Ordinal).ToArray(); } }
    }

    public IReadOnlyList<RankedLeaderboardEntry> TopToday(int count = 10)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_gate)
        {
            EnsureDay();
            return RankedEntries().Take(count).Select(row => row with { Entry = CopyEntry(row.Entry) }).ToArray();
        }
    }

    public (int Rank, int Total)? RankOf(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (_gate)
        {
            EnsureDay();
            var ranked = RankedEntries();
            var found = ranked.FirstOrDefault(e => string.Equals(e.Entry.Id, id, StringComparison.Ordinal));
            return found is null ? null : (found.Rank, ranked.Count);
        }
    }

    public void Record(LeaderboardEntry entry, RunTrace trace)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(trace);
        ValidateId(entry.Id);
        lock (_gate)
        {
            EnsureDay();
            if (entry.Version != 1 || _reservedIds.Contains(entry.Id))
            {
                throw new ArgumentException("The entry must have version 1 and a new id.", nameof(entry));
            }
            var tracePath = TracePath(entry.Id);
            if (File.Exists(tracePath))
            {
                throw new IOException("A trace with this id already exists.");
            }
            var json = JsonSerializer.Serialize(entry, JsonOptions);
            var storedEntry = JsonSerializer.Deserialize<LeaderboardEntry>(json, JsonOptions)
                ?? throw new JsonException("Invalid leaderboard entry.");
            var line = json + "\n";
            var temporary = tracePath + ".tmp";
            WriteDurable(temporary, trace.ToJson(), StageHook, "trace-temp-mid");
            File.Move(temporary, tracePath);
            StageHook?.Invoke("trace-renamed");
            try
            {
                AppendDurable(DayPath(_day), line, StageHook, "jsonl-mid", "jsonl-pre-fsync");
            }
            catch
            {
                _dayLoaded = false;
                Recovery = LoadDay();
                _dayLoaded = true;
                throw;
            }
            _entries.Add(storedEntry);
            _reservedIds.Add(storedEntry.Id);
            WriteSnapshot();
        }
    }

    public void AppendEvent(string runId, string type, long? tMs = null, object? value = null, long? skipMs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var fields = new Dictionary<string, object>(StringComparer.Ordinal) { ["run_id"] = runId, ["type"] = type };
        if (tMs.HasValue) { fields["t_ms"] = tMs.Value; }
        if (value is not null) { fields["value"] = value; }
        if (skipMs.HasValue) { fields["skip_ms"] = skipMs.Value; }
        lock (_gate)
        {
            AppendDurable(Path.Combine(_directory, "events.jsonl"), JsonSerializer.Serialize(fields) + "\n", StageHook, "events-mid");
        }
    }

    public IReadOnlyList<LeaderboardEntry> TodayEntries()
    {
        lock (_gate)
        {
            EnsureDay();
            return _entries.Select(CopyEntry).ToArray();
        }
    }

    public RunTrace? LoadTrace(string id)
    {
        if (!IsValidId(id)) { return null; }
        var path = TracePath(id);
        try
        {
            return File.Exists(path) ? RunTrace.FromJson(File.ReadAllText(path, StrictUtf8)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or DecoderFallbackException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void RerollCallsign(string runId, string callsign)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callsign);
        lock (_gate)
        {
            EnsureDay();
            var index = _entries.FindIndex(e => string.Equals(e.Id, runId, StringComparison.Ordinal));
            if (index < 0) { throw new ArgumentException("Unknown run id.", nameof(runId)); }
            AppendEvent(runId, CallsignRerollEvent, value: callsign);
            _retiredCallsigns.Add(_entries[index].Callsign);
            _entries[index] = _entries[index] with { Callsign = callsign };
            WriteSnapshot();
        }
    }

    public const string CallsignRerollEvent = "callsign_reroll";

    public void ArchiveDay()
    {
        lock (_gate)
        {
            EnsureDay();
            var archive = Path.Combine(_directory, "archive");
            Directory.CreateDirectory(archive);
            var date = _day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var suffix = 0;
            string dayArchive;
            string snapshotArchive;
            do
            {
                var part = suffix == 0 ? "" : "-" + suffix.ToString(CultureInfo.InvariantCulture);
                dayArchive = Path.Combine(archive, "day-" + date + part + ".jsonl");
                snapshotArchive = Path.Combine(archive, "snapshot-" + date + part + ".json");
                suffix++;
            }
            while (File.Exists(dayArchive) || File.Exists(snapshotArchive));
            var dayPath = DayPath(_day);
            var snapshotPath = Path.Combine(_directory, "snapshot.json");
            if (File.Exists(dayPath)) { File.Move(dayPath, dayArchive); }
            if (File.Exists(snapshotPath)) { File.Move(snapshotPath, snapshotArchive); }
            _entries.Clear();
            WriteSnapshot();
        }
    }

    public string NewId()
    {
        lock (_gate)
        {
            var ms = _clock().ToUnixTimeMilliseconds();
            if (ms < 0 || ms > 0xFFFFFFFFFFFFL)
            {
                throw new ArgumentOutOfRangeException(nameof(_clock), "ULID timestamp must fit 48 bits.");
            }
            if (ms == _lastIdMs)
            {
                var i = _randomPart.Length - 1;
                while (i >= 0 && _randomPart[i] == byte.MaxValue) { i--; }
                if (i < 0) { throw new InvalidOperationException("ULID randomness exhausted for this millisecond."); }
                _randomPart[i]++;
                Array.Clear(_randomPart, i + 1, _randomPart.Length - i - 1);
            }
            else
            {
                FillRandom();
                _lastIdMs = ms;
            }
            Span<byte> bytes = stackalloc byte[16];
            for (var i = 5; i >= 0; i--) { bytes[i] = (byte)ms; ms >>= 8; }
            _randomPart.CopyTo(bytes[6..]);
            Span<char> text = stackalloc char[26];
            for (var i = 0; i < text.Length; i++)
            {
                var value = 0;
                for (var bit = 0; bit < 5; bit++)
                {
                    var source = (i * 5) + bit - 2;
                    value = (value << 1) | (source < 0 ? 0 : (bytes[source / 8] >> (7 - (source % 8))) & 1);
                }
                text[i] = Alphabet[value];
            }
            return new string(text);
        }
    }

    private void FillRandom()
    {
        if (_random is null)
        {
            RandomNumberGenerator.Fill(_randomPart);
            return;
        }
        for (var i = 0; i < _randomPart.Length; i += 8)
        {
            var bits = _random.NextUInt64();
            for (var j = 0; j < 8 && i + j < _randomPart.Length; j++, bits >>= 8)
            {
                _randomPart[i + j] = (byte)bits;
            }
        }
    }

    private void EnsureDay()
    {
        var today = DateOnly.FromDateTime(_clock().DateTime);
        if (today != _day || !_dayLoaded)
        {
            _day = today;
            _dayLoaded = false;
            Recovery = LoadDay();
            _dayLoaded = true;
        }
    }

    private RecoveryReport LoadDay()
    {
        _entries.Clear();
        _retiredCallsigns.Clear();
        var truncated = 0;
        var garbage = 0;
        var wrongVersion = 0;
        var duplicates = 0;
        var path = DayPath(_day);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();
            var start = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] != (byte)'\n') { continue; }
                var entry = ParseLine(bytes.AsSpan(start, i - start), out var wrong);
                start = i + 1;
                if (entry is null) { if (wrong) { wrongVersion++; } else { garbage++; } continue; }
                if (!ids.Add(entry.Id)) { duplicates++; continue; }
                _entries.Add(entry);
            }
            if (start != bytes.Length)
            {
                // Discard the uncommitted tail before a later append could make it look like a complete line.
                truncated++;
                stream.SetLength(start);
                stream.Flush(true);
            }
        }
        var missing = _entries.Count(e => !File.Exists(TracePath(e.Id)));
        var allIds = CollectHistoricalIds(ids, path);
        _reservedIds.Clear();
        _reservedIds.UnionWith(allIds);
        var orphans = 0;
        foreach (var trace in Directory.EnumerateFiles(_runs, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(trace);
            if (allIds.Contains(id)) { continue; }
            var orphanDir = Path.Combine(_runs, "orphans");
            Directory.CreateDirectory(orphanDir);
            var target = Path.Combine(orphanDir, Path.GetFileName(trace));
            var index = 1;
            while (File.Exists(target))
            {
                target = Path.Combine(orphanDir, id + "-" + index.ToString(CultureInfo.InvariantCulture) + ".json");
                index++;
            }
            File.Move(trace, target);
            orphans++;
        }
        FoldCallsignRerolls();
        EnsureSnapshot();
        return new RecoveryReport(truncated, garbage, wrongVersion, duplicates, orphans, missing);
    }

    /// <summary>Readers fold later facts over entries: the last callsign_reroll per run wins; bad lines are skipped.</summary>
    private void FoldCallsignRerolls()
    {
        var path = Path.Combine(_directory, "events.jsonl");
        if (_entries.Count == 0 || !File.Exists(path)) { return; }
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _entries.Count; i++) { byId[_entries[i].Id] = i; }
        foreach (var line in File.ReadLines(path))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                    type.GetString() == CallsignRerollEvent &&
                    root.TryGetProperty("run_id", out var run) && run.ValueKind == JsonValueKind.String &&
                    root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()) &&
                    byId.TryGetValue(run.GetString()!, out var index))
                {
                    _retiredCallsigns.Add(_entries[index].Callsign);
                    _entries[index] = _entries[index] with { Callsign = value.GetString()! };
                }
            }
            catch (JsonException)
            {
                // a torn or garbage event line is skipped; events are later facts, never required
            }
        }
    }

    private HashSet<string> CollectHistoricalIds(HashSet<string> ids, string todayPath)
    {
        var files = Directory.EnumerateFiles(_directory, "day-*.jsonl");
        var archive = Path.Combine(_directory, "archive");
        if (Directory.Exists(archive)) { files = files.Concat(Directory.EnumerateFiles(archive, "day-*.jsonl")); }
        foreach (var path in files)
        {
            if (string.Equals(path, todayPath, StringComparison.Ordinal)) { continue; }
            var bytes = File.ReadAllBytes(path);
            var start = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] != (byte)'\n') { continue; }
                var entry = ParseLine(bytes.AsSpan(start, i - start), out _);
                if (entry is not null) { ids.Add(entry.Id); }
                start = i + 1;
            }
        }
        return ids;
    }

    private static LeaderboardEntry? ParseLine(ReadOnlySpan<byte> bytes, out bool wrongVersion)
    {
        wrongVersion = false;
        try
        {
            var text = StrictUtf8.GetString(bytes);
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("v", out var version) ||
                !version.TryGetInt32(out var number)) { return null; }
            if (number != 1) { wrongVersion = true; return null; }
            var entry = JsonSerializer.Deserialize<LeaderboardEntry>(text, JsonOptions);
            if (entry is null || !IsValidId(entry.Id) || string.IsNullOrEmpty(entry.Callsign)) { return null; }
            return entry;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private List<RankedLeaderboardEntry> RankedEntries()
    {
        var ordered = _entries.Where(e => e.Ranked)
            .OrderByDescending(e => e.Score).ThenBy(e => e.EdgeMs).ThenBy(e => e.Ts)
            .ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
        var result = new List<RankedLeaderboardEntry>(ordered.Length);
        var rank = 0;
        for (var i = 0; i < ordered.Length; i++)
        {
            if (i == 0 || ordered[i].Score != ordered[i - 1].Score) { rank = i + 1; }
            var shared = (i > 0 && ordered[i].Score == ordered[i - 1].Score) ||
                (i + 1 < ordered.Length && ordered[i].Score == ordered[i + 1].Score);
            result.Add(new RankedLeaderboardEntry(ordered[i], rank, shared));
        }
        return result;
    }

    private static LeaderboardEntry CopyEntry(LeaderboardEntry entry) => entry with
    {
        BestMs = (int?[])entry.BestMs.Clone(),
        Hits = (int[])entry.Hits.Clone(),
        Shown = (int[])entry.Shown.Clone(),
        CornerCounts = entry.CornerCounts.Select(pair => (int[])pair.Clone()).ToArray(),
        Minimap = (int[])entry.Minimap.Clone(),
    };

    private sealed record Snapshot(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("day")] string Day,
        [property: JsonPropertyName("count")] int Count,
        [property: JsonPropertyName("ranked_count")] int RankedCount,
        [property: JsonPropertyName("top")] IReadOnlyList<SnapshotRow> Top);

    private sealed record SnapshotRow(
        [property: JsonPropertyName("entry")] LeaderboardEntry Entry,
        [property: JsonPropertyName("rank")] int Rank,
        [property: JsonPropertyName("shared")] bool Shared);

    private string SnapshotJson()
    {
        var ranked = RankedEntries();
        var top = ranked.Take(10).Select(e => new SnapshotRow(e.Entry, e.Rank, e.Shared)).ToArray();
        return JsonSerializer.Serialize(new Snapshot(1, _day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), _entries.Count, ranked.Count, top));
    }

    private void EnsureSnapshot()
    {
        var expected = SnapshotJson();
        var path = Path.Combine(_directory, "snapshot.json");
        try
        {
            if (File.Exists(path) && JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path)), JsonNode.Parse(expected))) { return; }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        WriteSnapshot(expected);
    }

    private void WriteSnapshot(string? json = null)
    {
        var path = Path.Combine(_directory, "snapshot.json");
        var temporary = path + ".tmp";
        WriteDurable(temporary, json ?? SnapshotJson(), StageHook, "snapshot-temp-mid", "snapshot-temp-written");
        File.Move(temporary, path, true);
    }

    private string DayPath(DateOnly day) => Path.Combine(_directory, "day-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");
    private string TracePath(string id) => Path.Combine(_runs, id + ".json");

    private static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void ValidateId(string id)
    {
        if (!IsValidId(id)) { throw new ArgumentException("Invalid run id.", nameof(id)); }
    }

    /// <summary>Writes the bytes, flushes them to the OS, then fsyncs. With a hook the write is split in two (the first
    /// half already handed to the OS) so the H4 harness can kill the process mid-write, and a pre-fsync stage fires.</summary>
    private static void WriteBytes(FileStream stream, string content, Action<string>? hook, string? midStage, string? preSyncStage)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        if (hook is not null && midStage is not null && bytes.Length > 1)
        {
            var half = bytes.Length / 2;
            stream.Write(bytes, 0, half);
            stream.Flush();
            hook(midStage);
            stream.Write(bytes, half, bytes.Length - half);
        }
        else
        {
            stream.Write(bytes);
        }
        if (hook is not null && preSyncStage is not null)
        {
            stream.Flush();
            hook(preSyncStage);
        }
        stream.Flush(true);
    }

    private static void WriteDurable(string path, string content, Action<string>? hook = null, string? midStage = null, string? preSyncStage = null)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteBytes(stream, content, hook, midStage, preSyncStage);
    }

    private static void AppendDurable(string path, string content, Action<string>? hook = null, string? midStage = null, string? preSyncStage = null)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        // a crash can leave an unterminated tail; end it first so the new line never glues onto it
        // (the torn tail then reads back as one skipped garbage line; J3 finding)
        var needsNewline = false;
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            needsNewline = stream.ReadByte() != '\n';
        }
        stream.Seek(0, SeekOrigin.End);
        if (needsNewline) { stream.WriteByte((byte)'\n'); }
        WriteBytes(stream, content, hook, midStage, preSyncStage);
    }
}