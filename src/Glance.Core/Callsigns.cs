using System.Globalization;

namespace Glance.Core;

/// <summary>
/// Auto-generated callsigns (no keyboard at a booth): 64 adjectives x 64 nouns = 4,096, drawn without replacement
/// within a day so no two of today's players share one. Curated: no people's names, brands, body or violence words.
/// The word list is reviewed by a human in Rider before the booth (HUMAN-TODO).
/// </summary>
public static class Callsigns
{
    public static readonly string[] Adjectives =
    [
        "AMBER", "ASHEN", "AZURE", "BOLD", "BRISK", "CALM", "CHALK", "CLEAR",
        "CLEVER", "COBALT", "COPPER", "COSMIC", "CRISP", "DAPPER", "DAWN", "DUSKY",
        "EAGER", "EARLY", "EMBER", "FABLED", "FLEET", "FROSTY", "GENTLE", "GILDED",
        "GLAD", "GOLDEN", "GRAND", "HUMBLE", "JOLLY", "KEEN", "LIVELY", "LUCKY",
        "LUNAR", "MAPLE", "MELLOW", "MERRY", "MISTY", "NIMBLE", "NOBLE", "OCEAN",
        "PLUCKY", "POLAR", "PROUD", "QUICK", "QUIET", "RAPID", "RUSTY", "SILVER",
        "SLATE", "SOLAR", "SPRY", "STEADY", "SUNNY", "TIDY", "VIVID", "WILD",
        "ZESTY", "WARM", "BRIGHT", "SNOWY", "STARRY", "TAWNY", "VELVET", "WISE",
    ];

    public static readonly string[] Nouns =
    [
        "OWL", "FOX", "LYNX", "HERON", "OTTER", "FINCH", "BADGER", "BISON",
        "COMET", "CRANE", "FALCON", "FERN", "GECKO", "HARE", "IBIS", "KESTREL",
        "KOALA", "LARK", "LLAMA", "MARTEN", "MOOSE", "NEWT", "ORCA", "OSPREY",
        "PANDA", "PUFFIN", "QUAIL", "RAVEN", "SEAL", "SPARROW", "STORK", "SWAN",
        "TAPIR", "TERN", "TOUCAN", "WALRUS", "WREN", "YAK", "ZEBRA", "ACORN",
        "ASTER", "BIRCH", "CLOUD", "DUNE", "FJORD", "GLACIER", "HARBOR", "ISLAND",
        "LAGOON", "MEADOW", "MESA", "NEBULA", "PEBBLE", "PRAIRIE", "QUASAR", "RIVER",
        "SUMMIT", "TUNDRA", "VALLEY", "WILLOW", "BEACON", "COMPASS", "LANTERN", "KITE",
    ];

    public static int Capacity => Adjectives.Length * Nouns.Length;

    public static string At(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{Adjectives[index / Nouns.Length]}-{Nouns[index % Nouns.Length]}");
}

/// <summary>A day's shuffled deck of callsigns; already-used ones (from today's file) are skipped.</summary>
public sealed class CallsignDeck
{
    private readonly int[] _order;
    private readonly HashSet<string> _used;
    private int _next;

    public CallsignDeck(ulong daySeed, IEnumerable<string>? alreadyUsed = null)
    {
        _used = new HashSet<string>(alreadyUsed ?? [], StringComparer.Ordinal);
        _order = Enumerable.Range(0, Callsigns.Capacity).ToArray();
        var rng = new SeededRandom(daySeed);
        for (var i = _order.Length - 1; i > 0; i--)
        {
            var j = rng.NextInt(i + 1);
            (_order[i], _order[j]) = (_order[j], _order[i]);
        }
    }

    public int Remaining => Callsigns.Capacity - _used.Count;

    /// <summary>The next unused callsign; after 4,096 players in one day the deck wraps with a numeric suffix.</summary>
    public string Draw()
    {
        while (_next < _order.Length)
        {
            var c = Callsigns.At(_order[_next++]);
            if (_used.Add(c))
            {
                return c;
            }
        }
        var n = _used.Count;
        var wrapped = string.Create(CultureInfo.InvariantCulture, $"{Callsigns.At(_order[n % _order.Length])}-{(n / _order.Length) + 1}");
        _used.Add(wrapped);
        return wrapped;
    }
}

/// <summary>The same-sitting delta line after an "Again" run (specs: seed-data "Same-sitting delta").</summary>
public static class SittingDelta
{
    public static string Line(RunResult previous, RunResult current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        var d = current.FlaresCaught - previous.FlaresCaught;
        var sign = d > 0 ? "+" : d < 0 ? "−" : "±";
        var tail = Compare(previous, current);
        return string.Create(CultureInfo.InvariantCulture,
            $"vs your last run: {sign}{Math.Abs(d)} caught · edge speed {current.EdgeSpeedMs} ms (was {previous.EdgeSpeedMs}) · {tail}");
    }

    private static string Compare(RunResult a, RunResult b)
    {
        if (!a.Ranked && !b.Ranked)
        {
            return "stamped both runs";
        }
        var fa = a.Finding;
        var fb = b.Finding;
        if (fa.Kind == FindingKind.TooFew && fb.Kind == FindingKind.TooFew)
        {
            return "too few both runs";
        }
        if (fa.Kind == FindingKind.EvenField && fb.Kind == FindingKind.EvenField)
        {
            return "no corner either run";
        }
        if (fa.Kind == FindingKind.Named && fb.Kind == FindingKind.Named && fa.Corner == fb.Corner)
        {
            return "same named corner";
        }
        return "different result: one run is a small sample";
    }
}
