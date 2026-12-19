using System.Globalization;
using System.Text;
using Godot;

namespace Glance.Game;

/// <summary>
/// Frame-time probe (<c>--frametimes out.csv</c>). Per frame, WORK = wall time from the start of the frame's process
/// step (a probe child with the lowest process priority stamps it) to the renderer's <c>frame_post_draw</c> signal:
/// every node's _Process, the deferred _Draw callbacks of both windows and the renderer's CPU work, but not the vsync
/// wait. That is what a frame COSTS and what the frame budget is checked against (soak.md M6). Also logged: the frame
/// interval, each viewport's measured CPU render time, and missed vsyncs (interval > 1.5 periods of the slowest
/// display the game draws to; two vsynced windows pace to the slower one). Writes the CSV and prints one FRAMES
/// summary line when the game quits. (Godot's Performance TIME_PROCESS monitor is a per-second maximum, so it is not used.)
/// </summary>
public sealed partial class FrameProbe : Node
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _path;
    // streamed to disk and preallocated (about 2.5 M frames = 6 h at 120 fps): a long soak must not measure the probe's own growth as the game's heap
    private StreamWriter? _out;
    private readonly List<double> _work = new(2_500_000);
    private readonly List<Rid> _viewports = [];
    private Func<string>? _state;
    private double _refreshHz = 60;
    private int _frame;
    private int _missed;
    private ulong _lastUsec;
    private ulong _beginUsec;

    /// <summary>Stamps the start of each frame's process step (runs before every other node).</summary>
    private sealed partial class Begin(FrameProbe owner) : Node
    {
        public override void _Ready() => ProcessPriority = int.MinValue;

        public override void _Process(double delta) => owner._beginUsec = Time.GetTicksUsec();
    }

    public FrameProbe(string path) => _path = path;

    /// <summary>Labels each frame with the game state (Attract, Countdown, Playing, Result).</summary>
    public Func<string>? StateOf { get => _state; init => _state = value; }

    public void Watch(Viewport vp)
    {
        var rid = vp.GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(rid, true);
        _viewports.Add(rid);
    }

    public override void _Ready()
    {
        _out = new StreamWriter(_path, false, new UTF8Encoding(false), 1 << 16);
        _out.Write("frame,interval_ms,work_ms,render_cpu_ms,state\n");
        var slowest = 600.0;
        for (var i = 0; i < DisplayServer.GetScreenCount(); i++)
        {
            var hz = DisplayServer.ScreenGetRefreshRate(i);
            if (hz is > 20 and < 600)
            {
                slowest = Math.Min(slowest, hz);
            }
        }
        _refreshHz = slowest < 600 ? slowest : 60;
        Watch(GetViewport());
        AddChild(new Begin(this) { Name = "FrameProbeBegin" });
        RenderingServer.FramePostDraw += OnPostDraw;
    }

    private void OnPostDraw()
    {
        var now = Time.GetTicksUsec();
        var interval = _lastUsec == 0 ? 0 : (now - _lastUsec) / 1000.0;
        _lastUsec = now;
        _frame++;
        if (_frame < 30 || _beginUsec == 0)
        {
            return; // skip start-up frames (shader compilation, first imports)
        }
        var work = (now - _beginUsec) / 1000.0;
        double cpu = 0;
        foreach (var rid in _viewports)
        {
            cpu += RenderingServer.ViewportGetMeasuredRenderTimeCpu(rid);
        }
        _work.Add(work);
        if (interval > 1.5 * 1000.0 / _refreshHz)
        {
            _missed++;
        }
        _out?.Write(string.Create(Inv, $"{_frame},{interval:0.000},{work:0.000},{cpu:0.000},{_state?.Invoke() ?? ""}\n"));
    }

    public override void _ExitTree()
    {
        if (_work.Count == 0)
        {
            return;
        }
        RenderingServer.FramePostDraw -= OnPostDraw;
        _out?.Dispose();
        _out = null;
        GD.Print(Summary());
    }

    public string Summary()
    {
        static double P(List<double> xs, double q)
        {
            var s = xs.Order().ToArray();
            return s[Math.Clamp((int)Math.Ceiling(q * s.Length) - 1, 0, s.Length - 1)];
        }
        return string.Create(Inv,
            $"FRAMES n={_work.Count} refresh_hz={_refreshHz:0.##} work_p50={P(_work, 0.5):0.00} work_p95={P(_work, 0.95):0.00} work_p99={P(_work, 0.99):0.00} work_max={_work.Max():0.00} over_100ms={_work.Count(w => w > 100)} missed_vsync={_missed} csv={_path}");
    }
}
