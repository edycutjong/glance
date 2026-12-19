namespace Glance.Core;

public enum SlotKind
{
    Polar,
    Minimap,
    Catch,
}

/// <summary>One of the 40 scored slots. Catch slots show nothing; their window still exists (a click there is a false alarm).</summary>
public sealed record Slot(
    int Index,
    SlotKind Kind,
    int OnsetMs,
    int WindowEndMs,
    int Location,
    int FlareIndex,
    int Block,
    bool IsRetest)
{
    public bool IsFlare => Kind != SlotKind.Catch;

    /// <summary>Response window length: min(1000 ms, gap to the next onset). Windows never overlap.</summary>
    public int WindowMs => WindowEndMs - OnsetMs;
}

/// <summary>One unscored warm-up flare (t = 1.2 .. 4.8 s, one per corner, D = 450 ms).</summary>
public sealed record WarmupFlare(int OnsetMs, int Location);

/// <summary>
/// The deterministic stimulus schedule: a pure function of the 64-bit seed (specs: seed-data "Schedule").
/// Durations are NOT part of it: the shared staircase assigns D at each onset from the response history.
/// </summary>
public sealed class Schedule
{
    // Independent sub-streams, so a change in one draw never shifts another.
    private const ulong StreamGaps = 0x9E37_79B9_7F4A_7C15UL;
    private const ulong StreamCatch = 0xBF58_476D_1CE4_E5B9UL;
    private const ulong StreamCorners = 0x94D0_49BB_1331_11EBUL;
    private const ulong StreamBlocks = 0xD6E8_FEB8_6659_FD93UL;
    private const ulong StreamMinimap = 0xA076_1D64_78BD_642FUL;
    private const ulong StreamRing = 0xE703_7ED1_A0B4_28DBUL;
    private const ulong StreamTies = 0x8EBC_6AF0_9C88_C6E3UL;

    private Schedule(ulong seed, Slot[] slots, double[] ringPhases)
    {
        Seed = seed;
        Slots = slots;
        RingPhases = ringPhases;
        Flares = slots.Where(s => s.IsFlare).OrderBy(s => s.FlareIndex).ToArray();
    }

    public ulong Seed { get; }

    public IReadOnlyList<Slot> Slots { get; }

    /// <summary>The 36 flare slots in presentation order.</summary>
    public IReadOnlyList<Slot> Flares { get; }

    public IReadOnlyList<double> RingPhases { get; }

    public static IReadOnlyList<WarmupFlare> Warmup { get; } =
        Constants.WarmupOnsetsMs.Select((t, i) => new WarmupFlare(t, Constants.WarmupLocations[i])).ToArray();

    /// <summary>A seeded stream for tie-breaks (the finding's exact ties), independent of every schedule draw.</summary>
    public static SeededRandom TieBreaker(ulong seed) => new(seed ^ StreamTies);

    public Point2 RingCenterAt(int tMs) => Geometry.RingCenter(tMs / 1000.0, RingPhases.ToArray());

    public static Schedule Create(ulong seed)
    {
        var onsets = Onsets(new SeededRandom(seed ^ StreamGaps));
        var catchSet = CatchSlots(new SeededRandom(seed ^ StreamCatch));
        var flareOrder = FlareSequence(seed);

        var slots = new Slot[Constants.SlotCount];
        var f = 0;
        for (var i = 0; i < Constants.SlotCount; i++)
        {
            var end = i + 1 < Constants.SlotCount
                ? Math.Min(onsets[i] + Constants.MaxResponseMs, onsets[i + 1])
                : onsets[i] + Constants.MaxResponseMs;
            if (catchSet.Contains(i))
            {
                slots[i] = new Slot(i, SlotKind.Catch, onsets[i], end, -1, -1, -1, false);
                continue;
            }
            var (loc, block, retest) = flareOrder[f];
            var kind = Geometry.IsMinimap(loc) ? SlotKind.Minimap : SlotKind.Polar;
            slots[i] = new Slot(i, kind, onsets[i], end, loc, f, block, retest);
            f++;
        }

        var ring = new SeededRandom(seed ^ StreamRing);
        var phases = new double[4];
        for (var i = 0; i < 4; i++)
        {
            phases[i] = ring.NextDouble() * 2 * Math.PI;
        }
        return new Schedule(seed, slots, phases);
    }

    /// <summary>40 onsets from 6.0 s to 56.4 s: 39 gaps of 1.0 s plus a seeded share of the remaining 11.4 s.</summary>
    internal static int[] Onsets(SeededRandom rng)
    {
        const int gaps = Constants.SlotCount - 1;
        var weights = new double[gaps];
        var sum = 0.0;
        for (var i = 0; i < gaps; i++)
        {
            weights[i] = rng.NextDouble();
            sum += weights[i];
        }
        var spare = (double)(Constants.LastOnsetMs - Constants.FirstOnsetMs - (gaps * Constants.MinGapMs));
        var onsets = new int[Constants.SlotCount];
        onsets[0] = Constants.FirstOnsetMs;
        var acc = 0.0;
        for (var i = 0; i < gaps; i++)
        {
            acc += Constants.MinGapMs + (spare * weights[i] / sum);
            // integer ms; floor keeps every gap >= 1000 ms after rounding, the last onset is pinned exactly
            onsets[i + 1] = Constants.FirstOnsetMs + (int)Math.Floor(acc + 1e-9);
        }
        onsets[^1] = Constants.LastOnsetMs;
        for (var i = 1; i < onsets.Length; i++)
        {
            if (onsets[i] - onsets[i - 1] < Constants.MinGapMs)
            {
                onsets[i] = onsets[i - 1] + Constants.MinGapMs;
            }
        }
        return onsets;
    }

    /// <summary>Exactly 4 catch slots: never the first slot, never two adjacent.</summary>
    internal static HashSet<int> CatchSlots(SeededRandom rng)
    {
        while (true)
        {
            var set = new HashSet<int>();
            while (set.Count < Constants.CatchSlots)
            {
                set.Add(rng.NextInt(1, Constants.SlotCount));
            }
            if (set.All(s => !set.Contains(s + 1)))
            {
                return set;
            }
        }
    }

    /// <summary>
    /// The 36 flares in order: 8 blocks of 4 polar flares (one per corner, seeded order, no corner twice in a row
    /// across a block boundary) with one minimap flare per run quarter at a seeded, never-adjacent position.
    /// Each corner presents its 6 locations once in a seeded order, then 2 re-tests drawn from the first 4 of
    /// that order; re-tests never depend on hits or misses.
    /// </summary>
    internal static (int Location, int Block, bool Retest)[] FlareSequence(ulong seed)
    {
        // per-corner location order (8 per corner)
        var cornerRng = new SeededRandom(seed ^ StreamCorners);
        var perCorner = new int[4][];
        for (var c = 0; c < 4; c++)
        {
            var locs = Geometry.CornerLocations((Corner)c);
            Shuffle(locs, cornerRng);
            var first4 = locs.Take(4).ToArray();
            Shuffle(first4, cornerRng);
            perCorner[c] = [.. locs, first4[0], first4[1]];
        }

        // block orders
        var blockRng = new SeededRandom(seed ^ StreamBlocks);
        var polar = new List<(int, int, bool)>(Constants.PolarFlares);
        var last = -1;
        for (var b = 0; b < Constants.Blocks; b++)
        {
            int[] order;
            do
            {
                order = [0, 1, 2, 3];
                Shuffle(order, blockRng);
            }
            while (order[0] == last);
            foreach (var c in order)
            {
                polar.Add((perCorner[c][b], b, b >= 6));
            }
            last = order[^1];
        }

        // minimap positions: one per quarter of the 36-flare sequence (9 each), never adjacent
        var mmRng = new SeededRandom(seed ^ StreamMinimap);
        int[] mmPos;
        do
        {
            mmPos = [mmRng.NextInt(0, 9), 9 + mmRng.NextInt(0, 9), 18 + mmRng.NextInt(0, 9), 27 + mmRng.NextInt(0, 9)];
        }
        while (mmPos[1] - mmPos[0] == 1 || mmPos[2] - mmPos[1] == 1 || mmPos[3] - mmPos[2] == 1);
        var mmCells = new[] { 24, 25, 26, 27 };
        Shuffle(mmCells, mmRng);

        var result = new (int, int, bool)[Constants.Flares];
        var p = 0;
        var m = 0;
        for (var i = 0; i < Constants.Flares; i++)
        {
            if (m < 4 && mmPos[m] == i)
            {
                result[i] = (mmCells[m], -1, false);
                m++;
            }
            else
            {
                result[i] = polar[p++];
            }
        }
        return result;
    }

    private static void Shuffle(int[] a, SeededRandom rng)
    {
        for (var i = a.Length - 1; i > 0; i--)
        {
            var j = rng.NextInt(i + 1);
            (a[i], a[j]) = (a[j], a[i]);
        }
    }
}
