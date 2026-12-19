using System.Globalization;
using System.Runtime.InteropServices;
using Glance.Core;
using Glance.Soak;

// H1 harness entry. P1b: `--calibrate N` measures the pre-registered acceptance bars on N bot runs per profile and
// `--demo` writes the fixed demo bot run. P1e: `--sessions N [--out bench]` is the H1 logic soak (soak.md).
Console.WriteLine(GlanceInfo.Describe("none (H1 logic soak)", RuntimeInformation.FrameworkDescription));

string? Arg(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
var seed = ulong.Parse(Arg("--seed") ?? "20261219", CultureInfo.InvariantCulture);
var build = Arg("--build") ?? "local";

if (args.Contains("--calibrate"))
{
    var n = int.Parse(Arg("--calibrate") ?? "3000", CultureInfo.InvariantCulture);
    return Calibrate.Run(n, seed, Arg("--out"), build);
}
if (args.Contains("--demo"))
{
    return Demo.Run(ulong.Parse(Arg("--demo-seed") ?? "20261226", CultureInfo.InvariantCulture), Arg("--bot") ?? "blind-lower-right", Arg("--out"));
}
if (args.Contains("--playtest-report"))
{
    return Glance.Soak.PlaytestReport.Run(Arg("--playtest-report") ?? "", Arg("--day"));
}
if (args.Contains("--crash-child"))
{
    var i = Array.IndexOf(args, "--crash-child");
    return CrashInjection.RunChild(args[i + 1], args[i + 2], int.Parse(args[i + 3], CultureInfo.InvariantCulture), ulong.Parse(args[i + 4], CultureInfo.InvariantCulture));
}
if (args.Contains("--crash-injection"))
{
    return CrashInjection.RunParent(int.Parse(Arg("--crash-injection") ?? "50", CultureInfo.InvariantCulture), seed, Arg("--out"), build);
}
if (args.Contains("--sessions"))
{
    return SoakH1.Run(int.Parse(Arg("--sessions") ?? "1000", CultureInfo.InvariantCulture), seed, Arg("--out"), build);
}

return 0;
