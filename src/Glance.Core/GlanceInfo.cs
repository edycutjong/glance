namespace Glance.Core;

/// <summary>Identity strings shared by the game, the soak harness and the tests.</summary>
public static class GlanceInfo
{
    public const string Name = "GLANCE";

    /// <summary>Schema version written into every leaderboard line (<c>"v"</c>).</summary>
    public const int SchemaVersion = 1;

    /// <summary>Human-readable build identity; <paramref name="engine"/> is filled by the host (Godot or the soak console).</summary>
    public static string Describe(string engine, string runtime) =>
        $"{Name} core schema=v{SchemaVersion} engine={engine} runtime={runtime}";
}
