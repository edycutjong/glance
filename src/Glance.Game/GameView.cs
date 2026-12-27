using System.Diagnostics;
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
public partial class GameView : Node2D, IBoardFeed
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Rect2 MapArea = new(40, 150, 1344, 756);
    private const float RightColumnX = 1428;
    private static readonly Rect2 AgainButton = new(RightColumnX, 966, 280, 76);

    private static readonly Rect2 RerollButton = new(RightColumnX + 250, 126, 200, 42);
    private LeaderboardStore? _store;
    private string _dataDir = "";
    private int _boardVersion;
    private string? _lastRecordedId;
    private string? _lastRunId;
    private string? _lastShownRunId;
    private bool _rerollUsed;
    private FieldMapPainter? _bestMap;
    private string? _bestMapId;
    private DateOnly _deckDay;
    private string _buildId = "dev";
    private string? _toast;
    private long _toastUntilMs;
    private bool _overlay;
    private bool _inlineWanted;
    private bool _reducedMotion;
    private bool _muted;
    private long _resetArmedAtMs = -100_000;
    private readonly Queue<string> _log = new();
    private readonly List<(Vector2 Pos, long AtMs, bool Minimap)> _pulses = [];
    private readonly List<long> _falseAlarmTicks = [];
    private ClickOutcome? _lastOutcome; // the UI self-test logs what the game made of each click it injects
    private SessionStateMachine _session = null!;
    private CallsignDeck _deck = null!;
    private string _callsign = "";
    private string? _rankLine;
    private string? _deltaLine;
    private FieldMapPainter? _painter;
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
    // feel: procedural sound + button press feedback (P1d)
    private Sfx? _sfx;
    private int _countDigit;
    private int _ringLossesHeard;
    private int _bloomDots;
    private bool _bloomFinal;
    private bool _hoverAgain;
    private bool _hoverName;
    private long _pressAtMs = -1_000_000;
    private long _againAtMs = -1_000_000;
    private string _printStamp = "";
    private Rect2[]? _attractClear;

    // ---------------- monitor 2: the live map, 10 s behind the run (LiveMapQueue, Junie J4) ----------------
    /// <summary>One run as monitor 2 sees it: who, what was caught when (run time), and its finished map for the hold.</summary>
    public sealed class LiveRun(string callsign, Run source)
    {
        public string Callsign { get; set; } = callsign;
        public Run? Source { get; set; } = source;
        public List<(int TimeMs, int Location)> Catches { get; } = [];
        public int ClicksSeen { get; set; }
        public FieldMapPainter? Painter { get; set; }
        public string? Line { get; set; }
        public bool Ranked { get; set; }
    }

    private readonly LiveMapQueue _live = new();
    private readonly Dictionary<string, LiveRun> _liveRuns = new(StringComparer.Ordinal);
    private readonly Queue<string> _liveOrder = new();
    private string? _liveCurrent;
    private string? _liveHoldId;
    private int _liveSeq;
    private long _livePlayStartMs;

    /// <summary>What monitor 2 shows this frame (Idle, Painting run X at cursor t, or Holding X's finished map).</summary>
    public LiveFrame LiveNow { get; private set; }

    public LiveRun? LiveRunOf(string? id) => id is not null && _liveRuns.TryGetValue(id, out var r) ? r : null;

    /// <summary>During the first 10 s of a run: ms until monitor 2 starts painting it (0 once painting or idle).</summary>
    public long LiveStartsInMs => _liveCurrent is not null && _session.State == SessionState.Playing && LiveNow.RunId != _liveCurrent
        ? Math.Max(0, _livePlayStartMs + LiveMapQueue.DelayMs - NowMs())
        : 0;

    /// <summary>Cues played this process (null when headless: no audio device, no sound).</summary>
    public IReadOnlyDictionary<string, int>? SoundLog => _sfx?.Played;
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

    private double _lingerSeconds;

    /// <summary>A bot run stays in attract this long after its last session, then quits (b-roll recording).</summary>
    public void LingerAfterLoop(double seconds) => _lingerSeconds = seconds;

    /// <summary>After the bot's sessions: press every operator key through Godot's input pipeline and check its effect.</summary>
    public void SelfTestKeys(string exportDir) => _keyTest = exportDir;

    private string? _keyTest;
    private int _keyStep = -1;
    private readonly List<string> _keyResults = [];
    private int _keyFails;

    private static void Press(Key key, bool chord = false) =>
        Input.ParseInputEvent(new InputEventKey { Keycode = key, Pressed = true, CtrlPressed = chord, ShiftPressed = chord });

    private void Check(string name, bool ok)
    {
        _keyResults.Add(name + (ok ? "=ok" : "=FAIL"));
        _keyFails += ok ? 0 : 1;
    }

    /// <summary>One key per frame, each followed by a check of what it should have done.</summary>
    private void StepKeyTest()
    {
        var csvBefore = Directory.Exists(_keyTest!) ? Directory.GetFiles(_keyTest!, "glance-*.csv").Length : 0;
        switch (_keyStep++)
        {
            case 0: Press(Key.F1); break;
            case 1: Check("F1_overlay", _overlay); Press(Key.Key1, chord: true); break;
            case 2: Check("CtrlShift1_overlay_off", !_overlay); Press(Key.F6); break;
            case 3: Check("F6_reduced_motion", _reducedMotion); Press(Key.F5); break;
            case 4: Check("F5_mute", _muted && AudioServer.IsBusMute(0)); Press(Key.Key5, chord: true); break;
            case 5: Check("CtrlShift5_unmute", !_muted && !AudioServer.IsBusMute(0)); _keyCount = _store!.TodayCount; Press(Key.F4); break;
            case 6:
                var csv = Directory.GetFiles(_keyTest!, "glance-*.csv").OrderBy(f => f, StringComparer.Ordinal).LastOrDefault();
                var lines = csv is null ? [] : File.ReadAllLines(csv);
                Check("F4_csv", lines.Length == _keyCount + 1 && lines[0] == Board.CsvHeader);
                Press(Key.F3);
                break;
            case 7: Check("F3_once_keeps_day", _store!.TodayCount == _keyCount); Press(Key.Key3, chord: true); break;
            case 8:
                var archived = Directory.GetFiles(Path.Combine(_store!.DataDirectory, "archive"), "day-*.jsonl").Length;
                Check("F3_twice_archives", _store.TodayCount == 0 && archived >= 1 && _store.TopToday().Count == 0);
                _f2Before = _inlineWanted;
                Press(Key.F2);
                break;
            case 9:
                // single-screen board (InlineBoard set): F2 flips it; board on a second screen or headless: F2 only toasts
                Check(InlineBoard is null ? "F2_second_screen_noop" : "F2_toggles_board", InlineBoard is null ? _inlineWanted == _f2Before : _inlineWanted != _f2Before);
                if (InlineBoard is not null) { Press(Key.F2); } // restore
                _keyStep++;
                goto case 10;
            case 10:
                GD.Print(string.Create(Inv, $"KEYS {(_keyFails == 0 ? "PASS" : "FAIL")} {string.Join(' ', _keyResults)} csv_before={csvBefore}"));
                if (_keyFails > 0)
                {
                    GetTree().Quit(1);
                    _keyStep = -1;
                    break;
                }
                Press(Key.Q, chord: true); // the operator's quit: exit code 0, which the booth launcher treats as "stop"
                break;
            case < 40:
                break; // Quit() takes effect at the end of the frame; still running 30 frames later = it did not quit
            default:
                GD.Print("KEYS FAIL Ctrl+Shift+Q did not quit");
                GetTree().Quit(1);
                _keyStep = -1;
                break;
        }
    }

    private int _keyCount;
    private bool _f2Before;

    /// <summary>Where the leaderboard lives (default user://glance/; bots and checks pass their own).</summary>
    public void UseDataDir(string dir) => _dataDir = dir;

    /// <summary>Single-screen booths: the board drawn inside this window between runs (F2; on by default there).</summary>
    public LeaderboardView? InlineBoard
    {
        get => _inlineBoard;
        set
        {
            _inlineBoard = value;
            _inlineWanted = value is not null;
        }
    }

    private LeaderboardView? _inlineBoard;

    /// <summary>The second screen's index for the F1 overlay (-1 = none).</summary>
    public int SecondScreen { get; set; } = -1;

    public ILeaderboardStore? Store => _store;
    public int BoardVersion => _boardVersion;
    public string? LastRecordedId => _lastRecordedId;
    public SessionState State => _session.State;
    public int PlayMs => _session.PlayMs;
    public string Callsign => _callsign;
    public bool ReducedMotion => _reducedMotion;
    public FieldMapPainter? JustIn => _justIn;
    public long JustInAtMs => _justInAtMs;
    public long ClockMs => NowMs();
    public string? JustInLine => _justInLine;
    public string? Problem => _problem;

    private FieldMapPainter? _justIn;
    private long _justInAtMs;
    private string? _justInLine;
    private string? _problem;
    private long _lastDayCheckMs;
    private readonly List<string> _sittingRunIds = [];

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
        _display = Tokens.Display();
        _body = Tokens.Body();
        _data = Tokens.Data();
        _flareTex = BuildFlareTexture();
        if (!_headless)
        {
            _sfx = new Sfx { Name = "Sfx" };
            AddChild(_sfx);
        }

        _buildId = BuildId();
        OpenStore();
        _session = new SessionStateMachine(NextSeed, _refreshHz);
        _exampleGhost = new FieldMapPainter(Scorer.Score(BotPlayer.Demo(ExampleSeed, BotProfile.BlindLowerRight, _refreshHz)));
        _session.StateChanged += OnStateChanged;
        _session.RunFinished += OnRunFinished;
        _session.RunAborted += () =>
        {
            GD.Print($"RUN ABORTED idle t={NowMs()}");
            if (_soak)
            {
                _sessionsDone++; // an aborted walk-away is still a session of the soak (not a recorded run)
            }
            if (_liveCurrent is not null)
            {
                _live.RunEnded(_liveCurrent, NowMs(), completed: false);
                _liveCurrent = null;
            }
        };
        GD.Print(string.Create(Inv, $"GLANCE game refresh_hz={_refreshHz} sim={_sim} bot={_botProfile?.Slug() ?? "none"}"));
    }

    private static string BuildId()
    {
        var info = typeof(GameView).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        var plus = info?.IndexOf('+', StringComparison.Ordinal) ?? -1;
        return plus >= 0 && info!.Length > plus + 7 ? info.Substring(plus + 1, 7) : "dev";
    }

    private FileStream? _dirLock;

    private void OpenStore()
    {
        var dir = string.IsNullOrEmpty(_dataDir) ? ProjectSettings.GlobalizePath(_botProfile is null ? "user://glance" : "user://glance-bot") : _dataDir;
        try
        {
            // one process per data directory: the store is single-writer, and a second launch (a double-click, a demo
            // pointed at the booth folder) would interleave writes. The OS drops the lock when the process dies, so the
            // watchdog's relaunch after a crash is never blocked.
            Directory.CreateDirectory(dir);
            try
            {
                _dirLock = new FileStream(Path.Combine(dir, ".glance.lock"), FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                throw new IOException("another GLANCE is already using " + dir);
            }
            _store = new LeaderboardStore(dir, () => DateTimeOffset.Now);
            var rec = _store.Recovery;
            var bad = rec.TruncatedLines + rec.GarbageLines + rec.WrongVersionLines + rec.DuplicateIds;
            Log(string.Create(Inv, $"STORE dir={dir} today={_store.TodayCount} ranked={_store.TopToday(int.MaxValue).Count} truncated={rec.TruncatedLines} garbage={rec.GarbageLines} wrong_version={rec.WrongVersionLines} duplicates={rec.DuplicateIds} orphans={rec.OrphanTraces} missing_traces={rec.MissingTraces}"));
            if (bad > 0)
            {
                Toast(string.Create(Inv, $"leaderboard file recovered: {bad} bad {(bad == 1 ? "line" : "lines")} skipped"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // never fatal: the game still plays, it just cannot keep scores (and says so)
            _store = null;
            Log("STORE ERROR " + ex.Message);
            Toast("leaderboard unavailable: " + ex.Message);
            _problem = "scores unavailable: " + ex.Message;
        }
        NewDeckIfNewDay(force: true);
        RefreshBoard();
    }

    private void NewDeckIfNewDay(bool force = false)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (!force && today == _deckDay)
        {
            return;
        }
        _deckDay = today;
        var day = ulong.Parse(today.ToString("yyyyMMdd", Inv), Inv);
        // after an F3 reset the archived names are not in today's file any more: salt the order with the number of
        // resets today so the fresh board does not replay the morning's callsigns
        var archive = _store is null ? "" : Path.Combine(_store.DataDirectory, "archive");
        var resets = Directory.Exists(archive) ? Directory.GetFiles(archive, "day-" + today.ToString("yyyy-MM-dd", Inv) + "*.jsonl").Length : 0;
        _deck = new CallsignDeck(day + ((ulong)resets * 0x9E3779B97F4A7C15UL), _store?.UsedCallsigns);
        if (!force)
        {
            Log("DAY rollover " + today.ToString("yyyy-MM-dd", Inv));
            LiveReset();
            _justIn = null; // yesterday's run must not sit under "0 runs today"
            _justInLine = null;
            RefreshBoard();
        }
    }

    /// <summary>Re-reads today's board: bumps the version monitor 2 watches and rebuilds the ghost of the day's best human map.</summary>
    private LeaderboardEntry? _bestEntry;

    private void RefreshBoard()
    {
        _boardVersion++;
        if (_store is null)
        {
            _bestMap = null;
            _bestMapId = null;
            _bestEntry = null;
            return;
        }
        var best = _store.TopToday(int.MaxValue).Select(r => r.Entry).FirstOrDefault(e => !e.Bot || _botProfile is not null);
        _bestEntry = best; // the attract line and the ghost map name the same run (a bot never takes a human's line)
        if (best?.Id == _bestMapId)
        {
            return;
        }
        _bestMapId = best?.Id;
        var trace = best is null ? null : _store.LoadTrace(best.Id);
        try
        {
            _bestMap = trace is null ? null : new FieldMapPainter(Run.Replay(trace));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException or OutOfMemoryException)
        {
            // a trace that parses as JSON but does not describe a playable run (hand-edited or from a future version):
            // the attract background falls back to the example map instead of taking the booth down
            Log("BEST MAP replay skipped " + _bestMapId + ": " + ex.GetType().Name);
            _bestMap = null;
        }
    }

    private void Log(string line)
    {
        GD.Print(line);
        _log.Enqueue(DateTime.Now.ToString("HH:mm:ss ", Inv) + line);
        while (_log.Count > 5)
        {
            _log.Dequeue();
        }
    }

    private void Toast(string text, long ms = 5_000)
    {
        _toast = text;
        _toastUntilMs = NowMs() + ms;
        GD.Print("TOAST " + text);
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

    /// <summary>Bot runs and the UI self-test step the clock by the fixed frame delta, so their timing does not depend on machine load.</summary>
    private bool FrameClock => _sim || _uiTest is not null;

    private long NowMs() => FrameClock ? (long)_simNowMs : (long)(Time.GetTicksUsec() / 1000);

    public override void _Process(double delta)
    {
        var soakFrameStart = Stopwatch.GetTimestamp();
        if (FrameClock)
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
        if (_uiTest is not null)
        {
            StepUiTest(NowMs());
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
        var before = _session.State;
        var swu = System.Diagnostics.Stopwatch.StartNew();
        _session.Update(now);
        if (before == SessionState.Playing && _session.State == SessionState.Result)
        {
            GD.Print(string.Create(Inv, $"RESULT_FRAME update_ms={swu.Elapsed.TotalMilliseconds:0.0}"));
        }
        Sound(now);
        UpdateLive(now);
        var wall = (long)Time.GetTicksMsec();
        if (_session.State == SessionState.Attract && wall - _lastDayCheckMs > 5_000)
        {
            // a booth left idle overnight: roll the deck and the board at midnight, not at the next click
            _lastDayCheckMs = wall;
            NewDeckIfNewDay();
        }
        if (_keyStep >= 0)
        {
            StepKeyTest();
        }
        if (InlineBoard is not null)
        {
            // single-screen booths: the board only between runs, never during play
            // and not before today's first score: until then the attract screen (sentence + live demo) teaches the task
            InlineBoard.Visible = _inlineWanted && _session.State == SessionState.Attract && (_store?.TodayCount ?? 0) > 0;
        }
        MaybeCapture(now);
        _pulses.RemoveAll(p => now - p.AtMs > 420);
        _falseAlarmTicks.RemoveAll(t => now - t > 300);
        if (!_headless)
        {
            QueueRedraw();
        }
        if (_soak)
        {
            SoakFrameEnd(soakFrameStart);
        }
    }

    private bool InsideRing()
    {
        var c = _session.Run!.Schedule.RingCenterAt(_session.PlayMs);
        return Pointer.DistanceTo(new Vector2((float)c.X, (float)c.Y)) <= Constants.RingRadius;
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
        // operator keys work in every mode (the key self-test drives them through this same path)
        if (@event is InputEventKey { Pressed: true, Echo: false } key && OperatorKey(key))
        {
            GetViewport().SetInputAsHandled();
            return;
        }
        if (_botProfile is not null)
        {
            return;
        }
        if (_uiTest is not null && @event is InputEventMouse && @event.Device != UiTestDevice)
        {
            return; // the UI self-test answers only its own injected mouse events, never a real mouse on this machine
        }
        var now = NowMs();
        switch (@event)
        {
            case InputEventMouseMotion:
                if (_session.State == SessionState.Playing)
                {
                    // same as the click path: sample the ring up to now BEFORE Activity(), because Activity() can end the
                    // run, and Run.Finish() counts every tick not yet fed as "outside the ring"
                    FeedRingTicks(now, InsideRing());
                }
                _session.Activity(now);
                break;
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } mb:
                if (_session.State == SessionState.Result)
                {
                    if (RerollOffered && RerollButton.HasPoint(Pointer))
                    {
                        _pressAtMs = NowMs();
                        _sfx?.Play(Sfx.Cue.Press);
                        Reroll();
                    }
                    else if (AgainButton.HasPoint(Pointer))
                    {
                        if (_session.InStateMs >= Constants.ResultInputLockMs)
                        {
                            _sfx?.Play(Sfx.Cue.Press);
                            _againAtMs = NowMs();
                        }
                        _session.Again(now);
                    }
                    break;
                }
                if (_session.State == SessionState.Playing)
                {
                    FeedRingTicks(now, InsideRing());
                }
                else if (_session.State == SessionState.Attract)
                {
                    Log(string.Create(Inv, $"START click at {mb.Position.X:0},{mb.Position.Y:0} device={mb.Device} t={now}"));
                }
                Feedback(_session.Click(now), now);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Operator keys (architecture.md): F1 overlay, F2 board on this screen, F3 reset day (press twice), F4 CSV to the
    /// desktop, F5 mute, F6 reduced motion; each also on Ctrl+Shift+1..6 because Mac keyboards send the F-row to the
    /// system; Ctrl+Shift+Q quits with exit code 0 (the booth launcher stops instead of relaunching).
    /// </summary>
    private bool OperatorKey(InputEventKey key)
    {
        var chord = key.CtrlPressed && key.ShiftPressed;
        var n = key.Keycode switch
        {
            Key.F1 => 1, Key.F2 => 2, Key.F3 => 3, Key.F4 => 4, Key.F5 => 5, Key.F6 => 6,
            Key.Key1 when chord => 1, Key.Key2 when chord => 2, Key.Key3 when chord => 3,
            Key.Key4 when chord => 4, Key.Key5 when chord => 5, Key.Key6 when chord => 6,
            Key.Q when chord => 9,
            _ => 0,
        };
        switch (n)
        {
            case 1:
                _overlay = !_overlay;
                break;
            case 2:
                if (InlineBoard is null)
                {
                    Toast("the leaderboard is on screen " + SecondScreen.ToString(Inv));
                    break;
                }
                _inlineWanted = !_inlineWanted;
                Toast(_inlineWanted ? "leaderboard on this screen between runs" : "leaderboard hidden");
                Log("F2 inline_board=" + _inlineWanted);
                break;
            case 3:
                ResetDay();
                break;
            case 4:
                ExportCsv();
                break;
            case 5:
                _muted = !_muted;
                AudioServer.SetBusMute(0, _muted);
                Toast(_muted ? "sound muted" : "sound on");
                Log("F5 muted=" + _muted);
                break;
            case 6:
                _reducedMotion = !_reducedMotion;
                Toast(_reducedMotion ? "reduced motion on" : "reduced motion off");
                Log("F6 reduced_motion=" + _reducedMotion);
                break;
            case 9:
                Log("QUIT operator");
                GetTree().Quit(0);
                break;
            default:
                return false;
        }
        return true;
    }

    private void ResetDay()
    {
        var t = (long)Time.GetTicksMsec();
        if (_store is null)
        {
            return;
        }
        if (_session.State is SessionState.Countdown or SessionState.Playing)
        {
            Toast("reset day waits until the run ends");
            return;
        }
        if (t - _resetArmedAtMs > 3_000)
        {
            _resetArmedAtMs = t;
            Toast(string.Create(Inv, $"press F3 again within 3 s to archive today's {_store.TodayCount} runs and start a fresh board"), 3_000);
            return;
        }
        _resetArmedAtMs = -100_000;
        var count = _store.TodayCount;
        try
        {
            _store.ArchiveDay();
            Log(string.Create(Inv, $"RESET DAY archived={count}"));
            Toast(string.Create(Inv, $"day archived: {count} runs moved to archive/ (nothing deleted)"));
            _lastRecordedId = null;
            _lastRunId = null;
            _lastShownRunId = null;
            _sittingRunIds.Clear();
            LiveReset();
            _justIn = null;
            _rankLine = "day archived";
            NewDeckIfNewDay(force: true);
            RefreshBoard();
        }
        catch (IOException ex)
        {
            Toast("reset failed: " + ex.Message);
        }
    }

    private void ExportCsv()
    {
        if (_store is null)
        {
            return;
        }
        var desktop = _keyTest ?? OS.GetSystemDir(OS.SystemDir.Desktop);
        var dir = string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop) ? ProjectSettings.GlobalizePath("user://glance") : desktop;
        var path = Path.Combine(dir, DateTime.Now.ToString("'glance-'yyyy-MM-dd'-'HHmm'.csv'", Inv));
        try
        {
            File.WriteAllText(path, Board.Csv(_store.TodayEntries(), _store.TopToday(int.MaxValue)));
            Log("CSV " + path);
            Toast(string.Create(Inv, $"exported {_store.TodayCount} runs to {path}"), 6_000);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Toast("export failed: " + ex.Message);
        }
    }

    private void Feedback(ClickOutcome? outcome, long now)
    {
        _lastOutcome = outcome;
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
                _sfx?.Play(CatchCue(slot.Location));
                break;
            case ClickOutcome.WarmupHit:
                var t = run.Clicks[^1].TimeMs;
                var w = Schedule.Warmup.Where(x => t >= x.OnsetMs).MaxBy(x => x.OnsetMs);
                if (w is not null)
                {
                    var wp = Geometry.Location(w.Location);
                    _pulses.Add((new Vector2((float)wp.X, (float)wp.Y), now, false));
                    _sfx?.Play(CatchCue(w.Location));
                }
                break;
            case ClickOutcome.FalseAlarm or ClickOutcome.CatchFalseAlarm:
                _falseAlarmTicks.Add(now);
                _sfx?.Play(Sfx.Cue.FalseAlarm, -3f);
                break;
            default:
                break; // throttled, echo, ignored: no feedback by design
        }
    }

    private static Sfx.Cue CatchCue(int location) => Geometry.EccentricityRing(location) switch
    {
        -1 => Sfx.Cue.CatchMinimap,
        0 => Sfx.Cue.CatchInner,
        1 => Sfx.Cue.CatchMiddle,
        _ => Sfx.Cue.CatchOuter,
    };

    /// <summary>
    /// Every sound that is driven by time rather than a click: the countdown, a ring loss, the printout and its
    /// bloom (one rising dot per caught spot), and the finding landing (a stamp for red ink, an open fifth for an
    /// even field). Never a sound at a flare's onset.
    /// </summary>
    private void Sound(long now)
    {
        if (_sfx is null)
        {
            return;
        }
        switch (_session.State)
        {
            case SessionState.Countdown:
                var digit = 3 - (int)(_session.InStateMs / 1000);
                if (digit != _countDigit && digit is >= 1 and <= 3)
                {
                    _countDigit = digit;
                    _sfx.Play(Sfx.Cue.Count, -4f);
                }
                break;
            case SessionState.Playing when _session.Run is { } run:
                if (run.RingLosses > _ringLossesHeard)
                {
                    _ringLossesHeard = run.RingLosses;
                    _sfx.Play(Sfx.Cue.RingLost, -4f);
                }
                break;
            case SessionState.Result when _painter is { } p:
                var t = _reducedMotion ? float.MaxValue : now - _resultAtMs;
                if (!_reducedMotion)
                {
                    while (_bloomDots < p.RevealTimesMs.Count && t >= p.RevealTimesMs[_bloomDots])
                    {
                        _sfx.Dot(_bloomDots, p.RevealTimesMs.Count);
                        _bloomDots++;
                    }
                }
                if (!_bloomFinal && t >= p.BloomEndMs)
                {
                    _bloomFinal = true;
                    if (p.Result.Finding.Kind == FindingKind.Named || !p.Result.Ranked)
                    {
                        _sfx.Play(Sfx.Cue.Stamp);
                    }
                    else if (p.Result.Finding.Kind == FindingKind.EvenField)
                    {
                        _sfx.Play(Sfx.Cue.Even, -2f);
                    }
                }
                var m = Pointer;
                var hA = _session.InStateMs >= Constants.ResultInputLockMs && AgainButton.HasPoint(m);
                var hN = RerollOffered && RerollButton.HasPoint(m);
                if ((hA && !_hoverAgain) || (hN && !_hoverName))
                {
                    _sfx.Play(Sfx.Cue.Hover, -6f);
                }
                _hoverAgain = hA;
                _hoverName = hN;
                break;
            default:
                break;
        }
    }

    private void UpdateLive(long now)
    {
        if (LiveRunOf(_liveCurrent) is { Source: { } run } lr)
        {
            SyncCatches(lr, run);
        }
        var f = _live.At(now);
        LiveNow = f;
        if (f.Started)
        {
            GD.Print(string.Create(Inv, $"LIVE paint_started run={f.RunId} skip_ms={f.SkipMs} t={now}"));
        }
        if (f.Mode == LiveMode.Holding && f.RunId != _liveHoldId)
        {
            // the map on monitor 2 has caught up with the end of the run: it resolves into the finished printout
            // (misses, finding) and holds; ranked runs only (monitor 2 never shows a stamp)
            _liveHoldId = f.RunId;
            if (LiveRunOf(f.RunId) is { Ranked: true, Painter: { } p } h)
            {
                _justIn = p;
                _justInAtMs = NowMs();
                _justInLine = h.Line;
            }
            GD.Print(string.Create(Inv, $"LIVE hold run={f.RunId} t={now}"));
        }
    }

    private static void SyncCatches(LiveRun lr, Run run)
    {
        for (; lr.ClicksSeen < run.Clicks.Count; lr.ClicksSeen++)
        {
            var c = run.Clicks[lr.ClicksSeen];
            if (c.Outcome == ClickOutcome.Hit)
            {
                lr.Catches.Add((c.TimeMs, run.Schedule.Slots[c.SlotIndex].Location));
            }
        }
    }

    private void LiveReset()
    {
        _live.Reset();
        _liveRuns.Clear();
        _liveOrder.Clear();
        _liveCurrent = null;
        _liveHoldId = null;
        LiveNow = default;
    }

    private static string FindingLine(RunResult result) => result.Finding.Kind switch
    {
        FindingKind.Named => string.Create(Inv, $"least noticed: {Geometry.CornerName(result.Finding.Corner!.Value)}, {result.Finding.Corners[(int)result.Finding.Corner.Value].Hits} of 8"),
        FindingKind.EvenField => "even field: no corner stood out",
        _ => "too few flares caught to compare corners",
    };

    private bool RerollOffered => !_rerollUsed && _store is not null && _lastRunId is not null;

    private void OnStateChanged(SessionState from, SessionState to)
    {
        GD.Print(string.Create(Inv, $"STATE {from}->{to} t={NowMs()}"));
        SoakNoteTransition(from, to);
        switch (to)
        {
            case SessionState.Playing:
                _sfx?.Play(Sfx.Cue.Go, -3f);
                _ringLossesHeard = 0;
                _liveCurrent = string.Create(Inv, $"live-{++_liveSeq}");
                _liveRuns[_liveCurrent] = new LiveRun(_callsign, _session.Run!);
                _liveOrder.Enqueue(_liveCurrent);
                while (_liveOrder.Count > 6)
                {
                    _liveRuns.Remove(_liveOrder.Dequeue()); // long gone from monitor 2
                }
                _livePlayStartMs = NowMs();
                _live.RunStarted(_liveCurrent, _livePlayStartMs);
                break;
            case SessionState.Countdown:
                if (_lastShownRunId is not null)
                {
                    // the replay number: next_run_started - field_map_shown, joined on the run whose map was shown.
                    // Only an "Again" (same sitting) is a replay; a new player after the result timed out is not
                    if (_session.PreviousInSitting is not null)
                    {
                        AppendEvent(_lastShownRunId, "next_run_started");
                    }
                    _lastShownRunId = null;
                }
                if (_session.PreviousInSitting is null)
                {
                    NewDeckIfNewDay();
                    _callsign = _deck.Draw();
                    _lastRunId = null;
                    _sittingRunIds.Clear();
                    _rerollUsed = false; // one reroll per player (sitting), not per run
                }
                // (the previous run's JUST IN card is NOT cut here: monitor 2 holds it, then the live queue moves on)
                _deltaLine = null;
                _ringTicksFed = 0;
                _countDigit = 0;
                if (_botProfile is { } profile0)
                {
                    var profile = _soak ? SoakBeginSession() : profile0;
                    _botRun = BotPlayer.Demo(_session.Run!.Seed, profile, _refreshHz);
                    _botRing = RingFromTrace(_botRun.Trace());
                    _botClick = 0;
                }
                if (!FrameClock)
                {
                    Input.MouseMode = Input.MouseModeEnum.ConfinedHidden;
                }
                break;
            case SessionState.Result:
                _sfx?.Play(Sfx.Cue.RunEnd, -2f);
                if (!_reducedMotion)
                {
                    _sfx?.Play(Sfx.Cue.Print, 3f);
                }
                _bloomDots = 0;
                _bloomFinal = false;
                // the Field Map starts printing now; the run is only handed to the store after this handler returns
                // (Session raises RunFinished after the state change), so the event is written for THIS run in RecordRun,
                // stamped with this moment (the old code wrote it here for the previous run of the sitting)
                _mapShownAtUnixMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                if (!FrameClock)
                {
                    Input.MouseMode = Input.MouseModeEnum.Visible;
                }
                break;
            case SessionState.Attract:
                _painter = null;
                NewDeckIfNewDay();
                _attractSinceMs = NowMs();
                if (!FrameClock)
                {
                    Input.MouseMode = Input.MouseModeEnum.Visible;
                }
                if (_botProfile is not null && _sessionsDone >= _sessionsWanted)
                {
                    GD.Print(string.Create(Inv, $"LOOP {(_mismatches == 0 ? "PASS" : "FAIL")} sessions={_sessionsDone} mismatches={_mismatches} back_in_attract=true live_run={_session.Run is not null}"));
                    if (_soak)
                    {
                        SoakBoardControl();
                    }
                    if (_keyTest is not null && _mismatches == 0)
                    {
                        _keyStep = 0; // the operator-key self-test runs next, then quits
                    }
                    else if (_lingerSeconds > 0 && _mismatches == 0)
                    {
                        GetTree().CreateTimer(_lingerSeconds).Timeout += () => GetTree().Quit(0);
                    }
                    else if (_captureDir is not null && !_headless && _mismatches == 0)
                    {
                        // capture runs idle in attract long enough for JUST IN to expire, so the resting board is captured too
                        GetTree().CreateTimer(LeaderboardView.JustInMs / 1000.0 + 4.0).Timeout += () => GetTree().Quit(0);
                    }
                    else
                    {
                        GetTree().Quit(_mismatches == 0 ? 0 : 1);
                    }
                }
                break;
            default:
                break;
        }
    }

    private void OnRunFinished(RunResult result)
    {
        _resultAtMs = NowMs();
        _printStamp = DateTime.Now.ToString("ddd d MMM  HH:mm", Inv).ToUpperInvariant(); // the printout's own date line
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _painter = new FieldMapPainter(result);
        var painterMs = sw.Elapsed.TotalMilliseconds;
        var previous = _session.PreviousInSitting;
        _deltaLine = previous is null ? null : SittingDelta.Line(previous, result);
        // short: this line shares a row with the NEW NAME button (the score block below already says the score is withheld)
        _rankLine = result.Ranked ? "not saved" : "not ranked";
        RecordRun(result);
        var recordMs = sw.Elapsed.TotalMilliseconds - painterMs;
        if (LiveRunOf(_liveCurrent) is { } lr)
        {
            if (lr.Source is { } src)
            {
                SyncCatches(lr, src);
            }
            lr.Source = null;
            lr.Painter = _painter;
            lr.Line = FindingLine(result);
            lr.Ranked = result.Ranked && _problem is null && _store is not null;
            _live.RunEnded(_liveCurrent!, NowMs(), completed: true);
        }
        GD.Print(string.Create(Inv, $"RESULT_COST painter_ms={painterMs:0.0} record_ms={recordMs:0.0} total_ms={sw.Elapsed.TotalMilliseconds:0.0}"));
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

    private void RecordRun(RunResult result)
    {
        if (_store is null)
        {
            return;
        }
        try
        {
            var id = _store.NewId();
            var againOf = previousIsAgain() ? _lastRunId : null;
            var entry = LeaderboardEntry.From(result, id, DateTimeOffset.Now, _callsign, againOf, _buildId, _botProfile is not null);
            try
            {
                _store.Record(entry, result.Trace);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && _store.TodayEntries().Any(e => e.Id == id))
            {
                // the run line is already committed and fsynced; only the rebuildable snapshot write failed, so the run
                // is saved (the next open or record rebuilds the snapshot from the log)
                Log("SNAPSHOT ERROR (run committed): " + ex.Message);
            }
            _lastRecordedId = id;
            _lastRunId = id;
            if (_mapShownAtUnixMs is { } shownAt)
            {
                AppendEvent(id, "field_map_shown", shownAt);
                _lastShownRunId = id;
                _mapShownAtUnixMs = null;
            }
            _sittingRunIds.Add(id);
            _problem = null;
            if (result.Ranked && _store.RankOf(id) is { } rank)
            {
                _rankLine = string.Create(Inv, $"#{rank.Rank} of {rank.Total} today");
            }
            Log(string.Create(Inv, $"SAVED id={id} callsign={_callsign} ranked={result.Ranked} today={_store.TodayCount}"));
            RefreshBoard();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            Log("SAVE ERROR " + ex.Message);
            Toast("this run could not be saved: " + ex.Message, 8_000);
            _problem = "last run not saved: " + ex.Message;
        }

        bool previousIsAgain() => _session.PreviousInSitting is not null && _lastRunId is not null;
    }

    private long? _mapShownAtUnixMs;

    private void AppendEvent(string runId, string type, long? atUnixMs = null)
    {
        try
        {
            _store?.AppendEvent(runId, type, atUnixMs ?? DateTimeOffset.Now.ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an event is a later, optional fact: it must never stop a finished run from being saved (the Result
            // state handler calls this before the run is handed to the store)
            Log("EVENT ERROR " + ex.Message);
        }
    }

    private void Reroll()
    {
        if (_rerollUsed || _store is null || _lastRunId is null)
        {
            return;
        }
        var next = _deck.Draw();
        var renamed = 0;
        foreach (var id in _sittingRunIds)
        {
            try
            {
                _store.RerollCallsign(id, next); // every run of this sitting: one player, one name on the board
                renamed++;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                // e.g. a sitting that crossed midnight: yesterday's run is not in today's file; rename the rest
                Log("REROLL skipped " + id + ": " + ex.Message);
            }
        }
        if (renamed == 0)
        {
            Toast("could not change the name");
            RefreshBoard(); // a rename can fail after the store already applied it in memory: show what the store holds
            return;
        }
        _rerollUsed = true;
        foreach (var lr in _liveRuns.Values.Where(l => l.Callsign == _callsign))
        {
            lr.Callsign = next; // monitor 2 shows the new name on this sitting's live and held maps too
        }
        _callsign = next;
        Log(string.Create(Inv, $"REROLL {next} runs={renamed}"));
        RefreshBoard();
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
            SessionState.Result when _painter is not null && !_captured.Contains($"s{n}-print") && now - _resultAtMs > FieldMapPainter.PrintMs * 0.55f => "print",
            SessionState.Result when _painter is not null && now - _resultAtMs > _painter.BloomEndMs * 0.45f => "bloom",
            SessionState.Result when _painter is not null && now - _resultAtMs > _painter.BloomEndMs + 1_400 => "result",
            _ => null,
        };
        if (key is null)
        {
            return;
        }
        if (s == SessionState.Result && key == "print" && now - _resultAtMs > _painter!.BloomEndMs * 0.45f)
        {
            key = "bloom"; // a slow frame skipped the print window: never label a bloom frame "print"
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

    // ---------------- UI self-test (--selftest-ui DIR) ----------------
    // Drives the real input handler with injected mouse events (like --selftest-keys does for keys) and saves a frame
    // per state, so scripts/verify_ui_feedback.py can byte-compare idle vs hover vs press for every control.
    // Injected, not a physical mouse: the pointer position is placed in code (Pointer), the clicks go through Godot's input.
    private string? _uiTest;
    private int _uiStep;
    private long _uiStepAtMs;
    private Vector2? _pointer;

    private Vector2 Pointer => _pointer ?? GetGlobalMousePosition();

    public void SelfTestUi(string dir)
    {
        _uiTest = dir;
        _simNowMs = Time.GetTicksUsec() / 1000.0; // the frame clock picks up from the wall clock, then steps 1/60 s a frame
    }

    private void UiShot(string name) => _pendingCapture = Path.Combine(_uiTest!, name + ".png");

    private void UiNext()
    {
        _uiStep++;
        _uiStepAtMs = NowMs();
    }

    /// <summary>Device id on the UI self-test's injected mouse events (a real mouse reports 0).</summary>
    private const int UiTestDevice = 7_777;

    private void UiClick(Vector2 at)
    {
        _pointer = at;
        _lastOutcome = null;
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true, Position = at, GlobalPosition = at, Device = UiTestDevice });
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false, Position = at, GlobalPosition = at, Device = UiTestDevice });
    }

    private void FollowRing()
    {
        if (_session.State is not (SessionState.Countdown or SessionState.Playing) || _session.Run is null)
        {
            return;
        }
        var c = _session.Run.Schedule.RingCenterAt(_session.PlayMs);
        _pointer = new Vector2((float)c.X, (float)c.Y);
        Input.ParseInputEvent(new InputEventMouseMotion { Position = _pointer.Value, GlobalPosition = _pointer.Value, Device = UiTestDevice });
    }

    /// <summary>The catch pulse: a ring that grows from just outside the spot over 420 ms.</summary>
    private static float PulseRadius(long ageMs, bool minimap) => (minimap ? 16f : 30f) + (Mathf.Clamp(ageMs / 420f, 0f, 1f) * 34f);

    /// <summary>No flare on screen now or in the last <paramref name="ms"/> ms, so a click is a false alarm, not a late catch.</summary>
    private bool QuietFor(int ms)
    {
        var t = _session.PlayMs;
        for (var k = 0; k <= ms; k += 50)
        {
            if (t - k >= 0 && _session.Run!.Visible(t - k).Any())
            {
                return false;
            }
        }
        return true;
    }

    private void StepUiTest(long now)
    {
        var s = _session.State;
        var since = now - _uiStepAtMs;
        FollowRing();
        switch (_uiStep)
        {
            case 0 when s == SessionState.Attract && now - _attractSinceMs > 1_500:
                _pointer = new Vector2(960, 700);
                UiShot("ui-01-attract");
                UiNext();
                break;
            case 1 when since > 200:
                UiClick(new Vector2(960, 700));
                UiNext();
                break;
            case 2 when s == SessionState.Countdown:
                UiShot("ui-02-countdown");
                GD.Print("UI start click -> Countdown PASS");
                UiNext();
                break;
            case 3 when s == SessionState.Playing && _session.PlayMs > 12_000 && QuietFor(Constants.MaxResponseMs + 300):
                GD.Print(string.Create(Inv, $"UI false alarm click at {_session.PlayMs} ms into the run, {_session.Run!.Clicks.Count} clicks before it"));
                UiClick(Pointer); // nothing is flashing: a false alarm
                UiNext();
                break;
            case 4:
                GD.Print($"UI false alarm click -> {_lastOutcome}");
                UiShot("ui-03-false-alarm");
                UiNext();
                break;
            case 5 when s == SessionState.Playing && _session.PlayMs > 16_000
                && _session.Run!.Flares.Any(f => f.Shown && !f.Resolved && _session.PlayMs - f.Slot.OnsetMs is >= 280 and <= 420):
                UiClick(Pointer); // about 300 ms after a flare's onset, a typical reaction time (the flare itself is usually gone): a catch
                UiNext();
                break;
            case 6 when since >= 180:
                // the catch pulse starts under the flare's spot and grows past it: shoot it ~200 ms in, when its ring is clear of the spot
                var (pulse, pulseAt, pulseMini) = _pulses.Count > 0 ? _pulses[^1] : (new Vector2(-1, -1), now, false);
                GD.Print(string.Create(Inv, $"UI catch click -> {_lastOutcome} pulse at {pulse.X:0},{pulse.Y:0} r {PulseRadius(now - pulseAt, pulseMini):0}"));
                UiShot("ui-04-catch");
                UiNext();
                break;
            case 7 when s == SessionState.Result && _painter is not null && _session.InStateMs > Math.Max(Constants.ResultInputLockMs, (long)_painter.BloomEndMs) + 1_500:
                _pointer = new Vector2(1100, 1060); // on the result screen, away from every control
                UiNext();
                break;
            case 8 when since > 250:
                UiShot("ui-05-result-idle");
                UiNext();
                break;
            case 9 when since > 100:
                _pointer = RerollButton.GetCenter();
                UiNext();
                break;
            case 10 when since > 250:
                UiShot("ui-06-reroll-hover");
                UiNext();
                break;
            case 11 when since > 100:
                if (RerollOffered)
                {
                    UiClick(RerollButton.GetCenter());
                }
                else
                {
                    GD.Print("UI reroll not offered SKIP");
                }
                UiNext();
                break;
            case 12:
                UiShot("ui-07-reroll-press");
                UiNext();
                break;
            case 13 when since > 400:
                _pointer = AgainButton.GetCenter();
                UiNext();
                break;
            case 14 when since > 250:
                UiShot("ui-08-again-hover");
                UiNext();
                break;
            case 15 when since > 100:
                UiClick(AgainButton.GetCenter());
                UiNext();
                break;
            case 16 when s == SessionState.Countdown:
                UiShot("ui-09-again-press");
                GD.Print("UI again click -> Countdown PASS");
                UiNext();
                break;
            case 17 when since > 400:
                GD.Print("UI DONE");
                GetTree().Quit(0);
                break;
        }
    }

    // ---------------- bot driver ----------------
    private void DriveBot(long now)
    {
        switch (_session.State)
        {
            case SessionState.Attract when now - _attractSinceMs >= 1_500 && _sessionsDone < _sessionsWanted:
                _session.Click(now);
                break;
            case SessionState.Result when _soak:
                SoakResult(now);
                break;
            case SessionState.Playing when _soak:
                SoakPlaying(now, _session.StateStartMs, _botRun!.Trace().ClicksMs);
                break;
            case SessionState.Playing:
                var playStart = _session.StateStartMs;
                var clicks = _botRun!.Trace().ClicksMs;
                // clicks happen between frames: feed each at its exact time before the frame's update
                while (_botClick < clicks.Count && playStart + clicks[_botClick] <= now)
                {
                    var t = playStart + clicks[_botClick];
                    FeedBotRing(t - playStart);
                    // same feedback a player gets for the same click (catch pulse, catch or false-alarm sound)
                    Feedback(_session.Click(t), t);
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
    private int _prewarmStep;

    public override void _Draw()
    {
        if (_prewarmStep >= 0 && !Tokens.Prewarm(this, _prewarmStep++))
        {
            _prewarmStep = -1;
        }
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
        DrawToast();
        if (_overlay)
        {
            DrawOverlay();
        }
    }

    private void DrawToast()
    {
        if (_toast is null || NowMs() > _toastUntilMs)
        {
            return;
        }
        var size = _body.GetStringSize(_toast, HorizontalAlignment.Left, -1, 26);
        var box = new Rect2(960 - (size.X / 2) - 24, 1000, size.X + 48, 52);
        DrawRect(box, Tokens.Bg.WithAlpha(0.92f));
        DrawRect(box, Tokens.Muted, false, 2f);
        Text(_body, _toast, new Vector2(0, 1035), 26, Tokens.Ink, 1920);
    }

    private void DrawOverlay()
    {
        var box = new Rect2(40, 40, 900, 470);
        DrawRect(box, Tokens.Bg.WithAlpha(0.95f));
        DrawRect(box, Tokens.Ink, false, 2f);
        var lines = new List<string>
        {
            "OPERATOR  ·  build " + _buildId,
            string.Create(Inv, $"today {_store?.TodayCount ?? 0} runs  ·  seed {(_session.Run?.Seed ?? _session.LastResult?.Seed)?.ToString(Inv) ?? "—"}"),
            string.Create(Inv, $"second screen {(SecondScreen >= 0 ? SecondScreen.ToString(Inv) : "none (F2 board)")}  ·  sound {(_muted ? "MUTED" : "on")}  ·  reduced motion {(_reducedMotion ? "ON" : "off")}"),
            "F1 this panel  F2 board here  F3 reset day (x2)",
            "F4 export CSV  F5 mute  F6 reduced motion",
            "Ctrl+Shift+1..6 = F1..F6  ·  Ctrl+Shift+Q quit",
        };
        var y = 90f;
        foreach (var l in lines)
        {
            Text(_data, l, new Vector2(70, y), 24, Tokens.Ink, 840, HorizontalAlignment.Left);
            y += 40;
        }
        y += 6;
        foreach (var l in _log)
        {
            Text(_data, l, new Vector2(70, y), 18, Tokens.Muted, 840, HorizontalAlignment.Left);
            y += 28;
        }
    }

    private void DrawAttract(long now)
    {
        // behind the title: today's best Field Map, or (before anyone has played) an example from a seeded bot run.
        // Clear zones keep every word on plain ground: no ghost spot sits under the title, the copy or the call to action
        _attractClear ??=
        [
            new Rect2(0, 0, 1920, 96), // the header strip
            TextZone(_display, "GLANCE", 360, 150),
            TextZone(_body, "Keep your cursor in the ring. Click when amber flashes.", 470, 34),
            TextZone(_body, "Which corner do you notice least?", 530, 28),
            TextZone(_display, "CLICK TO START", 900, 56, 26),
            new Rect2(520, 944, 880, 56), // the best-score line: its width follows the callsign
        ];
        (_bestMap ?? _exampleGhost).Draw(this, new Rect2(0, 0, 1920, 1080), float.MaxValue, _data, 0.2f, showNumerals: false, inset: false, clear: _attractClear);
        var t = (now - _attractSinceMs) / 1000f;
        // the printout's header strip: what the test is, before anyone reads a word of instructions
        Text(_display, "PERIPHERAL AWARENESS TEST  ·  60 SECONDS  ·  36 SCORED FLARES  ·  24 EDGE SPOTS ON 3 RINGS + 4 IN THE MINIMAP", new Vector2(40, 62), 26, Tokens.Muted, 1300, HorizontalAlignment.Left);
        Text(_display, "OFFLINE  ·  NO ACCOUNT", new Vector2(1080, 62), 26, Tokens.Muted, 800, HorizontalAlignment.Right);
        DrawLine(new Vector2(40, 80), new Vector2(1880, 80), Tokens.Rule, 2f);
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

        Text(_display, "CLICK TO START", new Vector2(0, 900), 56, Tokens.Ink, 1920); // ink, not amber: amber is reserved for flares
        var cta = _display.GetStringSize("CLICK TO START", HorizontalAlignment.Left, -1, 56).X;
        var breath = cta * (0.35f + (0.65f * (0.5f + (0.5f * Mathf.Sin(t * 2.4f)))));
        DrawLine(new Vector2(960 - (breath / 2), 918), new Vector2(960 + (breath / 2), 918), Tokens.Ink.WithAlpha(0.8f), 3f); // a breathing underline invites the click
        var best = _bestEntry;
        if (best is null)
        {
            Text(_body, "First run sets today's score to beat", new Vector2(0, 980), 28, Tokens.Muted, 1920);
        }
        else
        {
            // mono only for the measured number; the words stay in the body face
            DrawRuns(980, (_body, "Today's best", 28, Tokens.Muted), (_data, best.Score.ToString(Inv), 30, Tokens.Ink), (_body, "·  " + best.Callsign, 28, Tokens.Muted));
        }
        Text(_body, "made for the Cloud9 x JetBrains hackathon", new Vector2(1040, 1050), 20, Tokens.Muted, 840, HorizontalAlignment.Right);
        Text(_body, _bestMap is null ? "BACKGROUND: EXAMPLE FIELD MAP · simulated player (seeded bot)" : "BACKGROUND: today's best Field Map", new Vector2(40, 1050), 20, Tokens.Muted, 760, HorizontalAlignment.Left);
    }

    private void DrawCountdown()
    {
        var pressAge = NowMs() - _againAtMs;
        if (pressAge < 280)
        {
            var k = 1f - (pressAge / 280f);
            var btn = new Rect2(AgainButton.Position + new Vector2(0, 2), AgainButton.Size);
            DrawRect(btn, Tokens.Muted.WithAlpha(k)); // the press: dimmed fill + ink ring, never amber (amber = flares and catches)
            DrawRect(btn.Grow(6), Tokens.Ink.WithAlpha(k), false, 3f);
            Text(_display, "AGAIN", btn.Position + new Vector2(0, 55), 46, Tokens.Bg.WithAlpha(k), btn.Size.X);
        }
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
            DrawArc(pos, PulseRadius(now - at, mini), 0, Mathf.Tau, 48, Tokens.After.WithAlpha(1f - u), 3f, true);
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
        Text(_data, $"0:{secs:00}", new Vector2(1676, 46), 26, Tokens.Muted, 180, HorizontalAlignment.Right);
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
        var river = new Color("#1E221F"); // on-palette: a shade between --bg and --rule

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
        if (_painter is not { } p)
        {
            return; // the Result state is entered before the run's painter exists (RunFinished fires after the state change)
        }
        var r = p.Result;
        var t = _reducedMotion ? p.BloomEndMs + 2_000f : (float)(now - _resultAtMs);
        var bloomDone = t >= p.BloomEndMs;
        var mapRight = MapArea.End.X;

        // header: the printout title, the rig and the seed (any run can be replayed from its seed and clicks)
        Text(_display, "FIELD MAP", new Vector2(MapArea.Position.X, 112), 72, Tokens.Ink, 600, HorizontalAlignment.Left);
        var fm = _display.GetStringSize("FIELD MAP", HorizontalAlignment.Left, -1, 72).X;
        Text(_display, "GLANCE", new Vector2(MapArea.Position.X + fm + 28, 108), 36, Tokens.Muted, 200, HorizontalAlignment.Left);
        Text(_body, "Which corner do you notice least?", new Vector2(MapArea.Position.X + fm + 150, 106), 24, Tokens.Muted, 420, HorizontalAlignment.Left);
        Text(_data, string.Create(Inv, $"{r.RefreshHz:0.##} Hz rig  ·  seed {r.Seed}"), new Vector2(mapRight - 640, 108), 20, Tokens.Muted, 640, HorizontalAlignment.Right);
        DrawLine(new Vector2(MapArea.Position.X, 132), new Vector2(mapRight, 132), Tokens.Rule, 2f);

        p.Draw(this, MapArea, t, _data, 1f, true, _display, string.Create(Inv, $"{_callsign}  ·  {_printStamp}"), printHead: true);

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
        var pressAge = NowMs() - _pressAtMs;
        if (RerollOffered || pressAge < 160)
        {
            // hover raises contrast (ink fill); a press shifts the button 2 px, dims the fill and rings it in ink
            // (every control answers; amber is kept for flares and catches)
            var pressed = pressAge < 160;
            var btn = pressed ? new Rect2(RerollButton.Position + new Vector2(0, 2), RerollButton.Size) : RerollButton;
            var hoverName = !pressed && RerollButton.HasPoint(Pointer);
            if (pressed)
            {
                DrawRect(btn, Tokens.Muted);
                DrawRect(btn.Grow(5), Tokens.Ink, false, 2f);
            }
            else if (hoverName)
            {
                DrawRect(btn, Tokens.Ink);
            }
            else
            {
                DrawRect(btn, Tokens.Muted, false, 2f);
            }
            Text(_body, "NEW NAME  ↻", btn.Position + new Vector2(0, 29), 22, pressed || hoverName ? Tokens.Bg : Tokens.Ink, btn.Size.X);
        }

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
            // the reliability stamp lands like a rubber stamp: big and faint, then down to size in red ink
            var k = _reducedMotion ? 1f : FieldMapPainter.Ease(Mathf.Clamp((t - p.BloomEndMs) / 260f, 0f, 1f));
            if (k > 0f)
            {
                var size = _display.GetStringSize(stamp, HorizontalAlignment.Left, -1, 64);
                var pivot = new Vector2(x + (size.X / 2), 316 - 22);
                var sc = Mathf.Lerp(1.9f, 1f, k);
                DrawSetTransform(pivot - (pivot * sc), -0.035f * (1f - k), new Vector2(sc, sc));
                Text(_display, stamp, new Vector2(x, 316), 64, Tokens.Alert.WithAlpha(Mathf.Lerp(0.15f, 1f, k)), w, HorizontalAlignment.Left);
                DrawSetTransform(Vector2.Zero, 0f, Vector2.One);
            }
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

        var box = new Rect2(x, 494, w, 266);
        DrawRect(box, Tokens.Rule, false, 2f);
        Text(_display, "RELIABILITY", new Vector2(x + 22, 534), 26, Tokens.Muted, w, HorizontalAlignment.Left);
        Row(x, w, 578, "Flares caught", string.Create(Inv, $"{r.FlaresCaught} of 36"), Tokens.Ink);
        Row(x, w, 618, "False alarms", r.FalseAlarms.ToString(Inv), r.FalseAlarms > 0 ? Tokens.Alert : Tokens.Ink);
        Row(x, w, 658, "Ring losses", r.RingLosses.ToString(Inv), Tokens.Ink);
        Row(x, w, 698, "Ring time", string.Create(Inv, $"{r.Fix * 100:0}%"), Tokens.Ink);
        Row(x, w, 738, "Median reaction", r.Ranked && r.MedianReactionMs > 0 ? $"{r.MedianReactionMs} ms" : "—", Tokens.Ink);

        DrawCorners(new Rect2(x, 776, w, 104), f, sentenceAlpha);
        if (_deltaLine is not null)
        {
            DrawMultilineString(_body, new Vector2(x, 904), _deltaLine, HorizontalAlignment.Left, w, 20, 3, Tokens.Ink.WithAlpha(sentenceAlpha));
        }

        // Again + the auto-reset ring
        var sinceResult = _session.InStateMs;
        var unlocked = sinceResult >= Constants.ResultInputLockMs;
        var hover = unlocked && AgainButton.HasPoint(Pointer);
        var ink = Tokens.Ink.WithAlpha(unlocked ? 1f : 0.3f);
        if (hover)
        {
            DrawRect(AgainButton, Tokens.Ink); // hover raises contrast; a press dims and rings it (amber is kept for flares and catches)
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

    /// <summary>
    /// The four corner counts behind the verdict, laid out like the screen: the counted sentence lists them in a fixed
    /// order, this box puts each count in its own corner (the named one in red ink with its bracket).
    /// </summary>
    private void DrawCorners(Rect2 box, Finding f, float alpha)
    {
        DrawRect(box, Tokens.Rule, false, 2f);
        Text(_display, "CORNERS", new Vector2(box.Position.X + 22, box.Position.Y + 42), 26, Tokens.Muted, 200, HorizontalAlignment.Left);
        Text(_body, "edge, caught/shown", new Vector2(box.Position.X + 22, box.Position.Y + 76), 22, Tokens.Muted, 220, HorizontalAlignment.Left);
        var mini = new Rect2(box.End.X - 22 - 188, box.Position.Y + 12, 188, 80);
        DrawRect(mini, Tokens.Rule.Lightened(0.12f), false, 2f);
        DrawArc(mini.GetCenter(), 7f, 0, Mathf.Tau, 24, Tokens.Muted.WithAlpha(0.7f * alpha), 1.5f, true); // the ring sits at the centre
        if (alpha <= 0f)
        {
            return;
        }
        for (var q = 0; q < 4; q++)
        {
            var corner = (Glance.Core.Corner)q;
            var name = Geometry.CornerName(corner);
            var top = name.StartsWith("upper", StringComparison.Ordinal);
            var left = name.EndsWith("left", StringComparison.Ordinal);
            var cc = f.Corners[q];
            var named = f.Kind == FindingKind.Named && f.Corner == corner;
            var col = named ? Tokens.Alert : f.Kind == FindingKind.TooFew ? Tokens.Muted : Tokens.Ink;
            var y = top ? mini.Position.Y + 32 : mini.End.Y - 12;
            Text(_data, string.Create(Inv, $"{cc.Hits}/{cc.Shown}"), new Vector2(left ? mini.Position.X + 12 : mini.Position.X, y), 26, col.WithAlpha(alpha), mini.Size.X - 12, left ? HorizontalAlignment.Left : HorizontalAlignment.Right);
            if (named)
            {
                var at = new Vector2(left ? mini.Position.X : mini.End.X, top ? mini.Position.Y : mini.End.Y);
                var dx = left ? 1f : -1f;
                var dy = top ? 1f : -1f;
                DrawLine(at, at + new Vector2(dx * 30, 0), Tokens.Alert.WithAlpha(alpha), 4f);
                DrawLine(at, at + new Vector2(0, dy * 30), Tokens.Alert.WithAlpha(alpha), 4f);
            }
        }
    }

    /// <summary>A clear zone around a line of text centred on the 1920-wide canvas (ghost spots stay out of it).</summary>
    private static Rect2 TextZone(Font font, string text, float baseline, int size, float pad = 16f)
    {
        var w = font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;
        return new Rect2(960 - (w / 2) - pad, baseline - (size * 0.82f) - pad, w + (2 * pad), size + (2 * pad));
    }

    /// <summary>Several runs of text in different faces, centred together on one baseline.</summary>
    private void DrawRuns(float baseline, params (Font F, string T, int S, Color C)[] runs)
    {
        const float gap = 14f;
        var widths = runs.Select(r => r.F.GetStringSize(r.T, HorizontalAlignment.Left, -1, r.S).X).ToArray();
        var x = 960 - ((widths.Sum() + (gap * (runs.Length - 1))) / 2);
        for (var i = 0; i < runs.Length; i++)
        {
            DrawString(runs[i].F, new Vector2(x, baseline), runs[i].T, HorizontalAlignment.Left, -1, runs[i].S, runs[i].C);
            x += widths[i] + gap;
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
        var m = Pointer;
        DrawCircle(m, 5, Tokens.Ink, true, -1, true);
        DrawCircle(m, 11, Tokens.Ink.WithAlpha(0.5f), false, 1.5f, true);
    }

    private void Text(Font font, string text, Vector2 pos, int size, Color color, float width, HorizontalAlignment align = HorizontalAlignment.Center) =>
        DrawString(font, pos, text, align, width, size, color);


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
