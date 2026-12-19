namespace Glance.Core.Tests;

public class GeometryTests
{
    [Fact]
    public void There_are_28_locations_24_polar_and_4_minimap()
    {
        Assert.Equal(28, Geometry.All.Count);
        Assert.Equal(24, Enumerable.Range(0, 28).Count(i => !Geometry.IsMinimap(i)));
    }

    [Fact]
    public void No_two_locations_are_closer_than_100_px()
    {
        var min = double.MaxValue;
        for (var i = 0; i < 28; i++)
        {
            for (var j = i + 1; j < 28; j++)
            {
                min = Math.Min(min, Geometry.Location(i).DistanceTo(Geometry.Location(j)));
            }
        }
        Assert.True(min >= 100, $"tightest pair {min:0.0} px");
        Assert.Equal(105.8, min, 1);
    }

    [Fact]
    public void Every_polar_flare_centre_is_at_least_150_px_from_a_canvas_edge()
    {
        var closest = Enumerable.Range(0, 24).Select(Geometry.Location)
            .Min(p => new[] { p.X, Constants.CanvasWidth - p.X, p.Y, Constants.CanvasHeight - p.Y }.Min());
        Assert.True(closest >= 150, $"closest {closest:0.0} px");
    }

    [Fact]
    public void Outer_22_5_degree_location_sits_at_least_40_px_outside_the_minimap_inset()
    {
        var p = Geometry.Location(16); // outer ring, angle index 0
        var dx = Math.Max(0, Math.Max(Constants.MinimapLeft - p.X, p.X - (Constants.MinimapLeft + Constants.MinimapSize)));
        var dy = Math.Max(0, Math.Max(Constants.MinimapTop - p.Y, p.Y - (Constants.MinimapTop + Constants.MinimapSize)));
        var d = Math.Sqrt((dx * dx) + (dy * dy));
        Assert.True(d >= 40, $"{d:0.0} px");
    }

    [Fact]
    public void No_polar_location_can_ever_sit_under_the_drifting_ring()
    {
        // ring radius 70 + flare radius 30 + 20 px clearance = 120 px from the box the ring centre can reach
        var left = Constants.CenterX - Constants.RingDriftHalfX;
        var right = Constants.CenterX + Constants.RingDriftHalfX;
        var top = Constants.CenterY - Constants.RingDriftHalfY;
        var bottom = Constants.CenterY + Constants.RingDriftHalfY;
        var min = Enumerable.Range(0, 24).Select(Geometry.Location).Min(p =>
        {
            var dx = Math.Max(0, Math.Max(left - p.X, p.X - right));
            var dy = Math.Max(0, Math.Max(top - p.Y, p.Y - bottom));
            return Math.Sqrt((dx * dx) + (dy * dy));
        });
        Assert.True(min >= 120, $"{min:0.0} px");
    }

    [Fact]
    public void Minimap_cells_lie_inside_the_inset()
    {
        for (var i = 24; i < 28; i++)
        {
            var p = Geometry.Location(i);
            Assert.InRange(p.X - Constants.FlareRadiusMinimap, Constants.MinimapLeft, Constants.MinimapLeft + Constants.MinimapSize);
            Assert.InRange(p.Y + Constants.FlareRadiusMinimap, Constants.MinimapTop, Constants.MinimapTop + Constants.MinimapSize);
            Assert.Null(Geometry.CornerOf(i));
        }
    }

    [Fact]
    public void Each_corner_holds_six_polar_locations_two_per_ring_on_the_right_side_of_the_screen()
    {
        foreach (var c in Enum.GetValues<Corner>())
        {
            var locs = Geometry.CornerLocations(c);
            Assert.Equal(6, locs.Length);
            Assert.All(new[] { 0, 1, 2 }, ring => Assert.Equal(2, locs.Count(l => Geometry.EccentricityRing(l) == ring)));
            foreach (var l in locs)
            {
                var p = Geometry.Location(l);
                var right = p.X > Constants.CenterX;
                var lower = p.Y > Constants.CenterY;
                var expected = (right, lower) switch
                {
                    (true, true) => Corner.LowerRight,
                    (false, true) => Corner.LowerLeft,
                    (false, false) => Corner.UpperLeft,
                    _ => Corner.UpperRight,
                };
                Assert.Equal(expected, c);
            }
        }
    }

    [Fact]
    public void Ring_peak_speed_is_bounded_by_construction()
    {
        var (x, y) = Geometry.RingPeakSpeed();
        Assert.Equal(129.4, x, 1);
        Assert.Equal(96.05, y, 2);
        Assert.True(x <= 130 && y <= 97);
    }

    [Fact]
    public void Ring_centre_stays_inside_its_drift_box()
    {
        var s = Schedule.Create(99);
        for (var t = 0; t <= Constants.RunLengthMs; t += 17)
        {
            var c = s.RingCenterAt(t);
            Assert.InRange(c.X, Constants.CenterX - 150.0001, Constants.CenterX + 150.0001);
            Assert.InRange(c.Y, Constants.CenterY - 90.0001, Constants.CenterY + 90.0001);
        }
    }
}

public class ScheduleTests
{
    public static TheoryData<ulong> Seeds()
    {
        var d = new TheoryData<ulong>();
        foreach (var s in new ulong[] { 0, 1, 2, 42, 20261226, 123456789, ulong.MaxValue })
        {
            d.Add(s);
        }
        return d;
    }

    private static IEnumerable<Schedule> Many(int n = 500) => Enumerable.Range(0, n).Select(i => Schedule.Create((ulong)i * 7919 + 11));

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Forty_slots_from_6_0_to_56_4_s_with_gaps_of_at_least_one_second(ulong seed)
    {
        var s = Schedule.Create(seed);
        Assert.Equal(40, s.Slots.Count);
        Assert.Equal(6_000, s.Slots[0].OnsetMs);
        Assert.Equal(56_400, s.Slots[^1].OnsetMs);
        for (var i = 1; i < 40; i++)
        {
            Assert.True(s.Slots[i].OnsetMs - s.Slots[i - 1].OnsetMs >= 1_000);
        }
    }

    [Fact]
    public void The_schedule_is_a_pure_function_of_the_seed()
    {
        var a = Schedule.Create(20261226);
        var b = Schedule.Create(20261226);
        Assert.Equal(a.Slots, b.Slots);
        Assert.Equal(a.RingPhases, b.RingPhases);
        Assert.NotEqual(a.Slots, Schedule.Create(20261227).Slots);
    }

    [Fact]
    public void Exactly_four_catch_slots_never_first_never_adjacent()
    {
        foreach (var s in Many())
        {
            var c = s.Slots.Where(x => x.Kind == SlotKind.Catch).Select(x => x.Index).ToList();
            Assert.Equal(4, c.Count);
            Assert.DoesNotContain(0, c);
            Assert.All(c, i => Assert.DoesNotContain(i + 1, c));
        }
    }

    [Fact]
    public void Thirty_six_flares_32_polar_4_minimap_exactly_8_per_corner()
    {
        foreach (var s in Many())
        {
            Assert.Equal(36, s.Flares.Count);
            Assert.Equal(32, s.Flares.Count(f => f.Kind == SlotKind.Polar));
            Assert.Equal(4, s.Flares.Count(f => f.Kind == SlotKind.Minimap));
            Assert.Equal(new[] { 24, 25, 26, 27 }, s.Flares.Where(f => f.Kind == SlotKind.Minimap).Select(f => f.Location).Order());
            foreach (var c in Enum.GetValues<Corner>())
            {
                Assert.Equal(8, s.Flares.Count(f => Geometry.CornerOf(f.Location) == c));
            }
            Assert.Equal(Enumerable.Range(0, 36), s.Flares.Select(f => f.FlareIndex));
        }
    }

    [Fact]
    public void Every_block_holds_one_flare_per_corner_and_no_corner_repeats_across_a_block_boundary()
    {
        foreach (var s in Many())
        {
            var polar = s.Flares.Where(f => f.Kind == SlotKind.Polar).ToList();
            for (var b = 0; b < 8; b++)
            {
                var block = polar.Skip(b * 4).Take(4).ToList();
                Assert.All(block, f => Assert.Equal(b, f.Block));
                Assert.Equal(4, block.Select(f => Geometry.CornerOf(f.Location)).Distinct().Count());
            }
            for (var i = 1; i < polar.Count; i++)
            {
                Assert.NotEqual(Geometry.CornerOf(polar[i - 1].Location), Geometry.CornerOf(polar[i].Location));
            }
        }
    }

    [Fact]
    public void Each_corner_shows_its_six_locations_once_then_two_retests_from_its_first_four()
    {
        foreach (var s in Many())
        {
            foreach (var c in Enum.GetValues<Corner>())
            {
                var seq = s.Flares.Where(f => Geometry.CornerOf(f.Location) == c).Select(f => f.Location).ToList();
                Assert.Equal(Geometry.CornerLocations(c).Order(), seq.Take(6).Order());
                var retests = seq.Skip(6).ToList();
                Assert.Equal(2, retests.Distinct().Count());
                Assert.All(retests, r => Assert.Contains(r, seq.Take(4)));
                Assert.All(s.Flares.Where(f => Geometry.CornerOf(f.Location) == c), f => Assert.Equal(f.Block >= 6, f.IsRetest));
            }
        }
    }

    [Fact]
    public void One_minimap_flare_per_run_quarter_never_two_in_a_row()
    {
        foreach (var s in Many())
        {
            var pos = s.Flares.Where(f => f.Kind == SlotKind.Minimap).Select(f => f.FlareIndex).ToList();
            for (var q = 0; q < 4; q++)
            {
                Assert.Single(pos, p => p / 9 == q);
            }
            for (var i = 1; i < 4; i++)
            {
                Assert.True(pos[i] - pos[i - 1] > 1);
            }
        }
    }

    [Fact]
    public void Response_windows_are_min_of_1000_ms_and_the_gap_and_never_overlap()
    {
        foreach (var s in Many(200))
        {
            for (var i = 0; i < 40; i++)
            {
                var slot = s.Slots[i];
                var expected = i < 39 ? Math.Min(1_000, s.Slots[i + 1].OnsetMs - slot.OnsetMs) : 1_000;
                Assert.Equal(expected, slot.WindowMs);
                if (i < 39)
                {
                    Assert.True(slot.WindowEndMs <= s.Slots[i + 1].OnsetMs);
                }
            }
        }
    }

    [Fact]
    public void Warmup_is_four_flares_one_per_corner_on_the_inner_ring_before_6_s()
    {
        var w = Schedule.Warmup;
        Assert.Equal(new[] { 1_200, 2_400, 3_600, 4_800 }, w.Select(x => x.OnsetMs));
        Assert.Equal(4, w.Select(x => Geometry.CornerOf(x.Location)).Distinct().Count());
        Assert.All(w, x => Assert.Equal(0, Geometry.EccentricityRing(x.Location)));
    }

    [Fact]
    public void Corners_are_drawn_evenly_by_block_position_over_many_seeds()
    {
        // time balance: no corner is systematically first (or last) in a block
        var first = new int[4];
        foreach (var s in Many(2000))
        {
            foreach (var f in s.Flares.Where(f => f.Kind == SlotKind.Polar).Chunk(4).Select(b => b[0]))
            {
                first[(int)Geometry.CornerOf(f.Location)!]++;
            }
        }
        var mean = first.Average();
        Assert.All(first, n => Assert.InRange(n, mean * 0.95, mean * 1.05));
    }
}

public class StaircaseTests
{
    [Fact]
    public void Starts_at_150_ms_and_presents_whole_frames()
    {
        var s = new Staircase(60);
        Assert.Equal(150, s.CurrentMs);
        Assert.Equal(9, s.PresentedFrames);
        Assert.Equal(150, s.PresentedMs, 6);
    }

    [Fact]
    public void Hit_shrinks_by_0_87_down_to_D_min_and_miss_grows_by_1_5_up_to_450()
    {
        var s = new Staircase(60);
        s.Hit();
        Assert.Equal(130.5, s.CurrentMs, 6);
        for (var i = 0; i < 50; i++)
        {
            s.Hit();
        }
        Assert.Equal(50, s.CurrentMs, 6);
        Assert.Equal(3, s.PresentedFrames);
        for (var i = 0; i < 10; i++)
        {
            s.Miss();
        }
        Assert.Equal(450, s.CurrentMs, 6);
        Assert.Equal(27, s.PresentedFrames);
    }

    [Theory]
    [InlineData(60, 50.0)]
    [InlineData(75, 53.33)]
    [InlineData(120, 50.0)]
    [InlineData(144, 55.56)]
    [InlineData(240, 50.0)]
    public void D_min_is_the_larger_of_50_ms_and_3_frames_in_whole_frames(double hz, double expectedMs)
    {
        var s = new Staircase(hz);
        Assert.Equal(expectedMs, s.MinMs, 2);
        Assert.True(s.MinFrames >= 3);
    }

    [Fact]
    public void Perfect_sequence_is_the_same_for_every_seed_and_ends_at_D_min()
    {
        var d = Staircase.PerfectSequence(60);
        Assert.Equal(36, d.Length);
        Assert.Equal(150, d[0], 6);
        Assert.Equal(50, d[^1], 6);
        Assert.True(d.Zip(d.Skip(1)).All(p => p.Second <= p.First));
    }

    [Fact]
    public void Rejects_an_impossible_refresh_rate()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Staircase(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Staircase(double.NaN));
    }
}
