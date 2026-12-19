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
/// The game loop (attract, play, score, reset) replaces the placeholder in P1b.
/// </summary>
public partial class Main : Node2D
{
    private enum Mode { Interactive, Smoke, SpikeWindows }

    private Mode _mode = Mode.Interactive;
    private int _targetFrames = 600;
    private int _frames;
    private double _simSeconds;
    private readonly Stopwatch _wall = new();
    private Window? _second;
    private bool _embedFallback;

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

        _wall.Start();
    }

    public override void _Process(double delta)
    {
        _frames++;
        _simSeconds += delta;
        if (_mode == Mode.Interactive)
        {
            return;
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
