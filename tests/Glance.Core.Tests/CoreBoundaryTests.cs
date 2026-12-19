namespace Glance.Core.Tests;

/// <summary>Guards architecture key invariant 4: Glance.Core never depends on the engine.</summary>
public class CoreBoundaryTests
{
    [Fact]
    public void Core_does_not_reference_Godot()
    {
        var refs = typeof(SeededRandom).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "");
        Assert.DoesNotContain(refs, n => n.StartsWith("Godot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Describe_names_the_game_and_schema()
    {
        var s = GlanceInfo.Describe("test-engine", "test-runtime");
        Assert.StartsWith("GLANCE core schema=v1", s);
        Assert.Contains("engine=test-engine", s);
    }
}
