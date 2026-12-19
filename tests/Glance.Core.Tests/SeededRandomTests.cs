namespace Glance.Core.Tests;

public class SeededRandomTests
{
    [Fact]
    public void SplitMix64_matches_the_published_first_output_for_seed_zero()
    {
        ulong state = 0;
        Assert.Equal(0xE220A8397B1DCDAFUL, SeededRandom.SplitMix64(ref state));
    }

    // Known answers computed by an independent Python implementation of SplitMix64-seeded xoshiro256**
    // (the same Python code reproduces the published SplitMix64 value asserted above).
    [Theory]
    [InlineData(0UL, 0x99EC5F36CB75F2B4UL, 0xBF6E1F784956452AUL, 0x1A5F849D4933E6E0UL)]
    [InlineData(1UL, 0xB3F2AF6D0FC710C5UL, 0x853B559647364CEAUL, 0x92F89756082A4514UL)]
    [InlineData(123456789UL, 0xD1EEA10C836F0CC2UL, 0xE1BB9DFA08F02548UL, 0x1503F3B726A1B888UL)]
    public void Xoshiro256StarStar_matches_reference_vectors(ulong seed, ulong a, ulong b, ulong c)
    {
        var rng = new SeededRandom(seed);
        Assert.Equal(a, rng.NextUInt64());
        Assert.Equal(b, rng.NextUInt64());
        Assert.Equal(c, rng.NextUInt64());
    }

    [Fact]
    public void Same_seed_gives_the_same_sequence()
    {
        var x = new SeededRandom(42);
        var y = new SeededRandom(42);
        for (var i = 0; i < 10_000; i++)
        {
            Assert.Equal(x.NextUInt64(), y.NextUInt64());
        }
    }

    [Fact]
    public void Different_seeds_diverge()
    {
        Assert.NotEqual(new SeededRandom(1).NextUInt64(), new SeededRandom(2).NextUInt64());
    }

    [Fact]
    public void NextDouble_stays_in_unit_interval()
    {
        var rng = new SeededRandom(7);
        for (var i = 0; i < 100_000; i++)
        {
            var d = rng.NextDouble();
            Assert.InRange(d, 0.0, 0.9999999999999999);
        }
    }

    [Fact]
    public void NextInt_covers_every_bucket_roughly_uniformly()
    {
        const int buckets = 28; // the field has 28 cells
        const int draws = 280_000;
        var counts = new int[buckets];
        var rng = new SeededRandom(2026);
        for (var i = 0; i < draws; i++)
        {
            counts[rng.NextInt(buckets)]++;
        }

        // expected 10,000 per bucket; 5 sigma is about 490
        Assert.All(counts, c => Assert.InRange(c, 9_500, 10_500));
    }

    [Fact]
    public void NextInt_range_respects_bounds_and_rejects_empty_ranges()
    {
        var rng = new SeededRandom(3);
        for (var i = 0; i < 10_000; i++)
        {
            Assert.InRange(rng.NextInt(-5, 5), -5, 4);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => rng.NextInt(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => rng.NextInt(5, 5));
    }
}
