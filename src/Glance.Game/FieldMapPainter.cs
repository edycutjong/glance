using System.Globalization;
using Glance.Core;
using Godot;
using Corner = Glance.Core.Corner;

namespace Glance.Game;

/// <summary>
/// The signature element: the Field Map printout. 28 test spots on a ruled grid, all unseen; one at a time, in the
/// order the player caught them, each caught spot turns amber and counts its numeral down from 450 ms to the
/// briefest flare caught there; spots never noticed keep a dash; a named corner gets the red-ink bracket.
/// Pure drawing from a <see cref="RunResult"/> and a bloom clock, so the result screen, the live panel on monitor 2
/// and the attract ghost can all share it.
/// </summary>
public sealed class FieldMapPainter
{
    private const float SpotRadius = 15f;
    private const float RevealSpanMs = 2_600f;
    private const float CountDownMs = 420f;
    /// <summary>The print head's sweep down the panel before the first spot blooms (the printout "prints").</summary>
    public const float PrintMs = 480f;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly RunResult _result;
    private readonly float[] _revealAtMs = new float[Constants.Locations];
    private readonly int _caughtSpots;

    public FieldMapPainter(RunResult result)
    {
        _result = result;
        Array.Fill(_revealAtMs, float.PositiveInfinity);
        // order of reaction: the moment each spot was first caught during the run
        var schedule = Schedule.Create(result.Seed);
        var firstCatch = new List<(int Loc, int Order)>();
        for (var i = 0; i < result.FlareHits.Count; i++)
        {
            if (!result.FlareHits[i])
            {
                continue;
            }
            var loc = schedule.Flares[i].Location;
            if (firstCatch.All(f => f.Loc != loc))
            {
                firstCatch.Add((loc, i));
            }
        }
        _caughtSpots = firstCatch.Count;
        var step = _caughtSpots == 0 ? 0 : Math.Min(130f, RevealSpanMs / _caughtSpots);
        for (var k = 0; k < firstCatch.Count; k++)
        {
            _revealAtMs[firstCatch[k].Loc] = PrintMs + (k * step);
        }
        BloomEndMs = PrintMs + (_caughtSpots * step) + CountDownMs;
        RevealTimesMs = [.. _revealAtMs.Where(float.IsFinite).Order()];
    }

    /// <summary>When the last numeral has landed (the bloom takes at most 4 s).</summary>
    public float BloomEndMs { get; }

    public RunResult Result => _result;

    /// <summary>When each caught spot lights, ascending (the sound of the bloom follows these).</summary>
    public IReadOnlyList<float> RevealTimesMs { get; }

    /// <summary>Screen-space position of a location inside the map rectangle (the canvas scaled into it).</summary>
    public static Vector2 MapPoint(Rect2 area, int loc)
    {
        var p = Geometry.Location(loc);
        var sx = area.Size.X / (float)Constants.CanvasWidth;
        var sy = area.Size.Y / (float)Constants.CanvasHeight;
        return area.Position + new Vector2((float)p.X * sx, (float)p.Y * sy);
    }

    /// <summary>The headline of the printout: what this run found, in a few display-caps words.</summary>
    public string Headline()
    {
        var f = _result.Finding;
        return f.Kind switch
        {
            FindingKind.Named => string.Create(Inv, $"{Geometry.CornerName(f.Corner!.Value).ToUpperInvariant()}  ·  {f.Corners[(int)f.Corner.Value].Hits} OF 8"),
            FindingKind.EvenField => "EVEN FIELD",
            _ => "TOO FEW TO COMPARE",
        };
    }

    /// <summary>
    /// Draw the map. <paramref name="tMs"/> is time since the bloom began (use a large value for a settled map).
    /// <paramref name="inset"/> = false leaves out the minimap box and its spots (ghost maps behind other content).
    /// <paramref name="display"/> and <paramref name="stamp"/> add the in-panel headline and the attribution line,
    /// so a cropped screenshot still says what it is and whose run it was.
    /// </summary>
    public void Draw(CanvasItem ci, Rect2 area, float tMs, Font font, float alpha = 1f, bool showNumerals = true, Font? display = null, string? stamp = null, bool inset = true, bool printHead = false, IReadOnlyList<Rect2>? clear = null, int legendSize = 20)
    {
        var sx = area.Size.X / (float)Constants.CanvasWidth;
        var sy = area.Size.Y / (float)Constants.CanvasHeight;
        var c = area.Position + new Vector2((float)Constants.CenterX * sx, (float)Constants.CenterY * sy);
        var after = Mathf.Clamp((tMs - BloomEndMs) / 450f, 0f, 1f);
        var settle = Ease(after);
        var named = _result.Finding.Kind == FindingKind.Named ? _result.Finding.Corner : null;

        // the printout: ruled grid and the frame of the screen
        var rule = Tokens.Rule.WithAlpha(alpha);
        for (var gx = 1; gx < 16; gx++)
        {
            var x = area.Position.X + (area.Size.X * gx / 16f);
            ci.DrawLine(new Vector2(x, area.Position.Y), new Vector2(x, area.End.Y), rule, 1f);
        }
        for (var gy = 1; gy < 9; gy++)
        {
            var y = area.Position.Y + (area.Size.Y * gy / 9f);
            ci.DrawLine(new Vector2(area.Position.X, y), new Vector2(area.End.X, y), rule, 1f);
        }

        var mm = new Rect2(
            area.Position + new Vector2((float)Constants.MinimapLeft * sx, (float)Constants.MinimapTop * sy),
            new Vector2((float)Constants.MinimapSize * sx, (float)Constants.MinimapSize * sy));

        // the named corner: a faint red-ink wash over its quadrant once the bloom has landed
        // (the attract-screen ghost draws without numerals and without red: there is no headline there to explain it)
        if (named is { } wash && settle > 0 && showNumerals)
        {
            foreach (var part in BracketParts(area, wash, mm))
            {
                ci.DrawRect(part, Tokens.Alert.WithAlpha(0.08f * settle * alpha)); // tint = exactly the bracketed field, never the minimap
            }
        }
        ci.DrawRect(area, Tokens.Muted.WithAlpha(0.55f * alpha), false, 2f);

        // isopters: the three eccentricity rings drawn like a visual-field chart, each with its own count
        for (var ring = 0; ring < 3; ring++)
        {
            var k = (float)Constants.RingScales[ring];
            var ax = (float)(Constants.EllipseA * k) * sx;
            var by = (float)(Constants.EllipseB * k) * sy;
            var pts = new Vector2[97];
            for (var i = 0; i < pts.Length; i++)
            {
                var th = Mathf.Tau * i / 96f;
                pts[i] = c + new Vector2(ax * Mathf.Cos(th), by * Mathf.Sin(th));
            }
            ci.DrawPolyline(pts, Tokens.Before.WithAlpha(0.42f * alpha), 1.5f, true);
            if (showNumerals && _result.Eccentricity.Count == 3)
            {
                var e = _result.Eccentricity[ring];
                var name = ring switch { 0 => "INNER", 1 => "MIDDLE", _ => "OUTER" };
                var label = string.Create(Inv, $"{name} {e.Hits}/{e.Shown}");
                ci.DrawString(font, c + new Vector2(-120, -by + 26), label, HorizontalAlignment.Center, 240, 22, Tokens.Muted.WithAlpha(alpha * settle)); // tallies land after the bloom, never before it
            }
        }

        // the fixation mark at the centre and the minimap box
        if (inset) // a ghost behind other content draws neither: on attract the fixation ring read as a second ring
        {
            ci.DrawArc(c, (float)Constants.RingRadius * sx, 0, Mathf.Tau, 48, Tokens.Muted.WithAlpha(0.6f * alpha), 1.5f, true);
            ci.DrawLine(c - new Vector2(6, 0), c + new Vector2(6, 0), Tokens.Muted.WithAlpha(0.6f * alpha), 1.5f);
            ci.DrawLine(c - new Vector2(0, 6), c + new Vector2(0, 6), Tokens.Muted.WithAlpha(0.6f * alpha), 1.5f);
            ci.DrawRect(mm, Tokens.Muted.WithAlpha(0.55f * alpha), false, 1.5f);
        }

        // the named corner's red-ink bracket draws in after the bloom
        if (named is { } bracket && settle > 0 && showNumerals)
        {
            DrawBracket(ci, area, bracket, settle, alpha, mm);
        }

        for (var loc = 0; loc < Constants.Locations; loc++)
        {
            var p = MapPoint(area, loc);
            var mini = Geometry.IsMinimap(loc);
            if (mini && !inset)
            {
                continue; // a ghost behind other content: the inset box would read as a stray rectangle
            }
            // spots shrink with a smaller map (the board's panel), like the live map, so the LIVE and JUST IN maps match
            var r = (mini ? SpotRadius * 0.6f : SpotRadius) * Mathf.Clamp(area.Size.X / 1344f, 0.6f, 1f);
            if (clear is not null && clear.Any(z => z.Intersects(new Rect2(p - new Vector2(r + 10, r + 10), new Vector2(2 * (r + 10), 2 * (r + 10))))))
            {
                continue; // a ghost spot never sits under text: the clear zones keep every word on plain ground
            }
            var since = tMs - _revealAtMs[loc];
            var lit = _result.BestMs[loc] is not null && since >= 0;
            // once a corner is named, everything outside it steps back; caught spots stay clearly amber,
            // so missed (grey) remains the only low-contrast mark on the map
            var dim = named is { } nq && Geometry.CornerOf(loc) != nq ? Mathf.Lerp(1f, lit ? 1f : 0.55f, settle) : 1f;
            var a = alpha * dim;
            if (lit)
            {
                var pulse = Mathf.Clamp(since / 380f, 0f, 1f);
                if (pulse < 1f)
                {
                    ci.DrawArc(p, r + (pulse * 26f), 0, Mathf.Tau, 40, Tokens.After.WithAlpha((1f - pulse) * 0.8f * a), 2.5f, true);
                }
                ci.DrawCircle(p, r, Tokens.After.WithAlpha(a), true, -1, true);
            }
            else
            {
                ci.DrawCircle(p, r, Tokens.Before.WithAlpha(a), false, 2f, true);
                ci.DrawCircle(p, r * 0.35f, Tokens.Before.WithAlpha(a), true, -1, true);
            }

            if (!showNumerals)
            {
                continue;
            }
            string label;
            Color col;
            if (lit)
            {
                var best = (float)_result.BestMs[loc]!.Value;
                var u = Mathf.Clamp(since / CountDownMs, 0f, 1f);
                label = Mathf.RoundToInt(Mathf.Lerp(450f, best, Ease(u))).ToString(Inv);
                col = u < 1f ? Tokens.After : Tokens.Ink;
            }
            else
            {
                label = "—";
                col = Tokens.Before;
            }
            const int size = 24;
            var below = new Rect2(p.X - 30, p.Y + r + 2, 60, size + 2);
            // a numeral that would land on the minimap box (from outside it) goes above its spot instead
            var flip = !mini && below.Intersects(mm);
            var baseline = flip ? p.Y - r - 6 : p.Y + r + size;
            ci.DrawString(font, new Vector2(p.X - 40, baseline), label, HorizontalAlignment.Center, 80, size, col.WithAlpha(a));
        }

        if (display is not null)
        {
            var head = Headline();
            var hc = named is not null ? Tokens.Alert : _result.Finding.Kind == FindingKind.EvenField ? Tokens.Ink : Tokens.Muted;
            var ha = alpha * Mathf.Clamp((tMs - BloomEndMs + 150) / 350f, 0f, 1f);
            // the verdict is the biggest words on the printout (scaled with the map: result screen, card, panel)
            // a named corner takes two lines in the empty top-left of the chart: the corner, then its count
            var k = area.Size.X / 1344f;
            if (named is { } nc)
            {
                var hs = Mathf.Max(36, Mathf.RoundToInt(84f * k));
                var ss = Mathf.Max(22, Mathf.RoundToInt(44f * k));
                var ks = Mathf.Max(16, Mathf.RoundToInt(28f * k));
                const string kicker = "LEAST NOTICED";
                var count = string.Create(Inv, $"{_result.Finding.Corners[(int)nc].Hits} OF 8 FLARES CAUGHT HERE");
                var cw = Mathf.Max(display.GetStringSize(Geometry.CornerName(nc).ToUpperInvariant(), HorizontalAlignment.Left, -1, hs).X, display.GetStringSize(count, HorizontalAlignment.Left, -1, ss).X);
                var d = ks + (6 * k); // the kicker's line pushes the corner and its count down
                var plate = new Rect2(area.Position + new Vector2(14 * k, 10 * k), new Vector2(cw + (22 * k), hs + ss + (26 * k) + d));
                ci.DrawRect(plate, Tokens.Bg.WithAlpha(0.92f * ha / Mathf.Max(hc.A, 0.001f)));
                ci.DrawString(display, area.Position + new Vector2(24 * k, (14 * k) + ks), kicker, HorizontalAlignment.Left, 420 * k, ks, hc.WithAlpha(0.85f * ha));
                ci.DrawString(display, area.Position + new Vector2(24 * k, (12 * k) + hs + d), Geometry.CornerName(nc).ToUpperInvariant(), HorizontalAlignment.Left, 420 * k, hs, hc.WithAlpha(ha));
                ci.DrawString(display, area.Position + new Vector2(24 * k, (22 * k) + hs + ss + d), count, HorizontalAlignment.Left, 420 * k, ss, hc.WithAlpha(ha));
            }
            else
            {
                var hs = Mathf.Max(30, Mathf.RoundToInt(56f * k));
                ci.DrawString(display, area.Position + new Vector2(24 * k, (12 * k) + hs), head, HorizontalAlignment.Left, area.Size.X * 0.56f, hs, hc.WithAlpha(ha));
            }
        }
        if (display is not null && showNumerals)
        {
            // the legend: what a spot and its number mean, so nobody reads "83" as a reaction time
            var la = alpha * Mathf.Clamp((tMs - BloomEndMs + 150) / 350f, 0f, 1f);
            var ls = legendSize;
            var big = ls > 20; // the board, read from ~3 m: two short lines, each set flush right
            var l1 = big ? "caught  ·  number = briefest flare (ms)" : "caught spot  ·  number = briefest flare caught (ms)";
            var l2 = big ? "missed" : "missed spot  ·  ring label = flares caught/shown";
            var w1 = font.GetStringSize(l1, HorizontalAlignment.Left, -1, ls).X;
            var w2 = font.GetStringSize(l2, HorizontalAlignment.Left, -1, ls).X;
            var lw = Mathf.Max(w1, w2);
            var dot = ls * 0.4f;
            var gap = ls * 1.5f;
            var x1 = area.End.X - 16 - gap - (big ? w1 : lw);
            var x2 = area.End.X - 16 - gap - (big ? w2 : lw);
            var y0 = area.Position.Y + (ls * 2f);
            var y2 = y0 + (ls * 1.5f);
            ci.DrawCircle(new Vector2(x1 + dot, y0 - (ls * 0.35f)), dot, Tokens.After.WithAlpha(la), true, -1, true);
            ci.DrawString(font, new Vector2(x1 + gap, y0), l1, HorizontalAlignment.Left, -1, ls, (big ? Tokens.Ink : Tokens.Muted).WithAlpha(la));
            ci.DrawCircle(new Vector2(x2 + dot, y2 - (ls * 0.35f)), dot, Tokens.Before.WithAlpha(la), false, 2f, true);
            ci.DrawCircle(new Vector2(x2 + dot, y2 - (ls * 0.35f)), dot * 0.35f, Tokens.Before.WithAlpha(la), true, -1, true);
            ci.DrawString(font, new Vector2(x2 + gap, y2), l2, HorizontalAlignment.Left, -1, ls, (big ? Tokens.Ink : Tokens.Muted).WithAlpha(la));
        }
        if (stamp is not null)
        {
            ci.DrawString(font, area.Position + new Vector2(18, area.Size.Y - 16), stamp, HorizontalAlignment.Left, area.Size.X * 0.6f, 18, Tokens.Muted.WithAlpha(0.8f * alpha));
        }
        if (printHead && tMs < PrintMs)
        {
            DrawPrintHead(ci, area, Mathf.Clamp(tMs / PrintMs, 0f, 1f), alpha);
        }
    }

    /// <summary>
    /// The thermal print head: everything below it is still blank paper; a warm line with a soft glow travels down
    /// and leaves the ruled chart behind it, like the analyser printing the result.
    /// </summary>
    private static void DrawPrintHead(CanvasItem ci, Rect2 area, float u, float alpha)
    {
        var y = area.Position.Y + (area.Size.Y * Ease(u));
        var blank = new Rect2(area.Position.X - 2, y, area.Size.X + 4, area.End.Y - y + 3);
        ci.DrawRect(blank, Tokens.Bg);
        ci.DrawRect(new Rect2(area.Position.X, y, area.Size.X, area.End.Y - y), Tokens.Rule.WithAlpha(0.35f * alpha), false, 1f);
        for (var g = 0; g < 6; g++)
        {
            var k = 1f - (g / 6f);
            ci.DrawRect(new Rect2(area.Position.X, y - (g * 3f), area.Size.X, 3f), Tokens.After.WithAlpha(0.05f * k * k * alpha));
        }
        ci.DrawLine(new Vector2(area.Position.X, y), new Vector2(area.End.X, y), Tokens.Ink.WithAlpha(0.9f * alpha), 2f);
    }

    /// <summary>
    /// Monitor 2's live map: the same printout grammar (ruled grid, isopters, 28 test spots), painted up to
    /// <paramref name="cursorMs"/> of run time from the catches seen so far. A spot turns amber at the moment of the
    /// run it was first caught, with one expanding ring; nothing marks a miss until the map completes (the finished
    /// printout then takes over). Returns the number of flares caught up to the cursor.
    /// </summary>
    public static int DrawLive(CanvasItem ci, Rect2 area, IReadOnlyList<(int TimeMs, int Location)> catches, long cursorMs, bool reduced)
    {
        var sx = area.Size.X / (float)Constants.CanvasWidth;
        var sy = area.Size.Y / (float)Constants.CanvasHeight;
        var c = area.Position + new Vector2((float)Constants.CenterX * sx, (float)Constants.CenterY * sy);
        for (var gx = 1; gx < 16; gx++)
        {
            var x = area.Position.X + (area.Size.X * gx / 16f);
            ci.DrawLine(new Vector2(x, area.Position.Y), new Vector2(x, area.End.Y), Tokens.Rule, 1f);
        }
        for (var gy = 1; gy < 9; gy++)
        {
            var y = area.Position.Y + (area.Size.Y * gy / 9f);
            ci.DrawLine(new Vector2(area.Position.X, y), new Vector2(area.End.X, y), Tokens.Rule, 1f);
        }
        for (var ring = 0; ring < 3; ring++)
        {
            var k = (float)Constants.RingScales[ring];
            var pts = new Vector2[73];
            for (var i = 0; i < pts.Length; i++)
            {
                var th = Mathf.Tau * i / 72f;
                pts[i] = c + new Vector2((float)(Constants.EllipseA * k) * sx * Mathf.Cos(th), (float)(Constants.EllipseB * k) * sy * Mathf.Sin(th));
            }
            ci.DrawPolyline(pts, Tokens.Before.WithAlpha(0.42f), 1.2f, true);
        }
        ci.DrawArc(c, (float)Constants.RingRadius * sx, 0, Mathf.Tau, 32, Tokens.Muted.WithAlpha(0.6f), 1.2f, true);
        var mm = new Rect2(
            area.Position + new Vector2((float)Constants.MinimapLeft * sx, (float)Constants.MinimapTop * sy),
            new Vector2((float)Constants.MinimapSize * sx, (float)Constants.MinimapSize * sy));
        ci.DrawRect(mm, Tokens.Rule.Lightened(0.15f), false, 1.5f);

        var firstAt = new long[Constants.Locations];
        Array.Fill(firstAt, long.MaxValue);
        var caught = 0;
        foreach (var (t, loc) in catches)
        {
            if (t > cursorMs)
            {
                continue;
            }
            caught++;
            firstAt[loc] = Math.Min(firstAt[loc], t);
        }
        var scale = area.Size.X / 1344f; // the result screen's map width: spots keep their proportion
        for (var loc = 0; loc < Constants.Locations; loc++)
        {
            var p = MapPoint(area, loc);
            var r = (Geometry.IsMinimap(loc) ? SpotRadius * 0.6f : SpotRadius) * scale;
            if (firstAt[loc] != long.MaxValue)
            {
                var since = cursorMs - firstAt[loc];
                if (!reduced && since < 520)
                {
                    var u = since / 520f;
                    ci.DrawArc(p, r + (u * 30f * scale), 0, Mathf.Tau, 40, Tokens.After.WithAlpha((1f - u) * 0.9f), 2.5f, true);
                }
                ci.DrawCircle(p, r, Tokens.After, true, -1, true);
            }
            else
            {
                ci.DrawCircle(p, r, Tokens.Before.WithAlpha(0.8f), false, 1.5f, true);
            }
        }
        return caught;
    }

    /// <summary>The bracketed field as rectangles: the box, or (where it would cover the minimap) an L of two boxes.</summary>
    private static IEnumerable<Rect2> BracketParts(Rect2 area, Corner corner, Rect2 minimap)
    {
        var box = BracketRect(area, corner);
        var mmg = minimap.Grow(10f * area.Size.X / 1344f);
        if (!box.Intersects(mmg) || mmg.Position.X <= box.Position.X || mmg.Position.Y <= box.Position.Y)
        {
            yield return box;
            yield break;
        }
        yield return new Rect2(box.Position, new Vector2(mmg.Position.X - box.Position.X, box.Size.Y));
        yield return new Rect2(new Vector2(mmg.Position.X, box.Position.Y), new Vector2(box.End.X - mmg.Position.X, mmg.Position.Y - box.Position.Y));
    }

    /// <summary>The red-ink box around a corner's six test spots (with room for their numerals).</summary>
    private static Rect2 BracketRect(Rect2 area, Corner corner)
    {
        var k = area.Size.X / 1344f;
        var pts = Geometry.CornerLocations(corner).Select(l => MapPoint(area, l)).ToArray();
        var min = pts.Aggregate((a, b) => new Vector2(Mathf.Min(a.X, b.X), Mathf.Min(a.Y, b.Y))) - (new Vector2(34, 30) * k);
        var max = pts.Aggregate((a, b) => new Vector2(Mathf.Max(a.X, b.X), Mathf.Max(a.Y, b.Y))) + (new Vector2(34, 46) * k);
        return new Rect2(min, max - min);
    }

    private static void DrawBracket(CanvasItem ci, Rect2 area, Corner corner, float k, float alpha, Rect2 minimap)
    {
        var box = BracketRect(area, corner);
        var min = box.Position;
        var max = box.End;
        var col = Tokens.Alert.WithAlpha(alpha);
        var arm = 46f * k;
        var w = 4f + (6f * (1f - k) * (1f - k)); // the stamp lands heavy and settles to a 4 px rule
        // four corner brackets, like an annotation on a chart (all four, even where one lands on the minimap box)
        void L(Vector2 at, Vector2 dx, Vector2 dy)
        {
            ci.DrawLine(at, at + (dx * arm), col, w);
            ci.DrawLine(at, at + (dy * arm), col, w);
        }
        L(min, Vector2.Right, Vector2.Down);
        L(new Vector2(max.X, min.Y), Vector2.Left, Vector2.Down);
        L(new Vector2(min.X, max.Y), Vector2.Right, Vector2.Up);
        var gap = 10f * area.Size.X / 1344f;
        var mmg = minimap.Grow(gap);
        if (box.Intersects(mmg) && mmg.Position.X > min.X && mmg.Position.Y > min.Y)
        {
            // the minimap belongs to no corner: the bracket steps around it (an L), so every dot inside the red ink
            // is one of this corner's own spots and the count in the headline is the count a viewer makes
            L(new Vector2(max.X, mmg.Position.Y), Vector2.Left, Vector2.Up);
            L(new Vector2(mmg.Position.X, max.Y), Vector2.Left, Vector2.Up);
            if (mmg.Position.Y - min.Y < (2 * arm) + 24)
            {
                // the stepped right edge is short: its two arms would stop a few px apart and read as a broken line
                ci.DrawLine(new Vector2(max.X, min.Y), new Vector2(max.X, mmg.Position.Y), col, w);
            }
        }
        else
        {
            L(max, Vector2.Left, Vector2.Up);
        }
    }

    public static float Ease(float u) => 1f - Mathf.Pow(1f - u, 3f);
}
