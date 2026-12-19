namespace Glance.Core;

/// <summary>
/// Every tunable number of a GLANCE run, in one place (specs: seed-data). The STRUCTURE (40 slots, 36 flares,
/// 8 per corner in time-balanced blocks, one shared staircase, the evidence rule) is fixed; the start duration,
/// staircase factors and the RING LOST cut are tuned only in the constants lock, which re-runs the whole
/// acceptance suite and rewrites bench/finding-calibration.md.
/// </summary>
public static class Constants
{
    // ---- canvas (logical 1920 x 1080, stretch canvas_items, aspect kept) ----
    public const double CanvasWidth = 1920;
    public const double CanvasHeight = 1080;
    public const double CenterX = 960;
    public const double CenterY = 540;

    // ---- fixation ring ----
    public const double RingRadius = 70;
    public const double RingAmpX1 = 90, RingPeriodX1 = 9.7, RingAmpX2 = 60, RingPeriodX2 = 5.3;
    public const double RingAmpY1 = 54, RingPeriodY1 = 8.3, RingAmpY2 = 36, RingPeriodY2 = 4.1;
    /// <summary>Half-extent of the box the ring centre can reach (sum of the two amplitudes per axis).</summary>
    public const double RingDriftHalfX = RingAmpX1 + RingAmpX2, RingDriftHalfY = RingAmpY1 + RingAmpY2;

    // ---- 24 polar locations: 3 eccentricity rings x 8 angles (22.5 + 45 k degrees) ----
    public const double EllipseA = 880;
    public const double EllipseB = 480;
    public static readonly double[] RingScales = [0.49, 0.68, 0.87];
    public const int AnglesPerRing = 8;
    public const int PolarLocations = 24;
    public const int MinimapLocations = 4;
    public const int Locations = PolarLocations + MinimapLocations;

    // ---- minimap inset (bottom right) ----
    public const double MinimapLeft = 1580, MinimapTop = 740, MinimapSize = 300;

    // ---- flare look ----
    public const double FlareRadiusPolar = 30;
    public const double FlareRadiusMinimap = 16;
    public const int FadeMs = 30;

    // ---- timeline (ms from the start of Playing) ----
    public const int RunLengthMs = 60_000;
    public static readonly int[] WarmupOnsetsMs = [1_200, 2_400, 3_600, 4_800];
    /// <summary>One warm-up per corner, inner ring: 22.5 (lower right), 157.5 (lower left), 247.5 (upper left), 292.5 (upper right).</summary>
    public static readonly int[] WarmupLocations = [0, 3, 5, 6];
    public const int WarmupDurationMs = 450;
    public const int ScoredStartMs = 6_000;
    public const int SlotCount = 40;
    public const int FirstOnsetMs = 6_000;
    public const int LastOnsetMs = 56_400;
    public const int MinGapMs = 1_000;
    public const int CatchSlots = 4;
    public const int PolarFlares = 32;
    public const int MinimapFlares = 4;
    public const int Flares = PolarFlares + MinimapFlares;
    public const int FlaresPerCorner = 8;
    public const int Blocks = 8;

    // ---- staircase (one D for the whole field) ----
    public const double StartDurationMs = 150;
    public const double HitFactor = 0.87;
    public const double MissFactor = 1.5;
    public const double MaxDurationMs = 450;
    public const double MinDurationFloorMs = 50;
    public const int MinDurationFrames = 3;

    // ---- responses ----
    public const int MinResponseMs = 120;
    public const int MaxResponseMs = 1_000;
    public const int EchoMs = 250;
    public const int ThrottleWindowMs = 5_000;
    /// <summary>More than this many false alarms inside one throttle window throttles input.</summary>
    public const int ThrottleMaxFalseAlarms = 3;

    // ---- ring tracking (60 Hz ticks) ----
    public const int RingTickHz = 60;
    public const int RingTicks = RunLengthMs * RingTickHz / 1000;
    public const int RingLossTicks = RingTickHz; // continuous out for >= 1.0 s

    // ---- scoring ----
    public const double DetWeight = 0.65;
    public const double FixWeight = 0.35;
    public const int FalseAlarmPenalty = 40;
    public const int FalseAlarmPenaltyCap = 5;
    public const int UnreliableFalseAlarms = 5;
    /// <summary>RING LOST cut (starts at 0.5; the constants lock may only lower it, never raise it above 0.5).</summary>
    public const double RingLostCut = 0.5;
    /// <summary>Edge speed = geometric mean of the presented D over flares 21..36 (1-based).</summary>
    public const int EdgeSpeedFirstFlare = 21;

    // ---- the finding (evidence rule) ----
    public const double FindingAlpha = 0.01;
    public const double FindingAlphaFallback = 0.005;
    public const int FindingMinMisses = 2;
    public const int FindingMinPolarCaught = 12;

    // ---- session ----
    public const int CountdownMs = 3_000;
    public const int IdleWarnMs = 10_000;
    public const int IdlePulseMs = 3_000;
    public const int AbortLatestMs = 45_000;
    public const int ResultBloomMs = 4_000;
    public const int ResultAutoResetMs = 12_000;
    /// <summary>Clicks on the result screen are ignored for this long, so the last frantic click of a run cannot start the next one.</summary>
    public const int ResultInputLockMs = 1_500;
}
