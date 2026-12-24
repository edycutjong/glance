using System.Globalization;
using Godot;

namespace Glance.Game;

/// <summary>
/// B-roll recorder (<c>--record dir</c>). Godot's Movie Maker (<c>--write-movie</c>) records only the play window, at
/// the project's 1280x720 window size, plus the audio. This node saves what BOTH windows drew on every frame at full
/// size, the play window as <c>g-NNNNNN.png</c> and the second screen as <c>b-NNNNNN.png</c>, numbered by
/// <see cref="Engine.GetFramesDrawn"/>; the Movie Maker run alongside supplies the sound, and its frames give the
/// offset between the two numberings. Saves happen on the renderer's <c>frame_post_draw</c> signal, after both
/// windows drew; nothing is redrawn.
/// Only for capture runs with a fixed frame rate (<c>--fixed-fps 60</c>): saving is slow, simulated time is not.
/// </summary>
public sealed partial class FrameRecorder : Node
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir;
    private Viewport? _play;
    private Viewport? _board;
    private int _saved;
    private string? _state;

    public FrameRecorder(string dir) => _dir = dir;

    /// <summary>Game state per frame; each change is logged as <c>RECORD mark &lt;state&gt; frame=N</c> for the edit.</summary>
    public Func<string>? StateOf { get; init; }

    public void Watch(Viewport play, Viewport? board)
    {
        _play = play;
        _board = board;
    }

    public override void _Ready()
    {
        Directory.CreateDirectory(_dir);
        RenderingServer.FramePostDraw += OnPostDraw;
    }

    public override void _ExitTree()
    {
        RenderingServer.FramePostDraw -= OnPostDraw;
        GD.Print(string.Create(Inv, $"RECORD frames={_saved} dir={_dir}"));
    }

    private void OnPostDraw()
    {
        var n = Engine.GetFramesDrawn();
        var state = StateOf?.Invoke();
        if (state != _state)
        {
            GD.Print(string.Create(Inv, $"RECORD mark {state} frame={n}"));
            _state = state;
        }
        if (_board is not null)
        {
            _board.GetTexture().GetImage().SavePng(Path.Combine(_dir, string.Create(Inv, $"b-{n:D6}.png")));
            _saved++;
        }
        if (_play is not null)
        {
            _play.GetTexture().GetImage().SavePng(Path.Combine(_dir, string.Create(Inv, $"g-{n:D6}.png")));
        }
    }
}
