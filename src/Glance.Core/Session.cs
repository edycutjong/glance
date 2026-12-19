namespace Glance.Core;

public enum SessionState
{
    Attract,
    Countdown,
    Playing,
    Result,
}

public enum SessionEnd
{
    Finished,
    Aborted,
}

/// <summary>
/// The booth loop: Attract -> Countdown (3 s) -> Playing (60 s) -> Result (bloom, then a 12 s auto-reset) -> Attract,
/// with "Again" from the Result going straight to a new Countdown (same callsign carried by the shell), and an idle
/// abort (10 s idle -> 3 s "still there?" pulse -> back to Attract, run discarded; only before 45 s of play).
/// Time is passed in by the shell (monotonic ms); the machine never reads a clock (architecture invariant 4).
/// </summary>
public sealed class SessionStateMachine
{
    private readonly Func<ulong> _nextSeed;
    private readonly double _refreshHz;
    private long _stateStartMs;
    private long _lastActivityMs;
    private long _nowMs;

    public SessionStateMachine(Func<ulong> nextSeed, double refreshHz)
    {
        _nextSeed = nextSeed ?? throw new ArgumentNullException(nameof(nextSeed));
        _refreshHz = refreshHz;
    }

    public SessionState State { get; private set; } = SessionState.Attract;

    /// <summary>The live run (Countdown and Playing) or the finished one (Result); null in Attract.</summary>
    public Run? Run { get; private set; }

    public RunResult? LastResult { get; private set; }

    /// <summary>The result the current run follows via "Again" (same sitting), else null.</summary>
    public RunResult? PreviousInSitting { get; private set; }

    public int RunsFinished { get; private set; }

    public int RunsAborted { get; private set; }

    /// <summary>Session time (ms) at which the current state began; while Playing, play time = now - StateStartMs.</summary>
    public long StateStartMs => _stateStartMs;

    /// <summary>ms since the current state began.</summary>
    public long InStateMs => _nowMs - _stateStartMs;

    /// <summary>Play time in ms (0..60000) while Playing; 0 otherwise.</summary>
    public int PlayMs => State == SessionState.Playing ? (int)Math.Min(InStateMs, Constants.RunLengthMs) : 0;

    /// <summary>True while the idle pulse ("still there?") is showing.</summary>
    public bool IdleWarning => State == SessionState.Playing && _nowMs - _lastActivityMs >= Constants.IdleWarnMs && AbortStillPossible;

    private bool AbortStillPossible => _lastActivityMs + Constants.IdleWarnMs + Constants.IdlePulseMs - _stateStartMs < Constants.AbortLatestMs;

    /// <summary>Fired once per finished run (the shell persists it: trace, then JSONL, then snapshot).</summary>
    public event Action<RunResult>? RunFinished;

    /// <summary>Fired when a run is discarded by the idle abort.</summary>
    public event Action? RunAborted;

    public event Action<SessionState, SessionState>? StateChanged;

    /// <summary>Advance session time. Drives countdown, run timeline, idle abort and the result auto-reset.</summary>
    public void Update(long nowMs)
    {
        _nowMs = Math.Max(_nowMs, nowMs);
        switch (State)
        {
            case SessionState.Countdown when InStateMs >= Constants.CountdownMs:
                var playStart = _stateStartMs + Constants.CountdownMs;
                Enter(SessionState.Playing, playStart);
                _lastActivityMs = playStart;
                Update(_nowMs);
                break;
            case SessionState.Playing:
                if (_nowMs - _lastActivityMs >= Constants.IdleWarnMs + Constants.IdlePulseMs && AbortStillPossible)
                {
                    Abort();
                    break;
                }
                if (InStateMs >= Constants.RunLengthMs)
                {
                    FinishRun();
                    break;
                }
                Run!.AdvanceTo(PlayMs);
                break;
            case SessionState.Result when InStateMs >= Constants.ResultBloomMs + Constants.ResultAutoResetMs:
                ResetToAttract();
                break;
            default:
                break;
        }
    }

    /// <summary>Mouse moved (keeps the idle abort away).</summary>
    public void Activity(long nowMs)
    {
        Update(nowMs);
        _lastActivityMs = _nowMs;
    }

    /// <summary>A left click anywhere. Returns the run's verdict while Playing, else null.</summary>
    public ClickOutcome? Click(long nowMs)
    {
        Update(nowMs);
        _lastActivityMs = _nowMs;
        switch (State)
        {
            case SessionState.Attract:
                StartCountdown(previous: null);
                return null;
            case SessionState.Playing:
                return Run!.Click(PlayMs);
            default:
                return null;
        }
    }

    /// <summary>The Result screen's "Again" button: a new run in the same sitting.</summary>
    public bool Again(long nowMs)
    {
        Update(nowMs);
        if (State != SessionState.Result || InStateMs < Constants.ResultInputLockMs)
        {
            return false;
        }
        StartCountdown(previous: LastResult);
        return true;
    }

    /// <summary>One 60 Hz ring sample while Playing (ignored otherwise).</summary>
    public void RingTick(bool inside)
    {
        if (State == SessionState.Playing)
        {
            Run!.RingTick(inside);
        }
    }

    /// <summary>Operator reset (and the end of every result): back to Attract with no live run.</summary>
    public void ResetToAttract()
    {
        Run = null;
        PreviousInSitting = null;
        Enter(SessionState.Attract, _nowMs);
    }

    private void StartCountdown(RunResult? previous)
    {
        PreviousInSitting = previous;
        Run = new Run(_nextSeed(), _refreshHz);
        Enter(SessionState.Countdown, _nowMs);
    }

    private void FinishRun()
    {
        var result = Run!.Finish();
        LastResult = result;
        RunsFinished++;
        Enter(SessionState.Result, _stateStartMs + Constants.RunLengthMs);
        RunFinished?.Invoke(result);
    }

    private void Abort()
    {
        RunsAborted++;
        Run = null;
        PreviousInSitting = null;
        Enter(SessionState.Attract, _nowMs);
        RunAborted?.Invoke();
    }

    private void Enter(SessionState next, long atMs)
    {
        var prev = State;
        State = next;
        _stateStartMs = atMs;
        StateChanged?.Invoke(prev, next);
    }
}
