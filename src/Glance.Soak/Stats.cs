using System.Globalization;

namespace Glance.Soak;

/// <summary>Small numeric helpers shared by the soak harnesses (nearest-rank percentiles, least-squares slope).</summary>
internal static class Stats
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Nearest-rank percentile (q in 0..1) of an unsorted sample.</summary>
    public static double Percentile(IEnumerable<double> values, double q)
    {
        var xs = values.OrderBy(v => v).ToArray();
        if (xs.Length == 0) { return double.NaN; }
        var rank = (int)Math.Ceiling(q * xs.Length);
        return xs[Math.Clamp(rank - 1, 0, xs.Length - 1)];
    }

    public static double Median(IEnumerable<double> values) => Percentile(values, 0.5);

    /// <summary>Least-squares slope of y over x.</summary>
    public static double Slope(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        var n = xs.Count;
        if (n < 2) { return 0; }
        var mx = xs.Average();
        var my = ys.Average();
        double num = 0, den = 0;
        for (var i = 0; i < n; i++)
        {
            num += (xs[i] - mx) * (ys[i] - my);
            den += (xs[i] - mx) * (xs[i] - mx);
        }
        return den == 0 ? 0 : num / den;
    }

    public static string F(double v, string fmt = "0.00") => v.ToString(fmt, Inv);

    public static string Verdict(bool pass) => pass ? "PASS" : "FAIL";
}
