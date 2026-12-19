namespace Glance.Core;

/// <summary>What a click did. Only <see cref="Hit"/>, <see cref="WarmupHit"/> get the hit feedback; throttled and ignored clicks get none.</summary>
public enum ClickOutcome
{
    /// <summary>Caught a scored flare inside its window.</summary>
    Hit,
    /// <summary>Caught a warm-up flare: full feedback, unscored.</summary>
    WarmupHit,
    /// <summary>Before 6.0 s and outside a warm-up window: no feedback, no penalty.</summary>
    Ignored,
    /// <summary>Within 250 ms after a click that resolved a flare: no hit, no false alarm.</summary>
    Echo,
    /// <summary>Fits no open window: a false alarm.</summary>
    FalseAlarm,
    /// <summary>Inside a catch slot's window (nothing was shown): a false alarm.</summary>
    CatchFalseAlarm,
    /// <summary>Input throttled after more than 3 false alarms in 5 s: resolves nothing, counts as a false alarm, no feedback.</summary>
    Throttled,
    /// <summary>After the run ended: not part of the run.</summary>
    AfterEnd,
}

public sealed record ClickRecord(int TimeMs, ClickOutcome Outcome, int SlotIndex);

/// <summary>A flare's fate. D is fixed at its onset by the shared staircase.</summary>
public sealed class FlareState
{
    internal FlareState(Slot slot) => Slot = slot;

    public Slot Slot { get; }

    public double PresentedMs { get; internal set; }

    public int PresentedFrames { get; internal set; }

    public bool Shown { get; internal set; }

    public bool Resolved { get; internal set; }

    public bool Hit { get; internal set; }

    public int ReactionMs { get; internal set; } = -1;
}

/// <summary>
/// One 60-second run: a pure state machine over (seed, refresh rate, clicks in time order, ring samples at 60 Hz).
/// It never reads the clock; the caller passes play time in ms. Same inputs give the same result, always
/// (architecture key invariant 1), which is what lets any stored trace be replayed and audited.
/// </summary>
public sealed class Run
{
    private readonly FlareState[] _flares;
    private readonly Dictionary<int, FlareState> _bySlot = [];
    private readonly List<ClickRecord> _clicks = [];
    private readonly List<int> _clickTimes = [];
    private readonly Queue<int> _recentFalseAlarms = new();
    private readonly bool[] _warmupCaught = new bool[Constants.WarmupOnsetsMs.Length];
    private readonly RingRecorder _ring = new();
    private int _nextOnsetSlot;
    private int _nowMs;
    private int _lastResolvingClickMs = int.MinValue / 2;
    private int _throttledUntilMs = int.MinValue / 2;

    public Run(ulong seed, double refreshHz)
    {
        Schedule = Schedule.Create(seed);
        Staircase = new Staircase(refreshHz);
        _flares = Schedule.Flares.Select(s => new FlareState(s)).ToArray();
        foreach (var f in _flares)
        {
            _bySlot[f.Slot.Index] = f;
        }
    }

    public Schedule Schedule { get; }

    public Staircase Staircase { get; }

    public ulong Seed => Schedule.Seed;

    public double RefreshHz => Staircase.RefreshHz;

    public int NowMs => _nowMs;

    public bool Finished { get; private set; }

    public IReadOnlyList<FlareState> Flares => _flares;

    public IReadOnlyList<ClickRecord> Clicks => _clicks;

    public int FalseAlarms { get; private set; }

    public int CatchFalseAlarms { get; private set; }

    public int RingLosses => _ring.Losses;

    public int RingInTicks => _ring.InTicks;

    public int RingTicks => _ring.Ticks;

    /// <summary>True while the cursor has been outside the ring (any duration); the shell dims the ring.</summary>
    public bool RingOut => _ring.CurrentOut > 0;

    public bool ThrottledAt(int tMs) => tMs < _throttledUntilMs;

    /// <summary>Process every onset strictly before t and every window that ended strictly before t.</summary>
    public void AdvanceTo(int tMs)
    {
        if (Finished)
        {
            return;
        }
        tMs = Math.Max(tMs, _nowMs);
        var slots = Schedule.Slots;
        while (_nextOnsetSlot < slots.Count && slots[_nextOnsetSlot].OnsetMs < tMs)
        {
            var slot = slots[_nextOnsetSlot];
            // the previous window always ends at or before this onset: resolve it first, so D is a function of history
            ExpireBefore(slot.OnsetMs + 1);
            if (slot.IsFlare)
            {
                var f = _bySlot[slot.Index];
                f.PresentedFrames = Staircase.PresentedFrames;
                f.PresentedMs = Staircase.PresentedMs;
                f.Shown = true;
            }
            _nextOnsetSlot++;
        }
        ExpireBefore(tMs);
        _nowMs = tMs;
    }

    private void ExpireBefore(int tMs)
    {
        foreach (var f in _flares)
        {
            if (f.Shown && !f.Resolved && f.Slot.WindowEndMs < tMs)
            {
                f.Resolved = true;
                f.Hit = false;
                Staircase.Miss();
            }
        }
    }

    /// <summary>A left click at play time t (ms). Clicks must arrive in time order; an earlier time is clamped.</summary>
    public ClickOutcome Click(int tMs)
    {
        if (Finished || tMs > Constants.RunLengthMs)
        {
            return ClickOutcome.AfterEnd;
        }
        tMs = Math.Max(tMs, _nowMs);
        AdvanceTo(tMs);
        _clickTimes.Add(tMs);
        var outcome = Resolve(tMs, out var slotIndex);
        _clicks.Add(new ClickRecord(tMs, outcome, slotIndex));
        return outcome;
    }

    private ClickOutcome Resolve(int t, out int slotIndex)
    {
        slotIndex = -1;
        if (t - _lastResolvingClickMs <= Constants.EchoMs)
        {
            return ClickOutcome.Echo;
        }
        if (t < Constants.ScoredStartMs)
        {
            for (var i = 0; i < _warmupCaught.Length; i++)
            {
                var dt = t - Constants.WarmupOnsetsMs[i];
                if (!_warmupCaught[i] && dt >= Constants.MinResponseMs && dt <= Constants.MaxResponseMs)
                {
                    _warmupCaught[i] = true;
                    _lastResolvingClickMs = t;
                    return ClickOutcome.WarmupHit;
                }
            }
            return ClickOutcome.Ignored;
        }
        if (t < _throttledUntilMs)
        {
            CountFalseAlarm(t);
            return ClickOutcome.Throttled;
        }
        // windows never overlap: at most one slot can be open
        foreach (var slot in Schedule.Slots)
        {
            var dt = t - slot.OnsetMs;
            if (dt < Constants.MinResponseMs || t > slot.WindowEndMs)
            {
                continue;
            }
            slotIndex = slot.Index;
            if (slot.Kind == SlotKind.Catch)
            {
                CatchFalseAlarms++;
                CountFalseAlarm(t);
                return ClickOutcome.CatchFalseAlarm;
            }
            var f = _bySlot[slot.Index];
            if (f.Resolved)
            {
                break;
            }
            f.Resolved = true;
            f.Hit = true;
            f.ReactionMs = dt;
            Staircase.Hit();
            _lastResolvingClickMs = t;
            return ClickOutcome.Hit;
        }
        slotIndex = -1;
        CountFalseAlarm(t);
        return ClickOutcome.FalseAlarm;
    }

    private void CountFalseAlarm(int t)
    {
        FalseAlarms++;
        _recentFalseAlarms.Enqueue(t);
        while (_recentFalseAlarms.Count > 0 && _recentFalseAlarms.Peek() <= t - Constants.ThrottleWindowMs)
        {
            _recentFalseAlarms.Dequeue();
        }
        if (_recentFalseAlarms.Count > Constants.ThrottleMaxFalseAlarms)
        {
            // The latest 5 s window that holds > 3 false alarms starts at the 4th most recent one; input stays
            // throttled for the rest of it. Throttled clicks are false alarms too, so steady spam re-arms the
            // throttle and never resolves a flare, while an honest burst costs at most the rest of one window.
            var anchor = _recentFalseAlarms.ElementAt(_recentFalseAlarms.Count - (Constants.ThrottleMaxFalseAlarms + 1));
            _throttledUntilMs = Math.Max(_throttledUntilMs, anchor + Constants.ThrottleWindowMs);
        }
    }

    /// <summary>One 60 Hz ring sample: is the cursor inside the fixation ring?</summary>
    public void RingTick(bool inside)
    {
        if (Finished || _ring.Ticks >= Constants.RingTicks)
        {
            return;
        }
        _ring.Add(inside);
    }

    /// <summary>Close the run at 60 s: expire the last window; missing ring ticks (a dropped frame at the end) count as out.</summary>
    public RunResult Finish()
    {
        if (!Finished)
        {
            AdvanceTo(Constants.RunLengthMs + 1);
            while (_ring.Ticks < Constants.RingTicks)
            {
                _ring.Add(false);
            }
            Finished = true;
        }
        return Scorer.Score(this);
    }

    /// <summary>The input trace (seed, refresh, clicks, ring RLE) that reproduces this run exactly.</summary>
    public RunTrace Trace() => new(GlanceInfo.SchemaVersion, Seed, RefreshHz, [.. _clickTimes], _ring.Rle());

    /// <summary>Flares visible at play time t (fade-in 30 ms, hold D, fade-out 30 ms), with opacity 0..1.</summary>
    public IEnumerable<(FlareState Flare, double Alpha)> Visible(int tMs)
    {
        foreach (var f in _flares)
        {
            if (!f.Shown)
            {
                continue;
            }
            var a = FlareAlpha(tMs - f.Slot.OnsetMs, f.PresentedMs);
            if (a > 0)
            {
                yield return (f, a);
            }
        }
    }

    /// <summary>Envelope of a flare: 30 ms fade-in, hold for the presented D, 30 ms fade-out.</summary>
    public static double FlareAlpha(double sinceOnsetMs, double durationMs)
    {
        if (sinceOnsetMs < 0 || sinceOnsetMs > durationMs + (2 * Constants.FadeMs))
        {
            return 0;
        }
        if (sinceOnsetMs < Constants.FadeMs)
        {
            return sinceOnsetMs / Constants.FadeMs;
        }
        if (sinceOnsetMs <= Constants.FadeMs + durationMs)
        {
            return 1;
        }
        return 1 - ((sinceOnsetMs - Constants.FadeMs - durationMs) / Constants.FadeMs);
    }

    /// <summary>Re-simulate a run from its trace only (M10): same seed, clicks and ring samples, same result.</summary>
    public static RunResult Replay(RunTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var run = new Run(trace.Seed, trace.RefreshHz);
        var ring = RingRecorder.Expand(trace.RingRle);
        var tick = 0;
        foreach (var c in trace.ClicksMs)
        {
            // feed the ring ticks that happened before this click (tick i is sampled at i/60 s)
            while (tick < ring.Length && TickTimeMs(tick) <= c)
            {
                run.RingTick(ring[tick++]);
            }
            run.Click(c);
        }
        while (tick < ring.Length)
        {
            run.RingTick(ring[tick++]);
        }
        return run.Finish();
    }

    public static int TickTimeMs(int tick) => (int)((long)tick * 1000 / Constants.RingTickHz);
}

/// <summary>Ring-in samples at 60 Hz; counts continuous-out episodes of >= 1.0 s as ring losses.</summary>
internal sealed class RingRecorder
{
    private readonly List<int> _rle = [];
    private bool _last = true;

    public int Ticks { get; private set; }

    public int InTicks { get; private set; }

    public int Losses { get; private set; }

    public int CurrentOut { get; private set; }

    public void Add(bool inside)
    {
        if (Ticks == 0 || inside != _last)
        {
            _rle.Add(0);
        }
        if (Ticks == 0 && !inside)
        {
            // RLE always starts with an "in" run; a leading out run is preceded by an empty in run
            _rle.Insert(0, 0);
        }
        _rle[^1]++;
        _last = inside;
        Ticks++;
        if (inside)
        {
            InTicks++;
            CurrentOut = 0;
        }
        else
        {
            CurrentOut++;
            if (CurrentOut == Constants.RingLossTicks)
            {
                Losses++;
            }
        }
    }

    /// <summary>Alternating run lengths, starting with "in".</summary>
    public int[] Rle() => [.. _rle];

    public static bool[] Expand(IReadOnlyList<int> rle)
    {
        var list = new List<bool>(Constants.RingTicks);
        var inside = true;
        foreach (var n in rle)
        {
            for (var i = 0; i < n; i++)
            {
                list.Add(inside);
            }
            inside = !inside;
        }
        return [.. list];
    }
}
