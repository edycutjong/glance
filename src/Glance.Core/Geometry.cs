namespace Glance.Core;

/// <summary>A point on the 1920 x 1080 logical canvas (y grows downward).</summary>
public readonly record struct Point2(double X, double Y)
{
    public double DistanceTo(Point2 other) => Math.Sqrt(((X - other.X) * (X - other.X)) + ((Y - other.Y) * (Y - other.Y)));
}

/// <summary>Screen corners used by the finding. Index order matches the leaderboard schema (corner 0..3).</summary>
public enum Corner
{
    LowerRight = 0,
    LowerLeft = 1,
    UpperLeft = 2,
    UpperRight = 3,
}

/// <summary>
/// The 28 locations: 24 polar (ring * 8 + angle index; angle index 0 = 22.5 degrees, then clockwise on screen)
/// and 4 minimap cells (24..27 = top-left, top-right, bottom-left, bottom-right of the inset).
/// </summary>
public static class Geometry
{
    private static readonly Point2[] Points = BuildPoints();

    public static IReadOnlyList<Point2> All => Points;

    public static Point2 Location(int index) => Points[index];

    public static bool IsMinimap(int index) => index >= Constants.PolarLocations;

    /// <summary>0 inner, 1 middle, 2 outer; -1 for minimap cells.</summary>
    public static int EccentricityRing(int index) => IsMinimap(index) ? -1 : index / Constants.AnglesPerRing;

    public static int AngleIndex(int index) => IsMinimap(index) ? -1 : index % Constants.AnglesPerRing;

    public static double AngleDegrees(int index) => 22.5 + (45.0 * AngleIndex(index));

    /// <summary>The screen corner a polar location belongs to; null for minimap cells (they belong to no corner).</summary>
    public static Corner? CornerOf(int index) => IsMinimap(index) ? null : (Corner)(AngleIndex(index) / 2);

    public static double FlareRadius(int index) => IsMinimap(index) ? Constants.FlareRadiusMinimap : Constants.FlareRadiusPolar;

    /// <summary>The six polar locations of one corner, in index order.</summary>
    public static int[] CornerLocations(Corner corner)
    {
        var result = new int[6];
        var n = 0;
        for (var i = 0; i < Constants.PolarLocations; i++)
        {
            if (CornerOf(i) == corner)
            {
                result[n++] = i;
            }
        }
        return result;
    }

    public static string CornerName(Corner corner) => corner switch
    {
        Corner.LowerRight => "lower right",
        Corner.LowerLeft => "lower left",
        Corner.UpperLeft => "upper left",
        Corner.UpperRight => "upper right",
        _ => throw new ArgumentOutOfRangeException(nameof(corner)),
    };

    /// <summary>Ring centre at time t (seconds of play) for the four seeded phases.</summary>
    public static Point2 RingCenter(double tSeconds, ReadOnlySpan<double> phases)
    {
        var x = Constants.CenterX
            + (Constants.RingAmpX1 * Math.Sin((2 * Math.PI * tSeconds / Constants.RingPeriodX1) + phases[0]))
            + (Constants.RingAmpX2 * Math.Sin((2 * Math.PI * tSeconds / Constants.RingPeriodX2) + phases[1]));
        var y = Constants.CenterY
            + (Constants.RingAmpY1 * Math.Sin((2 * Math.PI * tSeconds / Constants.RingPeriodY1) + phases[2]))
            + (Constants.RingAmpY2 * Math.Sin((2 * Math.PI * tSeconds / Constants.RingPeriodY2) + phases[3]));
        return new Point2(x, y);
    }

    /// <summary>Upper bound of the ring speed per axis (px/s), from the derivative of the path.</summary>
    public static (double X, double Y) RingPeakSpeed() => (
        (Constants.RingAmpX1 * 2 * Math.PI / Constants.RingPeriodX1) + (Constants.RingAmpX2 * 2 * Math.PI / Constants.RingPeriodX2),
        (Constants.RingAmpY1 * 2 * Math.PI / Constants.RingPeriodY1) + (Constants.RingAmpY2 * 2 * Math.PI / Constants.RingPeriodY2));

    private static Point2[] BuildPoints()
    {
        var points = new Point2[Constants.Locations];
        for (var ring = 0; ring < Constants.RingScales.Length; ring++)
        {
            var k = Constants.RingScales[ring];
            for (var a = 0; a < Constants.AnglesPerRing; a++)
            {
                var theta = (22.5 + (45.0 * a)) * Math.PI / 180.0;
                points[(ring * Constants.AnglesPerRing) + a] = new Point2(
                    Constants.CenterX + (Constants.EllipseA * k * Math.Cos(theta)),
                    Constants.CenterY + (Constants.EllipseB * k * Math.Sin(theta)));
            }
        }
        var q = Constants.MinimapSize / 4;
        var left = Constants.MinimapLeft;
        var top = Constants.MinimapTop;
        points[24] = new Point2(left + q, top + q);
        points[25] = new Point2(left + (3 * q), top + q);
        points[26] = new Point2(left + q, top + (3 * q));
        points[27] = new Point2(left + (3 * q), top + (3 * q));
        return points;
    }
}
