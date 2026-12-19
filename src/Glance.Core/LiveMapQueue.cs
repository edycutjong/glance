namespace Glance.Core;

/// <summary>The state of the delayed map display.</summary>
public enum LiveMode
{
    /// <summary>No map is currently displayed.</summary>
    Idle,
    /// <summary>A run's delayed map is being painted.</summary>
    Painting,
    /// <summary>A completed map and its finding are being held.</summary>
    Holding,
}

/// <summary>A snapshot of the delayed map display at the supplied wall time.</summary>
/// <param name="Mode">Whether the display is idle, painting, or holding.</param>
/// <param name="RunId">The displayed run, or null when idle.</param>
/// <param name="CursorMs">The run time currently shown, in milliseconds.</param>
/// <param name="SkipMs">The run time skipped because an earlier map occupied the display.</param>
/// <param name="Started">True only on the first painting frame observed for this run.</param>
public readonly record struct LiveFrame(LiveMode Mode, string? RunId, long CursorMs, long SkipMs, bool Started);

/// <summary>
/// Schedules delayed maps in arrival order without reading a clock. Display intervals are anchored
/// to run times, not to the frames at which transitions happen.
/// </summary>
/// <remarks>
/// Missed intervals are not replayed: a run first reached during its hold has no painting-start
/// frame, and one whose hold has already ended is discarded. If an earlier map occupies part or all
/// of a later hold, only the remaining interval can be displayed. Identifiers remain known until
/// reset. Timestamp arithmetic uses a wider range internally; values exposed as milliseconds
/// saturate at <see cref="long.MaxValue"/> when they cannot be represented as a <see cref="long"/>.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "LiveMapQueue is the required public API name for the map scheduler.")]
public sealed class LiveMapQueue
{
    /// <summary>Minimum age of the run time shown on the second display.</summary>
    public const long DelayMs = 10_000;

    /// <summary>Duration of a completed map's hold.</summary>
    public const long HoldMs = 8_000;

    private readonly LinkedList<MapRun> _runs = [];
    private readonly Dictionary<string, LinkedListNode<MapRun>> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);
    private Int128 _availableAt = Int128.MinValue;
    private long? _lastNowMs;

    /// <summary>The number of runs waiting behind the first run, including while it awaits its delay.</summary>
    public int QueuedCount => Math.Max(0, _runs.Count - 1);

    /// <summary>Add a run in arrival order; an identifier already seen since reset is ignored.</summary>
    /// <param name="runId">The unique run identifier.</param>
    /// <param name="playStartMs">Wall time at which play began.</param>
    public void RunStarted(string runId, long playStartMs)
    {
        if (!_known.Add(runId))
        {
            return;
        }

        var node = _runs.AddLast(new MapRun(runId, playStartMs));
        _pending.Add(runId, node);
    }

    /// <summary>Record the first completed end time, or immediately remove an aborted run.</summary>
    /// <remarks>An end preceding the start is treated as a zero-length run.</remarks>
    /// <param name="runId">The identifier supplied when play began.</param>
    /// <param name="endMs">Wall time at which play ended.</param>
    /// <param name="completed">False if the run was discarded rather than completed.</param>
    public void RunEnded(string runId, long endMs, bool completed)
    {
        if (!_pending.TryGetValue(runId, out var node))
        {
            return;
        }

        if (!completed)
        {
            if (node == _runs.First)
            {
                _availableAt = Int128.Max(_availableAt, endMs);
            }
            Remove(node);
        }
        else if (node.Value.EndMs is null)
        {
            node.Value.EndMs = endMs;
        }
    }

    /// <summary>Discard all runs, identifiers, and the remembered clock value.</summary>
    public void Reset()
    {
        _runs.Clear();
        _pending.Clear();
        _known.Clear();
        _availableAt = Int128.MinValue;
        _lastNowMs = null;
    }

    /// <summary>
    /// Return the display at a wall time. Backward clock readings are treated as the last observed
    /// time; elapsed display intervals are processed even if no frame observed them.
    /// </summary>
    /// <param name="nowMs">The wall-clock reading in milliseconds.</param>
    /// <returns>The current display frame.</returns>
    public LiveFrame At(long nowMs)
    {
        nowMs = _lastNowMs is long last ? Math.Max(last, nowMs) : nowMs;
        _lastNowMs = nowMs;

        while (_runs.First is { } node)
        {
            var run = node.Value;
            Int128 nominalStart = (Int128)run.StartMs + DelayMs;
            Int128 start = Int128.Max(nominalStart, _availableAt);
            if (nowMs < start)
            {
                break;
            }

            Int128 duration = run.EndMs is long end
                ? Int128.Max(0, (Int128)end - run.StartMs)
                : Constants.RunLengthMs;
            Int128 complete = nominalStart + duration;
            Int128 holdEnd = complete + HoldMs;
            if (nowMs >= holdEnd)
            {
                _availableAt = Int128.Max(start, holdEnd);
                Remove(node);
                continue;
            }

            long skip = ToLong(Int128.Max(0, start - nominalStart));
            if (nowMs >= complete)
            {
                return new LiveFrame(LiveMode.Holding, run.Id, ToLong(duration), skip, false);
            }

            long cursor = ToLong((Int128)nowMs - nominalStart);
            bool started = !run.Started;
            run.Started = true;
            return new LiveFrame(LiveMode.Painting, run.Id, cursor, skip, started);
        }

        return new LiveFrame(LiveMode.Idle, null, 0, 0, false);
    }

    private void Remove(LinkedListNode<MapRun> node)
    {
        _pending.Remove(node.Value.Id);
        _runs.Remove(node);
    }

    private static long ToLong(Int128 value) => (long)Int128.Min(value, long.MaxValue);

    private sealed class MapRun(string id, long startMs)
    {
        public string Id { get; } = id;
        public long StartMs { get; } = startMs;
        public long? EndMs { get; set; }
        public bool Started { get; set; }
    }
}