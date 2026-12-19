using System.Text.Json;
using Glance.Core;

namespace Glance.Soak;

/// <summary>Writes the fixed demo bot run (seed fixed in the spec before any code; never swapped for a luckier one).</summary>
internal static class Demo
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static int Run(ulong seed, string bot, string? outPath)
    {
        var profile = BotProfiles.Parse(bot);
        var result = BotPlayer.Demo(seed, profile).Finish();
        var json = JsonSerializer.Serialize(DemoSummary.From(result, profile), Indented);
        if (outPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, json + "\n");
        }
        Console.WriteLine(json);
        Console.WriteLine(DemoSummary.Line(result));
        return 0;
    }
}
