using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Glance.Core;

namespace Glance.Soak;

/// <summary>
/// H4 (soak.md M8): a child process records bot runs into one leaderboard directory and parks itself at a named write
/// stage; the parent sends SIGKILL (the OS-level equivalent of <c>kill -9</c>) while the child sits exactly there, then reopens the
/// directory with a fresh store and checks the invariants. Proves process-crash safety only: there is no power-cut test and no
/// claim of power-cut safety.
/// </summary>
internal static class CrashInjection
{
    public static readonly string[] Stages =
    [
        "trace-temp-mid", "trace-renamed", "jsonl-mid", "jsonl-pre-fsync", "snapshot-temp-mid", "snapshot-temp-written", "events-mid",
    ];

    private static readonly Dictionary<string, string> StageText = new()
    {
        ["trace-temp-mid"] = "mid-trace temp write",
        ["trace-renamed"] = "between trace rename and JSONL append",
        ["jsonl-mid"] = "mid-JSONL append",
        ["jsonl-pre-fsync"] = "between append and fsync",
        ["snapshot-temp-mid"] = "mid-snapshot temp write",
        ["snapshot-temp-written"] = "between snapshot temp write and rename",
        ["events-mid"] = "mid-events append",
    };

    /// <summary>Child: <c>--crash-child DIR STAGE ARM_AFTER SEED</c>. Records runs forever; on the ARM_AFTER-th hit of STAGE it
    /// prints "AT STAGE" and sleeps until the parent kills it.</summary>
    public static int RunChild(string dir, string stage, int armAfter, ulong seed)
    {
        var store = new LeaderboardStore(dir, () => DateTimeOffset.UtcNow);
        var hits = 0;
        store.StageHook = s =>
        {
            if (s != stage || ++hits != armAfter) { return; }
            Console.Out.WriteLine("AT " + s);
            Console.Out.Flush();
            Thread.Sleep(TimeSpan.FromSeconds(60));
        };
        for (var n = 0; ; n++)
        {
            var runSeed = seed + (ulong)n;
            var result = BotPlayer.Demo(runSeed, BotProfile.Median).Finish();
            var id = store.NewId();
            Console.Out.WriteLine("BEGIN " + id);
            Console.Out.Flush();
            store.Record(LeaderboardEntry.From(result, id, DateTimeOffset.UtcNow, "CRASH", null, "h4", bot: true), result.Trace);
            Console.Out.WriteLine("COMMITTED " + id);
            store.AppendEvent(id, "field_map_shown", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Console.Out.WriteLine("EVENT " + id);
            Console.Out.Flush();
        }
    }

    private sealed record Trial(int N, string Stage, int ArmAfter, string? InFlight, int Committed, string Outcome, string Detail, bool Ok);

    public static int RunParent(int trials, ulong seed, string? outDir, string build)
    {
        var dir = Path.Combine(Path.GetTempPath(), "glance-soak-h4-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var dll = Environment.GetCommandLineArgs()[0];
        var rng = new SeededRandom(seed ^ 0x48344834UL);
        var allCommitted = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<Trial>();
        var log = new StringBuilder();
        Console.WriteLine($"H4: {trials} kill -9 trials on one leaderboard directory, {Stages.Length} named write stages, seed {seed}, dir {dir}");
        for (var t = 1; t <= trials; t++)
        {
            var stage = Stages[(t - 1) % Stages.Length]; // round robin: every stage gets floor(trials/7) or one more
            var armAfter = rng.NextInt(1, 4);
            string? inFlight = null;
            var committedNow = new List<string>();
            var psi = new ProcessStartInfo(Environment.ProcessPath ?? "dotnet")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(dll);
            foreach (var a in new[] { "--crash-child", dir, stage, armAfter.ToString(Stats.Inv), (seed + (ulong)(t * 1000)).ToString(Stats.Inv) }) { psi.ArgumentList.Add(a); }
            using var child = Process.Start(psi)!;
            var reachedStage = false;
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline && child.StandardOutput.ReadLine() is { } line)
            {
                if (line.StartsWith("BEGIN ", StringComparison.Ordinal)) { inFlight = line[6..]; }
                else if (line.StartsWith("COMMITTED ", StringComparison.Ordinal)) { committedNow.Add(line[10..]); inFlight = null; }
                else if (line.StartsWith("AT ", StringComparison.Ordinal)) { reachedStage = true; break; }
            }
            if (!reachedStage) { Console.Error.WriteLine($"trial {t}: child never reached stage {stage}"); }
            child.Kill(true); // SIGKILL
            child.WaitForExit();
            // the COMMITTED line is printed after Record returned; if the child was killed at snapshot/events stages the in-flight run is already in the JSONL
            foreach (var c in committedNow) { allCommitted.Add(c); }

            // fresh process view: open the directory with a new store and check the invariants
            var store = new LeaderboardStore(dir, () => DateTimeOffset.UtcNow);
            var entries = store.TodayEntries().ToDictionary(e => e.Id, StringComparer.Ordinal);
            var problems = new List<string>();
            foreach (var c in allCommitted)
            {
                if (!entries.ContainsKey(c)) { problems.Add("committed run lost: " + c); }
            }
            string outcome;
            if (inFlight is null)
            {
                outcome = "no run in flight";
            }
            else if (entries.TryGetValue(inFlight, out var present))
            {
                outcome = "in-flight run wholly PRESENT";
                var trace = store.LoadTrace(inFlight);
                if (trace is null) { problems.Add("present entry has no readable trace"); }
                else if (Run.Replay(trace).Score != present.Score) { problems.Add("present entry does not replay from its trace"); }
                allCommitted.Add(inFlight); // from now on it is a committed fact and must survive every later crash
            }
            else
            {
                outcome = "in-flight run wholly ABSENT";
                if (store.RankOf(inFlight) is not null) { problems.Add("absent run is ranked"); }
            }
            var snapshotOk = SnapshotMatches(dir, store);
            if (!snapshotOk) { problems.Add("snapshot.json != recomputed top 10 after reopen"); }
            var detail = $"{StageText[stage]}; armed on hit {armAfter}; recovery {store.Recovery}; board {store.TodayCount} entries";
            var trial = new Trial(t, stage, armAfter, inFlight, committedNow.Count, outcome, detail, problems.Count == 0 && reachedStage);
            results.Add(trial);
            log.Append(Stats.Inv, $"trial {t:00} {stage,-22} {(trial.Ok ? "OK  " : "FAIL")} {outcome}; {committedNow.Count} runs committed this child; {detail}{(problems.Count == 0 ? "" : "; PROBLEMS: " + string.Join(" | ", problems))}\n");
        }

        // final pass: whole directory, independent parse
        var final = new LeaderboardStore(dir, () => DateTimeOffset.UtcNow);
        var dayFile = Directory.GetFiles(dir, "day-*.jsonl").Single();
        var lines = File.ReadAllLines(dayFile);
        var ids = new List<string>();
        var garbage = 0;
        foreach (var l in lines)
        {
            try { ids.Add(JsonDocument.Parse(l).RootElement.GetProperty("id").GetString()!); }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { garbage++; }
        }
        var dupes = ids.Count - ids.Distinct(StringComparer.Ordinal).Count();
        var lost = allCommitted.Count(c => !ids.Contains(c));
        var orphanTracesCounted = ids.Count != final.TodayCount;
        var perStage = Stages.Select(s => (Stage: s, N: results.Count(r => r.Stage == s), Ok: results.Count(r => r.Stage == s && r.Ok))).ToList();
        var allOk = results.All(r => r.Ok) && lost == 0 && dupes == 0 && !orphanTracesCounted && perStage.All(p => p.N >= 6) && results.Count >= 50;
        var sb = new StringBuilder();
        sb.Append(Stats.Inv, $"H4: {results.Count} kill -9 trials (SIGKILL at a named write stage) on one leaderboard directory · seed {seed} · build {build} · {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n");
        sb.Append("H4 scope: process-crash safety (kill -9). Not a power-cut test; no surface claims power-cut safety.\n");
        sb.Append(string.Join("\n", perStage.Select(p => $"H4 stage {p.Stage} ({StageText[p.Stage]}): {p.Ok}/{p.N} trials OK")) + "\n");
        sb.Append(Stats.Inv, $"H4 outcomes: in-flight run present {results.Count(r => r.Outcome.Contains("PRESENT"))}, absent {results.Count(r => r.Outcome.Contains("ABSENT"))}, none in flight {results.Count(r => r.Outcome == "no run in flight")}\n");
        sb.Append(Stats.Inv, $"H4 final directory: {lines.Length} JSONL lines = {ids.Count} parseable entries + {garbage} torn/garbage line(s) (skipped by the reader); {allCommitted.Count} committed runs, {lost} lost; {dupes} duplicate ids; board count {final.TodayCount} == parseable entries: {!orphanTracesCounted}; recovery {final.Recovery}\n");
        sb.Append(Stats.Inv, $"H4 M8 {Stats.Verdict(allOk)} — 0 corrupted committed entries over {results.Count} kills, at least {perStage.Min(p => p.N)} at each of {Stages.Length} named stages, every in-flight run wholly present or wholly absent, no orphan trace counted as a run, snapshot rebuilt equal after every reopen\n");
        sb.Append("H4 note: the 'relaunch via scripts/booth-run.sh reaches Attract in <= 5 s' clause of M8 is measured with the real game in scripts/soak-relaunch.sh (bench/soak-relaunch.txt), not here.\n");
        sb.Append("H4 trials:\n").Append(log);
        if (outDir is not null)
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "crash-injection.txt"), sb.ToString());
        }
        Console.WriteLine(sb.ToString());
        try { Directory.Delete(dir, true); } catch (IOException) { }
        return allOk ? 0 : 1;
    }

    private static bool SnapshotMatches(string dir, LeaderboardStore store)
    {
        try
        {
            using var snap = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "snapshot.json")));
            var top = snap.RootElement.GetProperty("top").EnumerateArray().Select(r => r.GetProperty("entry").GetProperty("id").GetString()!).ToList();
            return top.SequenceEqual(store.TopToday(10).Select(r => r.Entry.Id)) && snap.RootElement.GetProperty("count").GetInt32() == store.TodayCount;
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException)
        {
            return false;
        }
    }
}
