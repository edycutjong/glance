namespace Glance.Core;

/// <summary>
/// One flare duration D shared by the whole field: a scored hit makes the next flare briefer (x 0.87, floor D_min),
/// a scored miss makes it longer (x 1.5, cap 450 ms). D is presented as a whole number of frames at the measured
/// refresh rate; stored and printed durations are the presented ones.
/// </summary>
public sealed class Staircase
{
    public Staircase(double refreshHz)
    {
        if (!(refreshHz >= 20 && refreshHz <= 600))
        {
            throw new ArgumentOutOfRangeException(nameof(refreshHz), refreshHz, "refresh rate must be 20..600 Hz");
        }
        RefreshHz = refreshHz;
        FrameMs = 1000.0 / refreshHz;
        MinFrames = Math.Max(Constants.MinDurationFrames, (int)Math.Ceiling((Constants.MinDurationFloorMs / FrameMs) - 1e-9));
        MinMs = MinFrames * FrameMs;
        CurrentMs = Constants.StartDurationMs;
    }

    public double RefreshHz { get; }

    public double FrameMs { get; }

    /// <summary>D_min = max(50 ms, 3 frames), in whole frames.</summary>
    public int MinFrames { get; }

    public double MinMs { get; }

    /// <summary>The underlying (unrounded) staircase value.</summary>
    public double CurrentMs { get; private set; }

    /// <summary>Frames the next flare is shown for (round to nearest, never below D_min).</summary>
    public int PresentedFrames => Math.Max(MinFrames, (int)Math.Round(CurrentMs / FrameMs, MidpointRounding.AwayFromZero));

    public double PresentedMs => PresentedFrames * FrameMs;

    public void Hit() => CurrentMs = Math.Max(MinMs, CurrentMs * Constants.HitFactor);

    public void Miss() => CurrentMs = Math.Min(Constants.MaxDurationMs, CurrentMs * Constants.MissFactor);

    /// <summary>The presented D sequence of a perfect run (every flare caught) at this refresh rate.</summary>
    public static double[] PerfectSequence(double refreshHz)
    {
        var s = new Staircase(refreshHz);
        var d = new double[Constants.Flares];
        for (var i = 0; i < d.Length; i++)
        {
            d[i] = s.PresentedMs;
            s.Hit();
        }
        return d;
    }
}
