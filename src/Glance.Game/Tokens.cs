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
    /// <summary>State: a flare, a catch, a noticed spot.</summary>
    public static readonly Color After = new("#FFB020");
    /// <summary>The single red-ink finding: named-corner bracket, false-alarm tick, stamps.</summary>
    public static readonly Color Alert = new("#E5484D");
    /// <summary>Grid lines, panel borders, the ruled lines of the printout.</summary>
    public static readonly Color Rule = new("#262A27");

    /// <summary>Condensed caps like a printout header: Big Shoulders Display (OFL, vendored in assets/fonts), weight 700.</summary>
    public static Font Display() => _display ??= Vendored("BigShouldersDisplay-VF.ttf", 700, "Barlow Condensed", "Arial Narrow", "sans-serif");
    /// <summary>Drawn for low-vision legibility, the exact skill under test: Atkinson Hyperlegible (OFL, vendored).</summary>
    public static Font Body() => _body ??= Vendored("AtkinsonHyperlegible-Regular.ttf", 0, "Helvetica Neue", "Arial", "sans-serif");
    /// <summary>Only for measured numerals: ms, scores, seeds, the reliability box. IBM Plex Mono Medium (OFL, vendored).</summary>
    public static Font Data() => _data ??= Vendored("IBMPlexMono-Medium.ttf", 0, "SF Mono", "Menlo", "monospace");

    private static Font? _display;
    private static Font? _body;
    private static Font? _data;

    /// <summary>True when every face came from assets/fonts (false = a system fallback was used; logged once).</summary>
    public static bool FontsVendored { get; private set; } = true;

    private static Font Vendored(string file, int weight, params string[] fallback)
    {
        var path = "res://assets/fonts/" + file;
        if (ResourceLoader.Exists(path) && GD.Load<FontFile>(path) is { } f)
        {
            f.Antialiasing = TextServer.FontAntialiasing.Gray;
            f.Hinting = TextServer.Hinting.Light;
            f.SubpixelPositioning = TextServer.SubpixelPositioning.Auto;
            if (weight <= 0)
            {
                return f;
            }
            var tag = TextServerManager.GetPrimaryInterface().NameToTag("wght");
            return new FontVariation { BaseFont = f, VariationOpentype = new Godot.Collections.Dictionary { { tag, weight } } };
        }
        FontsVendored = false;
        GD.PrintErr("GLANCE font fallback: " + path + " missing, using system " + string.Join("/", fallback));
        return new SystemFont { FontNames = fallback, Antialiasing = TextServer.FontAntialiasing.Gray };
    }

    private static readonly int[] PrewarmSizes = [18, 20, 22, 24, 26, 28, 30, 32, 34, 36, 40, 44, 46, 48, 50, 52, 56, 64, 72, 88, 128, 150];
    private const string PrewarmGlyphs = " !\"#%&'()*+,-./0123456789:;<=>?ABCDEFGHIJKLMNOPQRSTUVWXYZ[]_abcdefghijklmnopqrstuvwxyz·—↻×";

    /// <summary>
    /// Draw every glyph the screens use, at every size they use, fully transparent, one face per call: the font
    /// cache rasterises them while the attract screen idles instead of on the frame the result appears (a measured
    /// ~100 ms hitch on the Playing -> Result frame before this). Returns false once all three faces are done.
    /// </summary>
    public static bool Prewarm(CanvasItem ci, int step)
    {
        Font[] faces = [Display(), Body(), Data()];
        if (step >= faces.Length)
        {
            return false;
        }
        var y = -400f;
        foreach (var size in PrewarmSizes)
        {
            ci.DrawString(faces[step], new Vector2(-4000, y), PrewarmGlyphs, HorizontalAlignment.Left, -1, size, new Color(0, 0, 0, 0));
            y -= size;
        }
        return true;
    }

    public static Color WithAlpha(this Color c, float a) => new(c.R, c.G, c.B, c.A * a);
}
