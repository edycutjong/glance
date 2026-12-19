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
    private string? _captureDir;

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
                case "--sessions" when i + 1 < args.Length:
                    _sessions = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--capture" when i + 1 < args.Length:
                    _captureDir = args[++i];
                    break;
                case "--frames" when i + 1 < args.Length:
                    _targetFrames = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
            }
        }

        GD.Print($"GLANCE mode={_mode} headless={DisplayServer.GetName() == "headless"} display={DisplayServer.GetName()}");
        if (_mode == Mode.SpikeWindows)
        {
            OpenSecondWindow();
        }
        else
        {
            var game = new GameView { Name = "Game" };
            if (_mode == Mode.Bot)
            {
                game.UseBot(_botProfile, _demoSeed, _sessions);
            }
            if (_captureDir is not null)
            {
                game.CaptureTo(_captureDir);
            }
            AddChild(game);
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
