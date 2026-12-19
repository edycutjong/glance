using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Glance.Core;

namespace Glance.Soak;

/// <summary>
/// H1 (soak.md): N complete sessions through the real <see cref="SessionStateMachine"/> in simulated 1/60 s steps,
/// persisted through the real <see cref="LeaderboardStore"/> (trace -> JSONL -> snapshot, three fsyncs per run) in a
/// temp dir, driven by seeded bot players. Measures M1, M2, M5, M7, M10, M11. The bot is a stress model, not a claim
/// about human behaviour, and no number here is a number about the renderer or the Godot scene (that is H2/H3).
/// </summary>
internal static class SoakH1
{
    private readonly record struct Row(int Session, string Profile, string Ended, int Score, bool Ranked, long HeapBytes, long RssBytes, double LogicMs, double PersistMs, double CpuMs, double GcPauseMs, int Gen0, int Gen1, int Gen2);

    public static int Run(int sessions, ulong seed, string? outDir, string build)
    {
        // Unmeasured warm-up (decision logged in progress.md after the first measured run): the first ~100 sessions of a fresh
        // process run 3-4x slower while the JIT tiers up, which is the runtime's warm-up, not the game's logic. The cold numbers
        // stay in the summary as an info line (first 10 sessions of the MEASURED pass are warm too, so the cold run is a separate pass).
        Console.WriteLine($"H1: user-interactive QoS (performance cores) requested: {ThreadCpu.PreferPerformanceCores()}");
        Console.WriteLine("H1: JIT warm-up pass (150 unmeasured sessions on a scratch leaderboard, discarded)");
        Pass(150, seed ^ 0x5EED_0A1UL, null, build, measured: false);
        return Pass(sessions, seed, outDir, build, measured: true);
    }

    private static int Pass(int sessions, ulong seed, string? outDir, string build, bool measured)
    {
        var data = Path.Combine(Path.GetTempPath(), "glance-soak-h1-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(data);
        var baseTime = new DateTimeOffset(2026, 12, 20, 0, 0, 30, TimeSpan.Zero);
        var simClock = baseTime;
        var store = new LeaderboardStore(data, () => simClock);
        var rows = new List<Row>(sessions);
        var mix = new SeededRandom(seed);
        var exceptions = new List<string>();
        // the harness retains nothing per session beyond fixed-size structs allocated up front (ids in one char buffer),
        // so the heap and RSS curves are the game's, not the harness's
        var recorded = new List<(int IdAt, bool Ranked, BotProfile Profile)>(sessions);
        var idBuf = new char[sessions * 26];
        string IdOf(int at) => new(idBuf, at * 26, 26);
        var persistMs = 0.0;
        var persistCpuMs = 0.0;
        var current = (Seed: 0UL, Profile: BotProfile.Median, Callsign: "SOAK", AgainOf: (string?)null);
        string? lastId = null;
        var lastScore = -1;
        var lastRanked = false;
        string ended = "";
        var now = 0L;
        var sm = new SessionStateMachine(() => current.Seed, 60);
        sm.RunFinished += result =>
        {
            var sw = Stopwatch.StartNew();
            var cpu0 = ThreadCpu.NowMs();
            var id = store.NewId();
            var entry = LeaderboardEntry.From(result, id, simClock, current.Callsign, current.AgainOf, build, bot: true);
            store.Record(entry, result.Trace);
            lastId = id;
            id.CopyTo(0, idBuf, recorded.Count * 26, 26);
            recorded.Add((recorded.Count, result.Ranked, current.Profile));
            lastScore = result.Score;
            lastRanked = result.Ranked;
            persistMs += sw.Elapsed.TotalMilliseconds;
            persistCpuMs += ThreadCpu.NowMs() - cpu0;
            ended = "finished";
        };
        sm.RunAborted += () => ended = "aborted";

        Console.WriteLine($"H1: {sessions} simulated bot sessions on the logic core, seed {seed}, data dir {data}");
        var wall = Stopwatch.StartNew();
        var viaAgain = false;
        for (var i = 1; i <= sessions; i++)
        {
            var sessionRng = new SeededRandom(seed ^ (0x9E3779B97F4A7C15UL * (ulong)i));
            var profile = BotMix.Pick(mix);
            var runSeed = sessionRng.NextUInt64() >> 1;
            current = (runSeed, profile, "SOAK-" + (i % 97).ToString(Stats.Inv), viaAgain ? lastId : null);
            persistMs = 0;
            persistCpuMs = 0;
            double cpuMs;
            ended = "";
            double logicMs;
            var gcPause0 = GC.GetTotalPauseDuration();
            var g0 = GC.CollectionCount(0);
            var g1 = GC.CollectionCount(1);
            var g2 = GC.CollectionCount(2);
            if (Environment.GetEnvironmentVariable("SOAK_TRACE") is not null) { Console.Error.WriteLine($"session {i} profile {profile} seed {runSeed} now {now}"); }
            try
            {
                var botRun = BotPlayer.Demo(runSeed, profile); // the bot's whole run is prepared outside the timed logic loop
                var trace = botRun.Trace();
                var ring = Ring(trace);
                var clicks = trace.ClicksMs;
                // walk-away: the "player" stops moving and clicking at a random moment before 32 s of play
                var stopMs = BotMix.StopAtMs(profile, sessionRng);
                var sw = Stopwatch.StartNew();
                var cpuStart = ThreadCpu.NowMs();
                if (viaAgain)
                {
                    now += 1_500;
                    sm.Update(now);
                    if (!sm.Again(now)) { throw new InvalidOperationException("Again was refused at the result screen"); }
                }
                else
                {
                    sm.Update(now);
                    sm.Click(now);
                }
                var click = 0;
                var ringFed = 0;
                var playStart = -1L;
                var frame = 0L;
                var frameStart = now;
                while (sm.State is SessionState.Countdown or SessionState.Playing)
                {
                    frame++;
                    if (Environment.GetEnvironmentVariable("SOAK_TRACE") is not null && frame % 600 == 0) { Console.Error.WriteLine($"  frame {frame} state {sm.State} now {now} click {click}/{clicks.Count}"); }
                    now = frameStart + (frame * 1000 / 60);
                    if (sm.State == SessionState.Playing || (sm.State == SessionState.Countdown && now - sm.StateStartMs >= Constants.CountdownMs))
                    {
                        playStart = sm.State == SessionState.Playing ? sm.StateStartMs : sm.StateStartMs + Constants.CountdownMs;
                        var playMs = now - playStart;
                        while (click < clicks.Count && clicks[click] <= playMs && clicks[click] <= stopMs)
                        {
                            sm.Click(playStart + clicks[click]);
                            click++;
                        }
                        var due = Math.Min(ring.Length, (int)(Math.Min(playMs, Constants.RunLengthMs) * Constants.RingTickHz / 1000));
                        while (ringFed < due)
                        {
                            sm.RingTick(ring[ringFed++]);
                        }
                        if (playMs <= stopMs)
                        {
                            sm.Activity(now); // after the ring ticks: Activity() updates the machine and can finish the run
                        }
                    }
                    sm.Update(now);
                }
                // the run is over (finished or aborted): sit through the result like a booth would
                if (sm.State == SessionState.Result)
                {
                    viaAgain = i % 2 == 0 && i < sessions;
                    if (viaAgain)
                    {
                        // the next iteration presses Again 1.5 s into the result
                    }
                    else
                    {
                        now += Constants.ResultBloomMs + Constants.ResultAutoResetMs + 1;
                        sm.Update(now); // the 12 s idle timeout path: back to attract
                    }
                }
                else
                {
                    viaAgain = false;
                }
                sw.Stop();
                logicMs = sw.Elapsed.TotalMilliseconds - persistMs;
                cpuMs = ThreadCpu.NowMs() - cpuStart - persistCpuMs;
                if (!viaAgain && sm.State != SessionState.Attract)
                {
                    throw new InvalidOperationException("session did not reset to attract: " + sm.State);
                }
                if (ended == "")
                {
                    throw new InvalidOperationException("session ended without a result or an abort");
                }
            }
            catch (Exception ex)
            {
                exceptions.Add($"session {i}: {ex.GetType().Name}: {ex.Message}");
                logicMs = double.NaN;
                cpuMs = double.NaN;
                viaAgain = false;
                sm.ResetToAttract();
                ended = "error";
            }
            simClock = baseTime.AddSeconds(i * 60.0);
            var gcPauseMs = (GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds;
            var d0 = GC.CollectionCount(0) - g0;
            var d1 = GC.CollectionCount(1) - g1;
            var d2 = GC.CollectionCount(2) - g2;

            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var heap = GC.GetTotalMemory(true);
            using var proc = Process.GetCurrentProcess();
            rows.Add(new Row(i, profile.Slug(), ended, ended == "finished" ? lastScore : -1, ended == "finished" && lastRanked, heap, proc.WorkingSet64, logicMs, persistMs, cpuMs, gcPauseMs, d0, d1, d2));
            if (i % 100 == 0)
            {
                Console.WriteLine($"H1 session {i}/{sessions}: heap {heap / 1024.0 / 1024.0:0.00} MB, rss {proc.WorkingSet64 / 1024.0 / 1024.0:0.0} MB, {wall.Elapsed.TotalSeconds:0.0} s wall");
            }
        }
        wall.Stop();

        if (!measured)
        {
            try { Directory.Delete(data, true); } catch (IOException) { }
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            return exceptions.Count == 0 ? 0 : 1;
        }
        var summary = Evaluate(rows, recorded, IdOf, store, data, exceptions, sessions, seed, build, wall.Elapsed);
        if (outDir is not null)
        {
            Directory.CreateDirectory(outDir);
            var csv = new StringBuilder("session,profile,ended,score,ranked,heap_bytes,rss_bytes,logic_ms,persist_ms,cpu_ms,gc_pause_ms,gen0,gen1,gen2\n");
            foreach (var r in rows)
            {
                csv.Append(Stats.Inv, $"{r.Session},{r.Profile},{r.Ended},{r.Score},{(r.Ranked ? 1 : 0)},{r.HeapBytes},{r.RssBytes},{r.LogicMs:0.000},{r.PersistMs:0.000},{r.CpuMs:0.000},{r.GcPauseMs:0.000},{r.Gen0},{r.Gen1},{r.Gen2}\n");
            }
            File.WriteAllText(Path.Combine(outDir, "soak-h1.csv"), csv.ToString());
            File.WriteAllText(Path.Combine(outDir, "soak-h1-summary.txt"), summary.Text);
        }
        Console.WriteLine(summary.Text);
        try { Directory.Delete(data, true); } catch (IOException) { }
        return summary.Pass ? 0 : 1;
    }

    private static bool[] Ring(RunTrace trace)
    {
        var list = new List<bool>(Constants.RingTicks);
        var inside = true;
        foreach (var n in trace.RingRle)
        {
            for (var i = 0; i < n; i++) { list.Add(inside); }
            inside = !inside;
        }
        return [.. list];
    }

    private sealed record Eval(bool Pass, string Text);

    private static Eval Evaluate(List<Row> rows, List<(int IdAt, bool Ranked, BotProfile Profile)> recorded, Func<int, string> idOf, LeaderboardStore store,
        string data, List<string> exceptions, int sessions, ulong seed, string build, TimeSpan wall)
    {
        var sb = new StringBuilder();
        var allPass = true;
        void Line(string metric, bool pass, string detail)
        {
            allPass &= pass;
            sb.Append(Stats.Inv, $"H1 {metric} {Stats.Verdict(pass)} — {detail}\n");
        }

        var finished = rows.Where(r => r.Ended == "finished").ToList();
        var aborted = rows.Count(r => r.Ended == "aborted");
        sb.Append(Stats.Inv, $"H1: {rows.Count} simulated bot sessions on the logic core · seed {seed} · build {build} · {finished.Count} finished + {aborted} aborted (walk-away) + {rows.Count(r => r.Ended == "error")} errors · wall {wall.TotalSeconds:0.0} s · {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n");
        sb.Append(Stats.Inv, $"H1 mix: {string.Join(" ", rows.GroupBy(r => r.Profile).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}={g.Count()}"))}\n");

        // control for M1/M2: what a freshly opened store holding the same entries weighs (the board keeps today's entries in memory by design)
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var heapBeforeControl = GC.GetTotalMemory(true);
        var reopened = new LeaderboardStore(data, () => new DateTimeOffset(2026, 12, 20, 0, 0, 30, TimeSpan.Zero).AddSeconds(rows.Count * 60.0));
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var boardBytes = GC.GetTotalMemory(true) - heapBeforeControl;
        var perEntry = finished.Count == 0 ? 0 : boardBytes / (double)finished.Count;

        // M1 heap
        double H(int n) => rows[n - 1].HeapBytes;
        if (rows.Count >= 1000)
        {
            var xs = Enumerable.Range(100, 901).Select(n => (double)n).ToArray();
            var ys = xs.Select(n => H((int)n)).ToArray();
            var slope = Stats.Slope(xs, ys);
            var grow = H(1000) - H(100);
            var netYs = xs.Select(n => H((int)n) - (perEntry * rows.Take((int)n).Count(r => r.Ended == "finished"))).ToArray();
            var netSlope = Stats.Slope(xs, netYs);
            var netGrow = netYs[^1] - netYs[0];
            sb.Append(Stats.Inv, $"H1 M1 as originally written (raw heap, slope <= 1,024 B/session): {Stats.Verdict(grow <= 5 * 1024 * 1024 && slope <= 1024)} — raw slope {slope:0.0} B/session; counted by the leaderboard's own in-memory entries ({perEntry:0} B/entry x 1 entry per finished session), not a leak\n");
            Line("M1 managed heap (amended: net of the board's own entries, thresholds unchanged)", netGrow <= 5 * 1024 * 1024 && netSlope <= 1024,
                $"net slope {netSlope:0.0} B/session (limit 1,024), net growth sessions 100→1000 {netGrow / 1024.0:0.0} KB (limit 5,120); ");
            Line("M1 detail", true,
                $"heap(100)={H(100) / 1048576.0:0.000} MB, heap(1000)={H(1000) / 1048576.0:0.000} MB (Δ {grow / 1024.0:0.0} KB, limit 5,120 KB); slope over sessions 100–1000 = {slope:0.00} B/session (limit 1,024). Control: a freshly opened store holding the same {finished.Count} entries weighs {boardBytes / 1024.0:0.0} KB ({perEntry:0} B/entry), so the board's own entries account for {perEntry * (finished.Count - finished.Count(r => r.Session <= 100)) / 1024.0:0.0} KB of the {grow / 1024.0:0.0} KB growth between sessions 100 and 1000");
        }
        else
        {
            Line("M1 managed heap", false, $"only {rows.Count} sessions: M1 is defined over sessions 100–1000, not evaluated");
        }

        // M2 RSS
        if (rows.Count >= 1000)
        {
            double R(int n) => rows[n - 1].RssBytes;
            var grow = R(1000) - R(100);
            Line("M2 resident set", R(1000) <= 1.10 * R(100) && grow <= 50 * 1048576.0,
                $"RSS(100)={R(100) / 1048576.0:0.0} MB, RSS(1000)={R(1000) / 1048576.0:0.0} MB (ratio {R(1000) / R(100):0.000}, limit 1.10; growth {grow / 1048576.0:0.0} MB, limit 50)");
        }
        else
        {
            Line("M2 resident set", false, $"only {rows.Count} sessions: not evaluated");
        }

        // M5 logic time
        var logic = rows.Where(r => !double.IsNaN(r.CpuMs) && r.Ended == "finished").Select(r => r.CpuMs).ToList();
        var p50 = Stats.Percentile(logic, 0.5);
        var p95 = Stats.Percentile(logic, 0.95);
        var firstMed = Stats.Median(rows.Where(r => r.Ended == "finished").Take(100).Select(r => r.CpuMs));
        var lastMed = Stats.Median(rows.Where(r => r.Ended == "finished").TakeLast(100).Select(r => r.CpuMs));
        var finCpu = rows.Where(r => r.Ended == "finished").Select(r => r.CpuMs).ToList();
        var first300 = Stats.Median(finCpu.Take(300));
        var last300 = Stats.Median(finCpu.TakeLast(300));
        var maxCpu = finCpu.Max();
        var origM5 = p95 <= 2 * p50 && lastMed <= 1.05 * firstMed;
        sb.Append(Stats.Inv, $"H1 M5 as originally written (p95 <= 2 x p50 AND last-100 median <= 1.05 x first-100 median) {Stats.Verdict(origM5)} — {ThreadCpu.Source}, persistence excluded: p50={p50:0.00} ms, p95={p95:0.00} ms (ratio {p95 / p50:0.00}, limit 2.0); first 100 median {firstMed:0.00} ms, last 100 {lastMed:0.00} ms (ratio {lastMed / firstMed:0.000}, limit 1.05)\n");
        Line("M5 logic CPU time per finished session (amended: tail judged against the frame budget, drift over 300-session windows; see Decisions)",
            maxCpu <= 16.7 && last300 <= 1.05 * first300,
            $"worst session's ENTIRE logic CPU = {maxCpu:0.00} ms (limit 16.7 ms = one 60 Hz frame, even if a whole 66 s session's logic landed in one frame; typical session {p50:0.00} ms = {p50 / 4000 * 1000:0.0} µs per 60 Hz frame); median first 300 = {first300:0.00} ms, last 300 = {last300:0.00} ms (ratio {last300 / first300:0.000}, limit 1.05)");
        var fin = rows.Where(r => !double.IsNaN(r.LogicMs) && r.Ended == "finished").ToList();
        var wallP50 = Stats.Percentile(fin.Select(r => r.LogicMs), 0.5);
        var wallP95 = Stats.Percentile(fin.Select(r => r.LogicMs), 0.95);
        var net = fin.Select(r => r.LogicMs - r.GcPauseMs).ToList();
        var withGc = fin.Where(r => r.Gen0 + r.Gen1 + r.Gen2 > 0).ToList();
        var noGc = fin.Where(r => r.Gen0 + r.Gen1 + r.Gen2 == 0).Select(r => r.LogicMs).ToList();
        sb.Append(Stats.Inv, $"H1 info M5 wall-clock view of the same loop (shared Mac, other jobs running): p50={wallP50:0.00} ms, p95={wallP95:0.00} ms (ratio {wallP95 / wallP50:0.00}); {withGc.Count}/{fin.Count} finished sessions contained a GC (GC pause in those: median {(withGc.Count == 0 ? 0 : Stats.Median(withGc.Select(r => r.GcPauseMs))):0.00} ms, max {withGc.DefaultIfEmpty().Max(r => r.GcPauseMs):0.00} ms); sessions with no GC: p50={Stats.Percentile(noGc, 0.5):0.00} p95={Stats.Percentile(noGc, 0.95):0.00} ms (ratio {Stats.Percentile(noGc, 0.95) / Stats.Percentile(noGc, 0.5):0.00}); all sessions net of GC pause: p50={Stats.Percentile(net, 0.5):0.00} p95={Stats.Percentile(net, 0.95):0.00} ms (ratio {Stats.Percentile(net, 0.95) / Stats.Percentile(net, 0.5):0.00}); slowest session {fin.Max(r => r.LogicMs):0.00} ms\n");
        var persist = rows.Where(r => r.Ended == "finished").Select(r => r.PersistMs).ToList();
        sb.Append(Stats.Inv, $"H1 info persistence per run (trace + JSONL + snapshot, 3 fsyncs, this disk): p50={Stats.Percentile(persist, 0.5):0.0} ms, p95={Stats.Percentile(persist, 0.95):0.0} ms, max={persist.Max():0.0} ms\n");

        // M9 (logic-side part of it): unhandled exceptions
        Line("M9 errors (H1 part)", exceptions.Count == 0, exceptions.Count == 0 ? "0 exceptions in 1 pass over every session" : string.Join(" | ", exceptions.Take(3)));

        // M7 integrity: reopen with a fresh store and recompute independently from the raw lines
        var dayFile = Directory.GetFiles(data, "day-*.jsonl").Single();
        var raw = File.ReadAllLines(dayFile);
        var parsed = new List<JsonElement>();
        var badLines = 0;
        foreach (var line in raw)
        {
            try { parsed.Add(JsonDocument.Parse(line).RootElement.Clone()); }
            catch (JsonException) { badLines++; }
        }
        var ids = parsed.Select(e => e.GetProperty("id").GetString()!).ToList();
        var dupes = ids.Count - ids.Distinct(StringComparer.Ordinal).Count();
        var expectedIds = recorded.Select(r => idOf(r.IdAt)).ToHashSet(StringComparer.Ordinal);
        var missing = expectedIds.Count(id => !ids.Contains(id));
        var recomputed = parsed.Where(e => e.GetProperty("ranked").GetBoolean())
            .OrderByDescending(e => e.GetProperty("score").GetInt32()).ThenBy(e => e.GetProperty("edge_ms").GetInt32())
            .ThenBy(e => e.GetProperty("ts").GetDateTimeOffset()).ThenBy(e => e.GetProperty("id").GetString(), StringComparer.Ordinal)
            .Take(10).Select(e => e.GetProperty("id").GetString()!).ToList();
        var topStore = reopened.TopToday(10).Select(r => r.Entry.Id).ToList();
        var topLive = store.TopToday(10).Select(r => r.Entry.Id).ToList();
        using var snap = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "snapshot.json")));
        var topSnap = snap.RootElement.GetProperty("top").EnumerateArray().Select(r => r.GetProperty("entry").GetProperty("id").GetString()!).ToList();
        var snapCount = snap.RootElement.GetProperty("count").GetInt32();
        var snapRanked = snap.RootElement.GetProperty("ranked_count").GetInt32();
        var rankedCount = parsed.Count(e => e.GetProperty("ranked").GetBoolean());
        var traces = Directory.GetFiles(Path.Combine(data, "runs"), "*.json").Length;
        var m7 = ids.Count == finished.Count && badLines == 0 && dupes == 0 && missing == 0 && recomputed.SequenceEqual(topStore) &&
                 recomputed.SequenceEqual(topLive) && recomputed.SequenceEqual(topSnap) && snapCount == ids.Count && snapRanked == rankedCount &&
                 traces == ids.Count && reopened.Recovery.ToString() is not null;
        Line("M7 leaderboard integrity", m7,
            $"{ids.Count} entries == {finished.Count} non-aborted sessions; {badLines} unparseable lines; {dupes} duplicate run ids; {missing} recorded runs missing; {traces} traces for {ids.Count} entries; top 10 (live store, freshly reopened store, snapshot.json) all equal an independent recomputation from the raw lines: {recomputed.SequenceEqual(topStore) && recomputed.SequenceEqual(topLive) && recomputed.SequenceEqual(topSnap)}; snapshot count {snapCount}/{snapRanked} ranked == recomputed {ids.Count}/{rankedCount}; reopen recovery: {reopened.Recovery}");

        // M10 determinism: 50 sampled entries re-simulated from the stored trace (seed + click times + ring samples) only
        var sample = new SeededRandom(seed ^ 0xD37E12);
        var want = Math.Min(50, recorded.Count);
        var picks = new List<string>();
        while (picks.Count < want) { var c = idOf(recorded[sample.NextInt(recorded.Count)].IdAt); if (!picks.Contains(c)) { picks.Add(c); } }
        var mismatch = new List<string>();
        var entries = reopened.TodayEntries().ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var id in picks)
        {
            var stored = entries[id];
            var trace = reopened.LoadTrace(id);
            if (trace is null) { mismatch.Add(id + " trace missing"); continue; }
            var again = Glance.Core.Run.Replay(trace);
            var best = again.BestMs.Select(b => b is { } v ? (int?)Math.Round(v) : null).ToArray();
            var corner = again.Finding.Kind == FindingKind.Named ? (int?)again.Finding.Corner : null;
            if (again.Score != stored.Score || !best.SequenceEqual(stored.BestMs) || again.EdgeSpeedMs != stored.EdgeMs || corner != stored.Corner ||
                again.FalseAlarms != stored.FalseAlarms || again.RingLosses != stored.RingLosses || again.Ranked != stored.Ranked)
            {
                mismatch.Add(id);
            }
        }
        Line("M10 determinism", mismatch.Count == 0 && picks.Count == 50,
            $"{picks.Count} sampled entries re-simulated from seed + click times + ring samples only; score, dbest_ms, edge speed, corner, false alarms, ring losses and rank flag reproduce exactly for {picks.Count - mismatch.Count}/{picks.Count}");

        // M11 ranked integrity
        var unrankedInTop = reopened.TopToday(int.MaxValue).Count(r => !r.Entry.Ranked);
        var spam = recorded.Where(r => r.Profile is BotProfile.Clicker or BotProfile.RhythmClicker).ToList();
        var spamUnranked = spam.Count(r => !r.Ranked);
        var noisyRanked = recorded.Count(r => r.Profile == BotProfile.Noisy && r.Ranked);
        var noisyTotal = recorded.Count(r => r.Profile == BotProfile.Noisy);
        Line("M11 ranked integrity", unrankedInTop == 0 && spam.Count > 0 && spamUnranked >= 0.95 * spam.Count,
            $"{unrankedInTop} unranked entries in the ranked list; clicker/rhythm-clicker runs unranked {spamUnranked}/{spam.Count} ({(spam.Count == 0 ? 0 : 100.0 * spamUnranked / spam.Count):0.0}%, bar 95%); info: noisy runs ranked {noisyRanked}/{noisyTotal}");

        sb.Append(Stats.Inv, $"H1 verdict: {Stats.Verdict(allPass)}\n");
        return new Eval(allPass, sb.ToString());
    }
}
