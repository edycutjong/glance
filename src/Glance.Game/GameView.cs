using System.Globalization;
using Glance.Core;
using Godot;

namespace Glance.Game;

/// <summary>
/// The play window: attract -> 3-2-1 -> 60 s run -> Field Map -> reset. All decisions live in Glance.Core
/// (<see cref="SessionStateMachine"/>, <see cref="Run"/>, <see cref="Scorer"/>); this node only samples the mouse,
/// timestamps clicks and draws. In bot mode a seeded bot drives the same session headless and the node checks
/// that the shell produced exactly the result the bot's own run produced.
/// </summary>
public partial class GameView : Node2D
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Rect2 MapArea = new(40, 150, 1344, 756);
    private const float RightColumnX = 1428;
    private static readonly Rect2 AgainButton = new(RightColumnX, 930, 280, 76);

    private readonly List<(RunResult Result, string Callsign)> _today = [];
    private readonly List<(Vector2 Pos, long AtMs, bool Minimap)> _pulses = [];
    private readonly List<long> _falseAlarmTicks = [];
    private SessionStateMachine _session = null!;
    private CallsignDeck _deck = null!;
    private string _callsign = "";
    private string? _rankLine;
    private string? _deltaLine;
    private FieldMapPainter? _painter;
    private FieldMapPainter? _ghost;
    private FieldMapPainter _exampleGhost = null!;
    private const ulong ExampleSeed = 20261227;

    // attract-screen demo flares only use spots clear of the title, instruction and CLICK TO START text
    private static readonly int[] DemoSpots = Enumerable.Range(0, 24).Where(i =>
    {
        var q = Geometry.Location(i);
        var inTextBand = q.Y is > 220 and < 600 && Math.Abs(q.X - 960) < 560;
        var onStart = q.Y > 820 && Math.Abs(q.X - 960) < 300;
        return !inTextBand && !onStart;
    }).ToArray();
    private long _resultAtMs;
    private double _refreshHz = 60;
    private int _ringTicksFed;
    private Texture2D _flareTex = null!;
    private Font _display = null!;
    private Font _body = null!;
    private Font _data = null!;

    // time: real monotonic clock when interactive; simulated (delta-accumulated) when a bot drives the session
    private bool _sim;
    private bool _headless;
    private double _simNowMs;

    // bot driver
    private BotProfile? _botProfile;
    private ulong _firstSeed;
    private int _sessionsWanted = 1;
    private int _sessionsDone;
    private int _seedCounter;
    private Run? _botRun;
    private bool[] _botRing = [];
    private int _botClick;
    private long _attractSinceMs;
    private int _mismatches;

    private string? _captureDir;
    private readonly HashSet<string> _captured = [];
    private string? _pendingCapture;

    /// <summary>Save PNG frames of each screen (attract, countdown, play, bloom, result) into a directory (windowed only).</summary>
    public void CaptureTo(string dir) => _captureDir = dir;

    /// <summary>Configure a headless/windowed bot session before the node enters the tree.</summary>
    public void UseBot(BotProfile profile, ulong firstSeed, int sessions)
    {
        _botProfile = profile;
        _firstSeed = firstSeed;
        _sessionsWanted = Math.Max(1, sessions);
        _sim = true;
    }

    public override void _Ready()
    {
        RenderingServer.SetDefaultClearColor(Tokens.Bg);
        _headless = DisplayServer.GetName() == "headless";
        var hz = _headless ? -1 : DisplayServer.ScreenGetRefreshRate();
        _refreshHz = _sim || hz < 20 || hz > 600 ? 60 : Math.Round(hz, 2);
        _display = Fonts("Big Shoulders Display", "Barlow Condensed", "Arial Narrow", "Helvetica Neue Condensed Bold", "sans-serif");
        _body = Fonts("Atkinson Hyperlegible", "Helvetica Neue", "Arial", "sans-serif");
        _data = Fonts("IBM Plex Mono", "SF Mono", "Menlo", "monospace");
        _flareTex = BuildFlareTexture();

        var day = DateTime.Now.ToString("yyyyMMdd", Inv);
        _deck = new CallsignDeck(ulong.Parse(day, Inv));
        _session = new SessionStateMachine(NextSeed, _refreshHz);
        _exampleGhost = new FieldMapPainter(Scorer.Score(BotPlayer.Demo(ExampleSeed, BotProfile.BlindLowerRight, _refreshHz)));
        _session.StateChanged += OnStateChanged;
        _session.RunFinished += OnRunFinished;
        _session.RunAborted += () => GD.Print($"RUN ABORTED idle t={NowMs()}");
        GD.Print(string.Create(Inv, $"GLANCE game refresh_hz={_refreshHz} sim={_sim} bot={_botProfile?.Slug() ?? "none"}"));
    }

    private ulong NextSeed()
    {
        if (_botProfile is not null)
        {
            return _firstSeed + (ulong)_seedCounter++;
        }
        var b = new byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        return BitConverter.ToUInt64(b) >> 1;
    }

    private long NowMs() => _sim ? (long)_simNowMs : (long)(Time.GetTicksUsec() / 1000);

    public override void _Process(double delta)
    {
        if (_sim)
        {
            _simNowMs += delta * 1000.0;
        }
        if (_pendingCapture is not null)
        {
            // last frame's canvas is queued; draw it synchronously so an unfocused window cannot hand back a stale frame
            RenderingServer.ForceDraw(false);
            GetViewport().GetTexture().GetImage().SavePng(_pendingCapture);
            GD.Print("CAPTURE " + _pendingCapture);
            _pendingCapture = null;
        }
        var now = NowMs();
        if (_botProfile is not null)
        {
            DriveBot(now);
        }
        else if (_session.State == SessionState.Playing)
        {
            FeedRingTicks(now, InsideRing());
        }
        _session.Update(now);
        MaybeCapture(now);
        _pulses.RemoveAll(p => now - p.AtMs > 420);
        _falseAlarmTicks.RemoveAll(t => now - t > 300);
        if (!_headless)
        {
            QueueRedraw();
        }
    }

    private bool InsideRing()
    {
        var c = _session.Run!.Schedule.RingCenterAt(_session.PlayMs);
        return GetGlobalMousePosition().DistanceTo(new Vector2((float)c.X, (float)c.Y)) <= Constants.RingRadius;
    }

    /// <summary>Exactly one ring sample per 1/60 s of play time, whatever the frame rate.</summary>
    private void FeedRingTicks(long now, bool inside)
    {
        var playMs = Math.Min(now - _session.StateStartMs, Constants.RunLengthMs);
        var due = Math.Min(Constants.RingTicks, (int)(playMs * Constants.RingTickHz / 1000));
        while (_ringTicksFed < due)
        {
            _session.RingTick(inside);
            _ringTicksFed++;
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_botProfile is not null)
        {
            return;
        }
        var now = NowMs();
        switch (@event)
        {
            case InputEventMouseMotion:
                _session.Activity(now);
                break;
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } mb:
                if (_session.State == SessionState.Result)
                {
                    if (AgainButton.HasPoint(GetGlobalMousePosition()))
                    {
                        _session.Again(now);
                    }
                    break;
                }
                if (_session.State == SessionState.Playing)
                {
                    FeedRingTicks(now, InsideRing());
                }
                Feedback(_session.Click(now), now);
                break;
            default:
                break;
        }
    }

    private void Feedback(ClickOutcome? outcome, long now)
    {
        var run = _session.Run;
        if (outcome is null || run is null)
        {
            return;
        }
        switch (outcome.Value)
        {
            case ClickOutcome.Hit:
                var slot = run.Schedule.Slots[run.Clicks[^1].SlotIndex];
                var p = Geometry.Location(slot.Location);
                _pulses.Add((new Vector2((float)p.X, (float)p.Y), now, Geometry.IsMinimap(slot.Location)));
                break;
            case ClickOutcome.WarmupHit:
                var t = run.Clicks[^1].TimeMs;
                var w = Schedule.Warmup.Where(x => t >= x.OnsetMs).MaxBy(x => x.OnsetMs);
                if (w is not null)
                {
                    var wp = Geometry.Location(w.Location);
                    _pulses.Add((new Vector2((float)wp.X, (float)wp.Y), now, false));
                }
                break;
            case ClickOutcome.FalseAlarm or ClickOutcome.CatchFalseAlarm:
                _falseAlarmTicks.Add(now);
                break;
            default:
                break; // throttled, echo, ignored: no feedback by design
        }
    }

    private void OnStateChanged(SessionState from, SessionState to)
    {
        GD.Print(string.Create(Inv, $"STATE {from}->{to} t={NowMs()}"));
        switch (to)
        {
            case SessionState.Countdown:
                if (_session.PreviousInSitting is null)
                {
                    _callsign = _deck.Draw();
                }
                _deltaLine = null;
                _ringTicksFed = 0;
                if (_botProfile is { } profile)
                {
                    _botRun = BotPlayer.Demo(_session.Run!.Seed, profile, _refreshHz);
                    _botRing = RingFromTrace(_botRun.Trace());
                    _botClick = 0;
                }
                if (!_sim)
                {
                    Input.MouseMode = Input.MouseModeEnum.ConfinedHidden;
                }
                break;
            case SessionState.Result:
                if (!_sim)
                {
                    Input.MouseMode = Input.MouseModeEnum.Visible;
                }
                break;
            case SessionState.Attract:
                _painter = null;
                _attractSinceMs = NowMs();
                if (!_sim)
                {
                    Input.MouseMode = Input.MouseModeEnum.Visible;
                }
                if (_botProfile is not null && _sessionsDone >= _sessionsWanted)
                {
                    GD.Print(string.Create(Inv, $"LOOP {(_mismatches == 0 ? "PASS" : "FAIL")} sessions={_sessionsDone} mismatches={_mismatches} back_in_attract=true live_run={_session.Run is not null}"));
                    GetTree().Quit(_mismatches == 0 ? 0 : 1);
                }
                break;
            default:
                break;
        }
    }

    private void OnRunFinished(RunResult result)
    {
        _resultAtMs = NowMs();
        _painter = new FieldMapPainter(result);
        var previous = _session.PreviousInSitting;
        _deltaLine = previous is null ? null : SittingDelta.Line(previous, result);
        _today.Add((result, _callsign));
        var ranked = _today.Where(x => x.Result.Ranked)
            .OrderByDescending(x => x.Result.Score).ThenBy(x => x.Result.EdgeSpeedMs).ToList();
        var pos = ranked.FindIndex(x => ReferenceEquals(x.Result, result));
        _rankLine = result.Ranked ? $"#{pos + 1} of {ranked.Count} today" : "not ranked: score withheld";
        var best = ranked.FirstOrDefault();
        _ghost = best.Result is null ? null : new FieldMapPainter(best.Result);
        GD.Print(DemoSummary.Line(result));
        if (_botRun is not null)
        {
            var expected = DemoSummary.Line(_botRun.Finish());
            var match = expected == DemoSummary.Line(result);
            if (!match)
            {
                _mismatches++;
                GD.Print("BOT EXPECTED " + expected);
            }
            GD.Print($"BOT {(match ? "MATCH" : "MISMATCH")} session={_sessionsDone + 1}");
        }
        _sessionsDone++;
    }

    private void MaybeCapture(long now)
    {
        if (_captureDir is null || _headless)
        {
            return;
        }
        var s = _session.State;
        var n = _sessionsDone + (s == SessionState.Result ? 0 : 1);
        var flareOn = s == SessionState.Playing && _session.Run!.Visible(_session.PlayMs).Any(v => v.Alpha >= 1 && v.Flare.Slot.FlareIndex >= 8);
        var key = s switch
        {
            SessionState.Attract when now - _attractSinceMs > 1_200 => "attract",
            SessionState.Countdown when _session.InStateMs > 2_300 => "countdown",
            SessionState.Playing when flareOn && _session.PlayMs > 20_000 => "play",
            SessionState.Result when _painter is not null && now - _resultAtMs > _painter.BloomEndMs * 0.45f => "bloom",
            SessionState.Result when _painter is not null && now - _resultAtMs > _painter.BloomEndMs + 1_400 => "result",
            _ => null,
        };
        if (key is null)
        {
            return;
        }
        if (s == SessionState.Result && key == "bloom" && _captured.Contains($"s{n}-bloom"))
        {
            key = now - _resultAtMs > _painter!.BloomEndMs + 1_400 ? "result" : null;
        }
        if (key is null || !_captured.Add($"s{n}-{key}"))
        {
            return;
        }
        Directory.CreateDirectory(_captureDir);
        _pendingCapture = Path.Combine(_captureDir, string.Create(Inv, $"s{n}-{key}.png"));
    }

    // ---------------- bot driver ----------------
    private void DriveBot(long now)
    {
        switch (_session.State)
        {
            case SessionState.Attract when now - _attractSinceMs >= 1_500 && _sessionsDone < _sessionsWanted:
                _session.Click(now);
                break;
            case SessionState.Playing:
                var playStart = _session.StateStartMs;
                var clicks = _botRun!.Trace().ClicksMs;
                // clicks happen between frames: feed each at its exact time before the frame's update
                while (_botClick < clicks.Count && playStart + clicks[_botClick] <= now)
                {
                    var t = playStart + clicks[_botClick];
                    FeedBotRing(t - playStart);
                    _session.Click(t);
                    _botClick++;
                }
                FeedBotRing(Math.Min(now - playStart, Constants.RunLengthMs));
                break;
            default:
                break;
        }
    }

    private void FeedBotRing(long playMs)
    {
        var due = Math.Min(_botRing.Length, (int)(playMs * Constants.RingTickHz / 1000));
        while (_ringTicksFed < due)
        {
            _session.RingTick(_botRing[_ringTicksFed++]);
        }
    }

    private static bool[] RingFromTrace(RunTrace trace)
    {
        var list = new List<bool>(Constants.RingTicks);
        var inside = true;
        foreach (var n in trace.RingRle)
        {
            for (var i = 0; i < n; i++)
            {
                list.Add(inside);
            }
            inside = !inside;
        }
        return [.. list];
    }

    // ---------------- drawing ----------------
    public override void _Draw()
    {
        var now = NowMs();
        switch (_session.State)
        {
            case SessionState.Attract:
                DrawAttract(now);
                break;
            case SessionState.Countdown:
                DrawCountdown();
                break;
            case SessionState.Playing:
                DrawPlay(now);
                break;
            case SessionState.Result:
                DrawResult(now);
                break;
        }
    }

    private void DrawAttract(long now)
    {
        // behind the title: today's best Field Map, or (before anyone has played) an example from a seeded bot run
        (_ghost ?? _exampleGhost).Draw(this, new Rect2(0, 0, 1920, 1080), float.MaxValue, _data, 0.2f, showNumerals: false);
        var t = (now - _attractSinceMs) / 1000f;
        Text(_display, "GLANCE", new Vector2(0, 360), 150, Tokens.Ink, 1920);
        Text(_body, "Keep your cursor in the ring. Click when amber flashes.", new Vector2(0, 470), 34, Tokens.Ink, 1920);
        Text(_body, "Which corner do you notice least?", new Vector2(0, 530), 28, Tokens.Muted, 1920);

        // a live demonstration of the task: the ring drifts and one amber flare blinks at the edge
        var demo = Geometry.RingCenter(t, [0.3, 1.9, 4.1, 2.2]);
        var rc = new Vector2(960 + (0.25f * ((float)demo.X - 960)), 712 + (0.25f * ((float)demo.Y - 540)));
        DrawArc(rc, (float)Constants.RingRadius, 0, Mathf.Tau, 64, Tokens.Ink.WithAlpha(0.85f), 3f, true);
        // every 1.8 s a flare blinks at the edge and is "caught": the whole task in one loop
        var phase = (t + 0.7f) % 1.8f;
        var p = Geometry.Location(DemoSpots[(int)((t + 0.7f) / 1.8f) * 5 % DemoSpots.Length]);
        var fp = new Vector2((float)p.X, (float)p.Y);
        if (phase < 0.32f)
        {
            DrawFlare(fp, (float)Constants.FlareRadiusPolar, (float)Run.FlareAlpha(phase * 1000, 320));
        }
        if (phase is >= 0.2f and < 0.65f)
        {
            var k = (phase - 0.2f) / 0.45f;
            DrawArc(fp, (float)Constants.FlareRadiusPolar + (k * 30f), 0, Mathf.Tau, 40, Tokens.After.WithAlpha((1f - k) * 0.8f), 2.5f, true);
        }

        var pulse = 0.8f + (0.2f * Mathf.Sin(t * 3.2f));
        Text(_display, "CLICK TO START", new Vector2(0, 900), 56, Tokens.After.WithAlpha(pulse), 1920);
        var best = _today.Where(x => x.Result.Ranked).OrderByDescending(x => x.Result.Score).FirstOrDefault();
        var line = best.Result is null
            ? "First run sets today's score to beat"
            : $"Today's best  {best.Result.Score}  ·  {best.Callsign}";
        Text(_data, line, new Vector2(0, 980), 26, Tokens.Muted, 1920);
        Text(_body, "made for the Cloud9 x JetBrains hackathon", new Vector2(0, 1050), 18, Tokens.Muted.WithAlpha(0.7f), 1920);
        Text(_body, _ghost is null ? "BACKGROUND: EXAMPLE FIELD MAP · simulated player (seeded bot)" : "BACKGROUND: today's best Field Map", new Vector2(40, 1050), 22, Tokens.Ink.WithAlpha(0.85f), 760, HorizontalAlignment.Left);
    }

    private void DrawCountdown()
    {
        var ms = _session.InStateMs;
        var digit = 3 - (int)(ms / 1000);
        var frac = (ms % 1000) / 1000f;
        var scale = 1.25f - (0.25f * FieldMapPainter.Ease(Mathf.Min(1f, frac * 2.5f)));
        var alpha = frac > 0.8f ? (1f - frac) / 0.2f : 1f;
        Text(_display, digit.ToString(Inv), new Vector2(0, 330 + (70 * scale)), (int)(220 * scale), Tokens.Ink.WithAlpha(alpha), 1920);
        Text(_body, "Keep your cursor in the ring. Click when amber flashes.", new Vector2(0, 860), 30, Tokens.Muted, 1920);
        if (digit == 1)
        {
            var c = _session.Run!.Schedule.RingCenterAt(0);
            DrawArc(new Vector2((float)c.X, (float)c.Y), (float)Constants.RingRadius, 0, Mathf.Tau, 64, Tokens.Ink.WithAlpha(frac), 3f, true);
        }
        DrawReticle();
    }

    private void DrawPlay(long now)
    {
        var run = _session.Run!;
        var playMs = _session.PlayMs;

        DrawMinimap();

        // flares: warm-up (unscored) and scored, each with its 30 ms fade envelope
        foreach (var w in Schedule.Warmup)
        {
            var a = Run.FlareAlpha(playMs - w.OnsetMs, Constants.WarmupDurationMs);
            if (a > 0)
            {
                var p = Geometry.Location(w.Location);
                DrawFlare(new Vector2((float)p.X, (float)p.Y), (float)Constants.FlareRadiusPolar, (float)a);
            }
        }
        foreach (var (flare, a) in run.Visible(playMs))
        {
            var p = Geometry.Location(flare.Slot.Location);
            DrawFlare(new Vector2((float)p.X, (float)p.Y), (float)Geometry.FlareRadius(flare.Slot.Location), (float)a);
        }

        // hit pulses: one expanding amber ring where the flare was
        foreach (var (pos, at, mini) in _pulses)
        {
            var u = Mathf.Clamp((now - at) / 420f, 0f, 1f);
            var r0 = mini ? 16f : 30f;
            DrawArc(pos, r0 + (u * 34f), 0, Mathf.Tau, 48, Tokens.After.WithAlpha(1f - u), 3f, true);
        }

        // the fixation ring (dims while the cursor is outside it; pulses when idle)
        var c = run.Schedule.RingCenterAt(playMs);
        var rc = new Vector2((float)c.X, (float)c.Y);
        var ringAlpha = run.RingOut ? 0.32f : 0.95f;
        var ringWidth = 3f;
        if (_session.IdleWarning)
        {
            var k = 0.5f + (0.5f * Mathf.Sin(now / 90f));
            ringAlpha = 0.4f + (0.6f * k);
            ringWidth = 3f + (3f * k);
            Text(_body, "still there?", rc + new Vector2(-200, 120), 28, Tokens.Ink, 400);
        }
        DrawArc(rc, (float)Constants.RingRadius, 0, Mathf.Tau, 72, Tokens.Ink.WithAlpha(ringAlpha), ringWidth, true);

        // false alarm: a small red tick under the ring, 300 ms, never a flash
        if (_falseAlarmTicks.Count > 0)
        {
            DrawLine(rc + new Vector2(0, 84), rc + new Vector2(0, 104), Tokens.Alert, 4f, true);
        }

        // the thin top line: time left and the ring-in meter
        var left = 1f - (playMs / (float)Constants.RunLengthMs);
        DrawRect(new Rect2(0, 0, 1920 * left, 4), Tokens.Muted.WithAlpha(0.7f));
        var secs = (int)Math.Ceiling((Constants.RunLengthMs - playMs) / 1000.0);
        Text(_data, $"0:{secs:00}", new Vector2(1720, 46), 26, Tokens.Muted, 180, HorizontalAlignment.Right);
        var fix = run.RingTicks == 0 ? 1f : run.RingInTicks / (float)run.RingTicks;
        DrawRect(new Rect2(40, 26, 160, 8), Tokens.Rule);
        DrawRect(new Rect2(40, 26, 160 * fix, 8), Tokens.Ink.WithAlpha(0.6f));
        Text(_data, "RING", new Vector2(212, 37), 18, Tokens.Muted, 100);

        DrawReticle();
    }

    private void DrawMinimap()
    {
        // an abstract, original top-down arena: two bases, three lanes, a river and jungle blocks, in rule lines
        var r = new Rect2((float)Constants.MinimapLeft, (float)Constants.MinimapTop, (float)Constants.MinimapSize, (float)Constants.MinimapSize);
        var a = r.Position;
        var s = r.Size.X;
        Vector2 P(float x, float y) => a + new Vector2(x * s, y * s);
        DrawRect(r, new Color("#121513"));
        var lane = Tokens.Rule.Lightened(0.22f);
        var river = new Color("#1B2A2A");

        // river: a soft S from the top-left corner to the bottom-right
        var rv = new Vector2[25];
        for (var i = 0; i < rv.Length; i++)
        {
            var u = i / 24f;
            rv[i] = P(0.04f + (0.92f * u), 0.04f + (0.92f * u) + (0.05f * Mathf.Sin(u * Mathf.Tau)));
        }
        DrawPolyline(rv, river, 14f, true);

        // jungle blocks in the four triangles between lanes and river
        foreach (var (x, y, w, h) in new[] { (0.24f, 0.30f, 0.12f, 0.08f), (0.36f, 0.16f, 0.08f, 0.10f), (0.62f, 0.56f, 0.12f, 0.08f), (0.56f, 0.74f, 0.08f, 0.10f),
                                              (0.22f, 0.58f, 0.10f, 0.08f), (0.30f, 0.72f, 0.08f, 0.06f), (0.66f, 0.30f, 0.10f, 0.08f), (0.70f, 0.20f, 0.06f, 0.06f) })
        {
            DrawRect(new Rect2(P(x, y), new Vector2(w * s, h * s)), Tokens.Rule.Lightened(0.06f));
        }

        // lanes: top (up the left edge, along the top), bottom (along the bottom, up the right edge), middle (diagonal)
        DrawPolyline([P(0.12f, 0.86f), P(0.12f, 0.20f), P(0.20f, 0.12f), P(0.86f, 0.12f)], lane, 5f, true);
        DrawPolyline([P(0.14f, 0.88f), P(0.80f, 0.88f), P(0.88f, 0.80f), P(0.88f, 0.14f)], lane, 5f, true);
        DrawLine(P(0.16f, 0.84f), P(0.84f, 0.16f), lane, 5f, true);

        // bases
        DrawRect(new Rect2(P(0.03f, 0.79f), new Vector2(0.18f * s, 0.18f * s)), Tokens.Rule.Lightened(0.12f));
        DrawRect(new Rect2(P(0.79f, 0.03f), new Vector2(0.18f * s, 0.18f * s)), Tokens.Rule.Lightened(0.12f));
        DrawRect(r, Tokens.Muted.WithAlpha(0.5f), false, 2f);
    }

    private void DrawResult(long now)
    {
        var p = _painter!;
        var r = p.Result;
        var t = (float)(now - _resultAtMs);
        var bloomDone = t >= p.BloomEndMs;
        var mapRight = MapArea.End.X;

        // header: the printout title, the rig and the seed (any run can be replayed from its seed and clicks)
        Text(_display, "FIELD MAP", new Vector2(MapArea.Position.X, 112), 72, Tokens.Ink, 600, HorizontalAlignment.Left);
        Text(_data, string.Create(Inv, $"{r.RefreshHz:0.##} Hz rig  ·  seed {r.Seed}"), new Vector2(mapRight - 640, 108), 20, Tokens.Muted, 640, HorizontalAlignment.Right);
        DrawLine(new Vector2(MapArea.Position.X, 132), new Vector2(mapRight, 132), Tokens.Rule, 2f);

        p.Draw(this, MapArea, t, _data, 1f, true, _display, string.Create(Inv, $"GLANCE  ·  {_callsign}  ·  seed {r.Seed}"));

        // the counted sentence under the map (red ink only for a named corner)
        var sentenceAlpha = Mathf.Clamp((t - p.BloomEndMs) / 400f, 0f, 1f);
        var f = r.Finding;
        var sentence = f.Sentence() + ".";
        // the headline carries the red; the counted sentence is the explanation, in ink
        DrawMultilineString(_body, new Vector2(MapArea.Position.X, 962), sentence, HorizontalAlignment.Left, MapArea.Size.X, 32, 2, Tokens.Ink.WithAlpha(sentenceAlpha));
        Text(_data, $"{BriefestCatch(r)}   ·   minimap {r.Minimap.Hits} of {r.Minimap.Shown}", new Vector2(MapArea.Position.X, 1012), 22, Tokens.Muted.WithAlpha(sentenceAlpha), MapArea.Size.X, HorizontalAlignment.Left);
        Text(_body, "A game, not a medical test.", new Vector2(MapArea.Position.X, 1058), 22, Tokens.Muted, 600, HorizontalAlignment.Left);

        // right column: callsign, score (or stamp), edge speed, reliability box
        var x = RightColumnX;
        var w = 1880 - x;
        Text(_display, _callsign, new Vector2(x, 112), 50, Tokens.Ink, w, HorizontalAlignment.Left);
        Text(_body, _rankLine ?? "", new Vector2(x, 156), 26, Tokens.Muted, w, HorizontalAlignment.Left);

        var u = Mathf.Clamp((t - p.BloomEndMs + 200) / 700f, 0f, 1f);
        Text(_body, "SCORE", new Vector2(x, 236), 20, Tokens.Muted, w, HorizontalAlignment.Left);
        if (r.Ranked && u > 0)
        {
            var shown = Mathf.RoundToInt(r.Score * FieldMapPainter.Ease(u));
            Text(_data, shown.ToString(Inv), new Vector2(x - 6, 350), 128, Tokens.Ink, w, HorizontalAlignment.Left);
        }
        else if (!r.Ranked)
        {
            var (stamp, why) = r.Stamp == Stamp.Unreliable
                ? ("UNRELIABLE", "too many false alarms to rank")
                : ("RING LOST", "cursor outside the ring half the run");
            Text(_display, stamp, new Vector2(x, 316), 64, Tokens.Alert, w, HorizontalAlignment.Left);
            Text(_body, why, new Vector2(x, 360), 24, Tokens.Muted, w, HorizontalAlignment.Left);
        }
        var edge = Mathf.RoundToInt(Mathf.Lerp(450f, r.EdgeSpeedMs, FieldMapPainter.Ease(u)));
        if (u > 0 && r.Ranked)
        {
            Text(_data, $"Edge speed {edge} ms", new Vector2(x, 420), 34, Tokens.After.Lerp(Tokens.Ink, u), w, HorizontalAlignment.Left);
            Text(_body, "lower is sharper", new Vector2(x, 456), 20, Tokens.Muted, w, HorizontalAlignment.Left);
        }
        else if (!r.Ranked)
        {
            // a stamped run's numbers are not comparable: the edge speed is withheld with the score
            Text(_data, "Edge speed —", new Vector2(x, 420), 34, Tokens.Muted, w, HorizontalAlignment.Left);
        }

        var box = new Rect2(x, 494, w, 276);
        DrawRect(box, Tokens.Rule, false, 2f);
        Text(_display, "RELIABILITY", new Vector2(x + 22, 534), 26, Tokens.Muted, w, HorizontalAlignment.Left);
        Row(x, w, 578, "Flares caught", string.Create(Inv, $"{r.FlaresCaught} of 36"), Tokens.Ink);
        Row(x, w, 618, "False alarms", r.FalseAlarms.ToString(Inv), r.FalseAlarms > 0 ? Tokens.Alert : Tokens.Ink);
        Row(x, w, 658, "Ring losses", r.RingLosses.ToString(Inv), Tokens.Ink);
        Row(x, w, 698, "Ring time", string.Create(Inv, $"{r.Fix * 100:0}%"), Tokens.Ink);
        Row(x, w, 738, "Median reaction", r.Ranked && r.MedianReactionMs > 0 ? $"{r.MedianReactionMs} ms" : "—", Tokens.Ink);

        if (_deltaLine is not null)
        {
            DrawMultilineString(_body, new Vector2(x, 818), _deltaLine, HorizontalAlignment.Left, w, 22, 4, Tokens.Ink.WithAlpha(sentenceAlpha));
        }

        // Again + the auto-reset ring
        var sinceResult = _session.InStateMs;
        var unlocked = sinceResult >= Constants.ResultInputLockMs;
        var hover = unlocked && AgainButton.HasPoint(GetGlobalMousePosition());
        var ink = Tokens.Ink.WithAlpha(unlocked ? 1f : 0.3f);
        if (hover)
        {
            DrawRect(AgainButton, Tokens.After);
        }
        else
        {
            DrawRect(AgainButton, ink, false, 3f);
        }
        Text(_display, "AGAIN", AgainButton.Position + new Vector2(0, 55), 46, hover ? Tokens.Bg : ink, AgainButton.Size.X);
        if (bloomDone)
        {
            var remaining = 1f - Mathf.Clamp((sinceResult - Constants.ResultBloomMs) / (float)Constants.ResultAutoResetMs, 0f, 1f);
            var rc = new Vector2(AgainButton.End.X + 50, AgainButton.GetCenter().Y);
            DrawArc(rc, 26, 0, Mathf.Tau, 48, Tokens.Rule, 4f, true);
            DrawArc(rc, 26, -Mathf.Pi / 2, (-Mathf.Pi / 2) + (Mathf.Tau * remaining), 48, Tokens.Muted, 4f, true);
            Text(_body, "next", new Vector2(rc.X + 36, rc.Y - 2), 20, Tokens.Muted, 100, HorizontalAlignment.Left);
            Text(_body, "player", new Vector2(rc.X + 36, rc.Y + 20), 20, Tokens.Muted, 100, HorizontalAlignment.Left);
        }
    }

    /// <summary>A positive line every run earns: the briefest flare caught, and where (a single sample, said as one).</summary>
    private static string BriefestCatch(RunResult r)
    {
        var best = Enumerable.Range(0, Constants.Locations).Where(i => r.BestMs[i] is not null).OrderBy(i => r.BestMs[i]).FirstOrDefault(-1);
        if (best < 0)
        {
            return "No flare caught this run";
        }
        var where = Geometry.IsMinimap(best)
            ? "in the minimap"
            : $"{Geometry.CornerName(Geometry.CornerOf(best)!.Value)}, {(Geometry.EccentricityRing(best) switch { 0 => "inner", 1 => "middle", _ => "outer" })} ring";
        return string.Create(Inv, $"Briefest flare caught: {Math.Round(r.BestMs[best]!.Value)} ms, {where}");
    }

    private void Row(float x, float w, float y, string label, string value, Color valueColor)
    {
        Text(_body, label, new Vector2(x + 22, y), 24, Tokens.Muted, w - 44, HorizontalAlignment.Left);
        Text(_data, value, new Vector2(x + 22, y), 26, valueColor, w - 44, HorizontalAlignment.Right);
    }

    private void DrawFlare(Vector2 pos, float radius, float alpha)
    {
        var size = radius * 2.6f;
        DrawTextureRect(_flareTex, new Rect2(pos - new Vector2(size / 2, size / 2), new Vector2(size, size)), false, Tokens.After.WithAlpha(alpha));
    }

    private void DrawReticle()
    {
        if (_sim)
        {
            return;
        }
        var m = GetGlobalMousePosition();
        DrawCircle(m, 5, Tokens.Ink, true, -1, true);
        DrawCircle(m, 11, Tokens.Ink.WithAlpha(0.5f), false, 1.5f, true);
    }

    private void Text(Font font, string text, Vector2 pos, int size, Color color, float width, HorizontalAlignment align = HorizontalAlignment.Center) =>
        DrawString(font, pos, text, align, width, size, color);

    private static SystemFont Fonts(params string[] names) => new() { FontNames = names, Antialiasing = TextServer.FontAntialiasing.Gray };

    /// <summary>Soft-edged amber disc: solid to 77% of the radius, then a short falloff (constant contrast, no glow halo).</summary>
    private static GradientTexture2D BuildFlareTexture()
    {
        var g = new Gradient();
        g.SetColor(0, Colors.White);
        g.SetOffset(0, 0f);
        g.SetColor(1, new Color(1, 1, 1, 0));
        g.SetOffset(1, 1f);
        g.AddPoint(0.74f, Colors.White);
        return new GradientTexture2D
        {
            Gradient = g,
            Width = 128,
            Height = 128,
            Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new Vector2(0.5f, 0.5f),
            FillTo = new Vector2(1f, 0.5f),
        };
    }
}
