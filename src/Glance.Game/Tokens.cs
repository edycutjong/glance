using Godot;

namespace Glance.Game;

/// <summary>Design tokens (mirrors the design direction's token block; no surface re-decides them).</summary>
public static class Tokens
{
    /// <summary>The bowl: warm near-black with a green cast.</summary>
    public static readonly Color Bg = new("#0E100F");
    /// <summary>Thermal-paper warm white: numerals, callsigns, scores.</summary>
    public static readonly Color Ink = new("#ECE7D6");
    /// <summary>Labels, units, secondary lines.</summary>
    public static readonly Color Muted = new("#8E9087");
    /// <summary>State: an unseen spot.</summary>
    public static readonly Color Before = new("#666A66");
    /// <summary>State: a noticed flare / measured spot.</summary>
    public static readonly Color After = new("#FFB020");
    /// <summary>The single red-ink finding: named-corner bracket, false-alarm tick, stamps.</summary>
    public static readonly Color Alert = new("#E5484D");
    /// <summary>Grid lines, panel borders, the ruled lines of the printout.</summary>
    public static readonly Color Rule = new("#262A27");

    /// <summary>Condensed caps like a printout header (OFL faces vendored in P1d; system fallbacks until then).</summary>
    public static SystemFont Display() => Font("Big Shoulders Display", "Barlow Condensed", "Arial Narrow", "Helvetica Neue Condensed Bold", "sans-serif");
    /// <summary>Drawn for low-vision legibility, the exact skill under test.</summary>
    public static SystemFont Body() => Font("Atkinson Hyperlegible", "Helvetica Neue", "Arial", "sans-serif");
    /// <summary>Only for measured numerals: ms, scores, seeds, the reliability box.</summary>
    public static SystemFont Data() => Font("IBM Plex Mono", "SF Mono", "Menlo", "monospace");

    private static SystemFont Font(params string[] names) => new() { FontNames = names, Antialiasing = TextServer.FontAntialiasing.Gray };

    public static Color WithAlpha(this Color c, float a) => new(c.R, c.G, c.B, c.A * a);
}
