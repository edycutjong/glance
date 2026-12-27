using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Glance.Core;
using Godot;

namespace Glance.Game;

/// <summary>
/// Boot node. P1a scope: identify the build, and expose two headless entry points used by CI and the spikes:
/// <c>-- --smoke [--frames N]</c> (boot, run N process frames, exit 0) and <c>-- --spike-windows</c>
/// (open a second native window, report what the display server sees, exit 0; add <c>--embed</c> for the
/// F2 single-window fallback, where the second view is embedded in the main window).
/// P1b: every other mode hosts <see cref="GameView"/> (the attract -> play -> Field Map -> reset loop);
/// <c>-- --bot &lt;profile&gt; [--demo-seed S] [--sessions N]</c> lets a seeded bot drive it and quits after N sessions.
/// </summary>
public partial class Main : Node2D
{
    private enum Mode { Interactive, Smoke, SpikeWindows, Bot }

    private Mode _mode = Mode.Interactive;
    private int _targetFrames = 600;
    private int _frames;
    private double _simSeconds;
    private readonly Stopwatch _wall = new();
    private Window? _second;
    private bool _embedFallback;
    private BotProfile _botProfile = BotProfile.BlindLowerRight;
    private ulong _demoSeed = 20261226;
    private int _sessions = 1;
    private bool _soak;
    private double _soakSeconds;
    private string? _captureDir;
    private string? _frameCsv;
    private string? _dumpSfx;
    private string? _dataDir;
    private bool _booth;
    private bool _windowed;
    private bool _single;
    private int _secondScreen = -2; // -2 = auto
    private string? _keyTestDir;
    private string? _uiTestDir;
    private string? _recordDir;
    private double _lingerSeconds;
    private Window? _boardWindow;

    public override void _Ready()
    {
        var engine = (string)Engine.GetVersionInfo()["string"];
        GD.Print(GlanceInfo.Describe($"godot {engine}", RuntimeInformation.FrameworkDescription));

        var args = OS.GetCmdlineUserArgs();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--smoke":
                    _mode = Mode.Smoke;
                    break;
                case "--spike-windows":
                    _mode = Mode.SpikeWindows;
                    break;
                case "--embed":
                    // F2 single-window fallback: the second view is drawn inside the main window.
                    _embedFallback = true;
                    break;
                case "--bot" when i + 1 < args.Length:
                    _mode = Mode.Bot;
                    _botProfile = BotProfiles.Parse(args[++i]);
                    break;
                case "--demo-seed" when i + 1 < args.Length:
                    _demoSeed = ulong.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--soak" when i + 1 < args.Length:
                    // mixed-crowd scene soak (soak.md H2/H3): N sessions of the seeded profile mix, real store, real reset path
                    _mode = Mode.Bot;
                    _botProfile = BotProfile.Median;
                    _sessions = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    _soak = true;
                    break;
                case "--soak-seconds" when i + 1 < args.Length:
                    _soakSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--sessions" when i + 1 < args.Length:
                    _sessions = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--capture" when i + 1 < args.Length:
                    _captureDir = args[++i];
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    _dataDir = args[++i];
                    break;
                case "--booth":
                    // kiosk: play window fullscreen, leaderboard fullscreen on the second screen (or F2 mode on one screen)
                    _booth = true;
                    break;
                case "--windowed":
                    _windowed = true;
                    break;
                case "--single":
                    _single = true;
                    break;
                case "--second-screen" when i + 1 < args.Length:
                    _secondScreen = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--selftest-keys" when i + 1 < args.Length:
                    _keyTestDir = args[++i];
                    break;
                case "--selftest-ui" when i + 1 < args.Length:
                    _uiTestDir = args[++i];
                    break;
                case "--frametimes" when i + 1 < args.Length:
                    _frameCsv = args[++i];
                    break;
                case "--dump-sfx" when i + 1 < args.Length:
                    _dumpSfx = args[++i];
                    break;
                case "--record" when i + 1 < args.Length:
                    // b-roll: save the second screen every frame (run with --fixed-fps 60 and --write-movie for the play window)
                    _recordDir = args[++i];
                    break;
                case "--linger" when i + 1 < args.Length:
                    // a bot run stays in attract this many seconds after its last session before it quits
                    _lingerSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--frames" when i + 1 < args.Length:
                    _targetFrames = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
            }
        }

        if (OS.HasFeature("template") && !_windowed && _mode == Mode.Interactive)
        {
            _booth = true; // an exported build double-clicked by a tester or a booth operator starts as the kiosk
        }
        GD.Print($"GLANCE mode={_mode} headless={DisplayServer.GetName() == "headless"} display={DisplayServer.GetName()}");
        if (_dumpSfx is not null)
        {
            // write every procedural cue as a WAV (for level checks and listening), then quit
            var sfx = new Sfx { Name = "Sfx" };
            AddChild(sfx);
            sfx.Dump(_dumpSfx);
            GetTree().Quit(0);
            return;
        }
        if (_mode == Mode.SpikeWindows)
        {
            OpenSecondWindow();
        }
        else
        {
            var game = new GameView { Name = "Game" };
            if (_mode == Mode.Bot)
            {
                if (_soak)
                {
                    game.UseSoak(_demoSeed, _sessions);
                    if (_soakSeconds > 0)
                    {
                        game.SoakStopAfterSeconds(_soakSeconds);
                    }
                }
                else
                {
                    game.UseBot(_botProfile, _demoSeed, _sessions);
                }
            }
            if (_captureDir is not null)
            {
                game.CaptureTo(_captureDir);
            }
            if (_dataDir is not null)
            {
                game.UseDataDir(_dataDir);
            }
            if (_keyTestDir is not null)
            {
                Directory.CreateDirectory(_keyTestDir);
                game.SelfTestKeys(_keyTestDir);
            }
            if (_uiTestDir is not null)
            {
                Directory.CreateDirectory(_uiTestDir);
                game.SelfTestUi(_uiTestDir);
            }
            if (_lingerSeconds > 0)
            {
                game.LingerAfterLoop(_lingerSeconds);
            }
            AddChild(game);
            MountBoard(game);
            if (_recordDir is not null)
            {
                var recorder = new FrameRecorder(_recordDir) { Name = "FrameRecorder", StateOf = () => game.State.ToString() };
                recorder.Watch(GetViewport(), _boardWindow);
                AddChild(recorder);
            }
            if (_frameCsv is not null)
            {
                var probe = new FrameProbe(_frameCsv) { Name = "FrameProbe", StateOf = () => game.State.ToString() };
                AddChild(probe);
                Callable.From(() =>
                {
                    foreach (var w in GetTree().Root.FindChildren("*", "Window", true, false).OfType<Window>())
                    {
                        probe.Watch(w);
                    }
                }).CallDeferred();
            }
        }

        _wall.Start();
    }

    public override void _Process(double delta)
    {
        _frames++;
        _simSeconds += delta;
        if (_mode is Mode.Interactive or Mode.Bot)
        {
            return; // the game node runs the loop (a bot run quits itself when its sessions are done)
        }

        var target = _mode == Mode.SpikeWindows ? 30 : _targetFrames;
        if (_frames < target)
        {
            return;
        }

        if (_mode == Mode.SpikeWindows)
        {
            ReportWindows();
        }

        GD.Print(string.Create(CultureInfo.InvariantCulture,
            $"SMOKE PASS frames={_frames} sim_s={_simSeconds:F3} wall_ms={_wall.ElapsedMilliseconds}"));
        GetTree().Quit(0);
    }

    /// <summary>
    /// Puts the leaderboard where the booth needs it: its own native window on the second screen (unfocusable, so the
    /// mouse and keys stay with the game), else drawn inside the play window between runs (F2 single-screen mode).
    /// Same process, same store: the board updates the instant a run is saved, with no network and no IPC.
    /// </summary>
    private void MountBoard(GameView game)
    {
        var board = new LeaderboardView { Name = "Leaderboard" };
        board.Bind(game);
        board.CaptureTo(_captureDir);
        var headless = DisplayServer.GetName() == "headless";
        var screens = DisplayServer.GetScreenCount();
        var playScreen = GetWindow().CurrentScreen;
        if (_booth && !_windowed && !headless)
        {
            GetWindow().Mode = Window.ModeEnum.Fullscreen;
        }
        var second = _single || headless ? -1
            : _secondScreen >= 0 ? (_secondScreen < screens ? _secondScreen : -1)
            : _secondScreen == -2 && screens >= 2 ? Enumerable.Range(0, screens).First(i => i != playScreen)
            : -1;
        if (_secondScreen >= screens)
        {
            GD.Print($"BOARD second screen {_secondScreen} not present (screens={screens}): single-screen mode");
        }
        if (headless)
        {
            // no display: the board still runs (reads the store, animates) so the loop proof exercises it
            board.Visible = false;
            AddChild(board);
            GD.Print("BOARD mode=headless");
            return;
        }
        if (second < 0)
        {
            var layer = new CanvasLayer { Layer = 5, Name = "InlineBoard" };
            AddChild(layer);
            board.SingleScreen = true;
            layer.AddChild(board);
            game.InlineBoard = board;
            GD.Print($"BOARD mode=single-screen screens={screens} (F2 toggles it between runs)");
            return;
        }
        GetTree().Root.GuiEmbedSubwindows = false;
        var origin = DisplayServer.ScreenGetPosition(second);
        var size = DisplayServer.ScreenGetSize(second);
        var window = new Window
        {
            Title = "GLANCE leaderboard",
            Unfocusable = true,
            Transient = false,
            ContentScaleSize = new Vector2I(1920, 1080),
            ContentScaleMode = Window.ContentScaleModeEnum.CanvasItems,
            ContentScaleAspect = Window.ContentScaleAspectEnum.Keep,
            Size = _booth && !_windowed ? size : _captureDir is not null || _recordDir is not null ? new Vector2I(1920, 1080) : new Vector2I(960, 540),
            Position = origin + (_booth && !_windowed ? Vector2I.Zero : new Vector2I(40, 60)),
        };
        window.CloseRequested += () => GD.Print("BOARD close ignored (operator quits with Ctrl+Shift+Q)");
        window.AddChild(board);
        AddChild(window);
        _boardWindow = window;
        window.Show();
        if (_booth && !_windowed)
        {
            window.CurrentScreen = second;
            window.Mode = Window.ModeEnum.Fullscreen;
        }
        game.SecondScreen = second;
        GD.Print($"BOARD mode=second-window screen={second} of {screens} native_id={window.GetWindowId()} embedded={window.IsEmbedded()} unfocusable={window.Unfocusable}");
    }

    private void OpenSecondWindow()
    {
        GetTree().Root.GuiEmbedSubwindows = _embedFallback;
        _second = new Window
        {
            Title = "GLANCE leaderboard (spike)",
            Size = new Vector2I(640, 360),
            Position = new Vector2I(80, 80),
        };
        _second.AddChild(new Label { Text = "second window", Position = new Vector2(24, 24) });
        AddChild(_second);
        _second.Show();
    }

    private void ReportWindows()
    {
        var root = GetTree().Root;
        GD.Print($"SPIKE windows embed_subwindows={root.GuiEmbedSubwindows} screens={DisplayServer.GetScreenCount()} " +
                 $"native_window_ids=[{string.Join(",", DisplayServer.GetWindowList())}] " +
                 $"second_window_id={_second?.GetWindowId()} second_embedded={_second?.IsEmbedded()}");
    }
}
