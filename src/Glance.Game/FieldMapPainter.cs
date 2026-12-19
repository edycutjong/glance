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
            _revealAtMs[firstCatch[k].Loc] = 250f + (k * step);
        }
        BloomEndMs = 250f + (_caughtSpots * step) + CountDownMs;
    }

    /// <summary>When the last numeral has landed (the bloom takes at most 4 s).</summary>
    public float BloomEndMs { get; }

    public RunResult Result => _result;

    /// <summary>Screen-space position of a location inside the map rectangle (the canvas scaled into it).</summary>
    public static Vector2 MapPoint(Rect2 area, int loc)
    {
        var p = Geometry.Location(loc);
        var sx = area.Size.X / (float)Constants.CanvasWidth;
        var sy = area.Size.Y / (float)Constants.CanvasHeight;
        return area.Position + new Vector2((float)p.X * sx, (float)p.Y * sy);
    }

    /// <summary>Draw the map. <paramref name="tMs"/> is time since the bloom began (use a large value for a settled map).</summary>
    public void Draw(CanvasItem ci, Rect2 area, float tMs, Font font, float alpha = 1f, bool showNumerals = true)
    {
        var sx = area.Size.X / (float)Constants.CanvasWidth;
        var sy = area.Size.Y / (float)Constants.CanvasHeight;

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
        ci.DrawRect(area, Tokens.Muted.WithAlpha(0.55f * alpha), false, 2f);

        // the fixation mark at the centre and the minimap box
        var c = area.Position + new Vector2((float)Constants.CenterX * sx, (float)Constants.CenterY * sy);
        ci.DrawArc(c, (float)Constants.RingRadius * sx, 0, Mathf.Tau, 48, Tokens.Muted.WithAlpha(0.6f * alpha), 1.5f, true);
        ci.DrawLine(c - new Vector2(6, 0), c + new Vector2(6, 0), Tokens.Muted.WithAlpha(0.6f * alpha), 1.5f);
        ci.DrawLine(c - new Vector2(0, 6), c + new Vector2(0, 6), Tokens.Muted.WithAlpha(0.6f * alpha), 1.5f);
        var mm = new Rect2(
            area.Position + new Vector2((float)Constants.MinimapLeft * sx, (float)Constants.MinimapTop * sy),
            new Vector2((float)Constants.MinimapSize * sx, (float)Constants.MinimapSize * sy));
        ci.DrawRect(mm, Tokens.Muted.WithAlpha(0.55f * alpha), false, 1.5f);

        // the named corner's red-ink bracket draws in after the bloom
        if (_result.Finding.Kind == FindingKind.Named && _result.Finding.Corner is { } corner)
        {
            var k = Mathf.Clamp((tMs - BloomEndMs) / 450f, 0f, 1f);
            if (k > 0)
            {
                DrawBracket(ci, area, corner, Ease(k), alpha);
            }
        }

        for (var loc = 0; loc < Constants.Locations; loc++)
        {
            var p = MapPoint(area, loc);
            var r = Geometry.IsMinimap(loc) ? SpotRadius * 0.6f : SpotRadius;
            var reveal = _revealAtMs[loc];
            var caught = _result.BestMs[loc] is not null;
            var since = tMs - reveal;
            var lit = caught && since >= 0;
            if (lit)
            {
                // the moment a spot lights: a single expanding amber ring
                var pulse = Mathf.Clamp(since / 380f, 0f, 1f);
                if (pulse < 1f)
                {
                    ci.DrawArc(p, r + (pulse * 26f), 0, Mathf.Tau, 40, Tokens.After.WithAlpha((1f - pulse) * 0.8f * alpha), 2.5f, true);
                }
                ci.DrawCircle(p, r, Tokens.After.WithAlpha(alpha), true, -1, true);
            }
            else
            {
                ci.DrawCircle(p, r, Tokens.Before.WithAlpha(alpha), false, 2f, true);
                ci.DrawCircle(p, r * 0.35f, Tokens.Before.WithAlpha(alpha), true, -1, true);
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
                var shown = Mathf.Lerp(450f, best, Ease(u));
                label = Mathf.RoundToInt(shown).ToString(Inv);
                col = u < 1f ? Tokens.After : Tokens.Ink;
            }
            else
            {
                label = "—";
                col = Tokens.Before;
            }
            var size = Geometry.IsMinimap(loc) ? 18 : 24;
            ci.DrawString(font, p + new Vector2(-40, r + size + 2), label, HorizontalAlignment.Center, 80, size, col.WithAlpha(alpha));
        }
    }

    private static void DrawBracket(CanvasItem ci, Rect2 area, Corner corner, float k, float alpha)
    {
        var pts = Geometry.CornerLocations(corner).Select(l => MapPoint(area, l)).ToArray();
        var min = pts.Aggregate((a, b) => new Vector2(Mathf.Min(a.X, b.X), Mathf.Min(a.Y, b.Y))) - new Vector2(34, 30);
        var max = pts.Aggregate((a, b) => new Vector2(Mathf.Max(a.X, b.X), Mathf.Max(a.Y, b.Y))) + new Vector2(34, 46);
        var col = Tokens.Alert.WithAlpha(alpha);
        var arm = 46f * k;
        const float w = 4f;
        // four corner brackets, like an annotation on a chart
        ci.DrawLine(min, min + new Vector2(arm, 0), col, w);
        ci.DrawLine(min, min + new Vector2(0, arm), col, w);
        ci.DrawLine(new Vector2(max.X, min.Y), new Vector2(max.X - arm, min.Y), col, w);
        ci.DrawLine(new Vector2(max.X, min.Y), new Vector2(max.X, min.Y + arm), col, w);
        ci.DrawLine(new Vector2(min.X, max.Y), new Vector2(min.X + arm, max.Y), col, w);
        ci.DrawLine(new Vector2(min.X, max.Y), new Vector2(min.X, max.Y - arm), col, w);
        ci.DrawLine(max, max - new Vector2(arm, 0), col, w);
        ci.DrawLine(max, max - new Vector2(0, arm), col, w);
    }

    public static float Ease(float u) => 1f - Mathf.Pow(1f - u, 3f);
}
