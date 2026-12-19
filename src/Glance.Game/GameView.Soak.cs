using System.Diagnostics;
using System.Globalization;
using Glance.Core;
using Godot;

namespace Glance.Game;

/// <summary>
/// Scene soak (soak.md H2/H3): the same seeded crowd as the H1 logic soak plays through the real scene tree, the real store and
/// the real reset path. H2 runs headless at fixed 1/60 s steps, H3 windowed in real time. After every session the harness logs
/// one SOAK_RESET line (reset-frame cost, M4) and one SOAK_SAMPLE line (heap, RSS, orphan/object/resource counts, M1-M3).
/// The bot is a stress model: nothing here is a claim about human players.
/// </summary>
public partial class GameView
{
    private bool _soak;
    private ulong _soakSeed;
    private int _soakIndex;
    private double _soakStopMs = double.MaxValue;
    private bool _soakAgainPlanned;
    private bool _soakAgainDone;
    private string? _soakResetKind;
    private int _soakTargetIndex;
    private string _soakProfileSlug = "median";
    private long _soakDeadlineMs;
    private bool _soakDeadlineHit;
    private bool _soakEnded;
    private long _soakLastLagMs = -1_000_000;
    private readonly Dictionary<string, long> _soakPlayStart = [];

    /// <summary>H3: stop starting new sessions after this much wall time (the running one completes).</summary>
    public void SoakStopAfterSeconds(double seconds) => _soakDeadlineMs = (long)Time.GetTicksMsec() + (long)(seconds * 1000);

    /// <summary>Configure the mixed-crowd soak (instead of one profile): <paramref name="sessions"/> sessions, seeded by <paramref name="seed"/>.</summary>
    public void UseSoak(ulong seed, int sessions)
    {
        UseBot(BotProfile.Median, seed, sessions);
        _soak = true;
        _soakSeed = seed;
    }

    /// <summary>Called when a Countdown begins: draws this session's profile from the shared mix and plans the exit path.</summary>
    private BotProfile SoakBeginSession()
    {
        _soakIndex++;
        var rng = new SeededRandom(_soakSeed ^ (0x9E3779B97F4A7C15UL * (ulong)_soakIndex));
        var profile = BotMix.Pick(rng);
        _soakStopMs = BotMix.StopAtMs(profile, rng);
        _soakAgainPlanned = _soakIndex % 2 == 0; // alternate Again runs and idle-timeout runs so both reset paths are sampled
        _soakAgainDone = false;
        _soakProfileSlug = profile.Slug();
        GD.Print(string.Create(CultureInfo.InvariantCulture, $"SOAK_BEGIN n={_soakIndex} profile={_soakProfileSlug} again_planned={_soakAgainPlanned}"));
        return profile;
    }

    /// <summary>Playing: feed the bot's clicks up to its stop moment, keep the mouse "moving" until then (walk-away stops).</summary>
    private void SoakPlaying(long now, long playStart, IReadOnlyList<int> clicks)
    {
        var playMs = now - playStart;
        while (_botClick < clicks.Count && playStart + clicks[_botClick] <= now && clicks[_botClick] <= _soakStopMs)
        {
            var t = playStart + clicks[_botClick];
            FeedBotRing(t - playStart);
            _session.Click(t);
            _botClick++;
        }
        FeedBotRing(Math.Min(playMs, Constants.RunLengthMs)); // before Activity(): its Update can finish the run, as the shell's order does
        if (playMs <= _soakStopMs)
        {
            _session.Activity(now);
        }
    }

    /// <summary>Result: every second session the bot presses Again as soon as the input lock opens; the others sit out the idle timeout.</summary>
    private void SoakResult(long now)
    {
        if (_soakAgainPlanned && !_soakAgainDone && _session.InStateMs >= Constants.ResultInputLockMs + 100 && _sessionsDone < _sessionsWanted)
        {
            _soakAgainDone = true;
            _soakResetKind = "again";
            _session.Again(now);
        }
    }

    private LeaderboardStore? _soakControl;

    /// <summary>End of the soak: what a freshly opened store holding the same entries weighs, measured in this process the way H1 does.
    /// The board keeps today's entries in memory by design, so this is the part of the heap growth that is data, not a leak.</summary>
    private void SoakBoardControl()
    {
        _soakEnded = true;
        if (_store is null || _store.DataDirectory is not { } dir)
        {
            return;
        }
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var before = GC.GetTotalMemory(true);
        _soakControl = new LeaderboardStore(dir, () => DateTimeOffset.Now);
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var bytes = GC.GetTotalMemory(true) - before;
        GD.Print(string.Create(CultureInfo.InvariantCulture, $"SOAK_BOARD_CONTROL entries={_soakControl.TodayCount} bytes={bytes}"));
    }

    private void SoakNoteTransition(SessionState from, SessionState to)
    {
        if (!_soak)
        {
            return;
        }
        if (from == SessionState.Result && to == SessionState.Countdown)
        {
            _soakResetKind = "again";
        }
        else if (from == SessionState.Result && to == SessionState.Attract)
        {
            _soakResetKind = "idle-timeout";
        }
        else if (from == SessionState.Playing && to == SessionState.Attract)
        {
            _soakResetKind = "abort";
        }
    }

    /// <summary>End of every frame: when this frame carried a reset, report its cost, then sample memory and the engine's object counts.</summary>
    private void SoakFrameEnd(long frameStartTs)
    {
        if (_liveCurrent is not null && _session.State == SessionState.Playing)
        {
            _soakPlayStart.TryAdd(_liveCurrent, _livePlayStartMs);
        }
        var wall = (long)Time.GetTicksMsec();
        if (_soakDeadlineMs > 0 && wall >= _soakDeadlineMs && !_soakDeadlineHit && _sessionsWanted > _sessionsDone)
        {
            _soakDeadlineHit = true;
            // the planned time is up: finish the session in progress, start no more
            _sessionsWanted = _sessionsDone + (_session.State is SessionState.Countdown or SessionState.Playing ? 1 : 0);
            GD.Print(string.Create(CultureInfo.InvariantCulture, $"SOAK_DEADLINE reached after {(_sessionsDone)} sessions; finishing the current one"));
        }
        if (!_soakEnded && _session.State == SessionState.Attract && _sessionsDone >= _sessionsWanted)
        {
            // the loop is over but the Attract transition came BEFORE the final count (an aborted last session counts after the
            // state change): end the soak here, exactly as the transition path does
            GD.Print(string.Create(CultureInfo.InvariantCulture, $"LOOP {(_mismatches == 0 ? "PASS" : "FAIL")} sessions={_sessionsDone} mismatches={_mismatches} back_in_attract=true live_run={_session.Run is not null}"));
            SoakBoardControl();
            GetTree().Quit(_mismatches == 0 ? 0 : 1);
        }
        if (LiveNow.Mode == LiveMode.Painting && LiveNow.RunId is { } liveId && _soakPlayStart.TryGetValue(liveId, out var start) && wall - _soakLastLagMs >= 1000)
        {
            // M12: gap between the play window reaching run time t and monitor 2 painting run time t, on the game clock
            // (in the soak that clock is the sum of real frame deltas, so in H3 it tracks wall time; both timestamps use it)
            _soakLastLagMs = wall;
            GD.Print(string.Create(CultureInfo.InvariantCulture, $"SOAK_LAG gap_ms={NowMs() - (start + LiveNow.CursorMs)} skip_ms={LiveNow.SkipMs} cursor_ms={LiveNow.CursorMs} run={liveId}"));
        }
        if (_soakResetKind is null)
        {
            return;
        }
        var ms = Stopwatch.GetElapsedTime(frameStartTs).TotalMilliseconds;
        GD.Print(string.Create(CultureInfo.InvariantCulture, $"SOAK_RESET n={_sessionsDone} kind={_soakResetKind} ms={ms:0.000}"));
        _soakResetKind = null;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var heap = GC.GetTotalMemory(true);
        using var proc = Process.GetCurrentProcess();
        GD.Print(string.Create(CultureInfo.InvariantCulture,
            $"SOAK_SAMPLE n={_sessionsDone} profile={_soakProfileSlug} heap={heap} rss={proc.WorkingSet64} " +
            $"orphans={(long)Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount)} " +
            $"objects={(long)Performance.GetMonitor(Performance.Monitor.ObjectCount)} " +
            $"resources={(long)Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)} " +
            $"nodes={(long)Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)}"));
    }
}
