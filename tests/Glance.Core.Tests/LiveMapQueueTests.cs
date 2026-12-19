using System.Globalization;

namespace Glance.Core.Tests;

public class LiveMapQueueTests
{
    [Fact]
    public void A_run_is_idle_before_its_delay_and_paints_with_a_steady_lag()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 5_000);

        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(14_999));
        Assert.Equal(0, queue.QueuedCount);
        for (long now = 15_000; now <= 64_000; now += 1_000)
        {
            Assert.Equal(new LiveFrame(LiveMode.Painting, "a", now - 15_000, 0, now == 15_000), queue.At(now));
        }
    }

    [Fact]
    public void Completion_and_hold_have_exact_wall_time_boundaries()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunEnded("a", 60_000, true);

        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 59_999, 0, true), queue.At(69_999));
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(70_000));
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(77_999));
        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(78_000));
    }

    [Theory]
    [InlineData(0, 8_000)]
    [InlineData(3_000, 5_000)]
    [InlineData(7_000, 1_000)]
    [InlineData(20_000, 0)]
    public void A_following_run_catches_up_after_the_previous_hold(int gap, int expectedSkip)
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        Assert.Equal(LiveMode.Painting, queue.At(60_000).Mode);
        queue.RunEnded("a", 60_000, true);
        long secondStart = 60_000 + gap;
        if (gap > 0)
        {
            queue.At(secondStart - 1);
        }
        queue.RunStarted("b", secondStart);

        long release = Math.Max(78_000, secondStart + LiveMapQueue.DelayMs);
        Assert.Equal(gap < 18_000 ? 1 : 0, queue.QueuedCount);
        var before = queue.At(release - 1);
        Assert.Equal(release == 78_000 ? LiveMode.Holding : LiveMode.Idle, before.Mode);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", expectedSkip, expectedSkip, true), queue.At(release));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", expectedSkip + 1, expectedSkip, false), queue.At(release + 1));

        queue.RunEnded("b", secondStart + 60_000, true);
        long completion = secondStart + 60_000 + LiveMapQueue.DelayMs;
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 59_999, expectedSkip, false), queue.At(completion - 1));
        Assert.Equal(new LiveFrame(LiveMode.Holding, "b", 60_000, expectedSkip, false), queue.At(completion));
        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(completion + LiveMapQueue.HoldMs));
    }

    [Fact]
    public void Started_is_reported_once_on_the_first_irregular_painting_frame()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 5_000);
        Assert.Equal(LiveMode.Idle, queue.At(14_000).Mode);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 9_321, 0, true), queue.At(24_321));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 9_321, 0, false), queue.At(24_321));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 22_111, 0, false), queue.At(37_111));
        queue.RunEnded("a", 65_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(76_000));
    }

    [Fact]
    public void Started_fires_once_for_each_run_with_mixed_frame_intervals()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        long[] intervals = [1, 16, 250, 3_000];
        var startsA = 0;
        var startsB = 0;
        var registeredB = false;
        for (long now = 0, frameNumber = 0; now < 150_000; now += intervals[(int)(frameNumber++ % intervals.Length)])
        {
            if (!registeredB && now >= 63_000)
            {
                queue.RunEnded("a", 60_000, true);
                queue.RunStarted("b", 63_000);
                registeredB = true;
            }
            var frame = queue.At(now);
            if (frame.Started)
            {
                Assert.Equal(LiveMode.Painting, frame.Mode);
                if (frame.RunId == "a")
                {
                    startsA++;
                }
                else
                {
                    Assert.Equal("b", frame.RunId);
                    Assert.Equal(5_000, frame.SkipMs);
                    startsB++;
                }
            }
        }
        Assert.Equal(1, startsA);
        Assert.Equal(1, startsB);
    }

    [Fact]
    public void Delayed_first_frame_does_not_inflate_the_scheduled_skip()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunEnded("a", 60_000, true);
        queue.RunStarted("b", 60_000);

        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 10_000, 8_000, true), queue.At(80_000));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 10_001, 8_000, false), queue.At(80_001));
    }

    [Fact]
    public void A_painting_interval_missed_by_frames_does_not_report_started_in_hold()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunEnded("a", 60_000, true);

        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(73_000));
        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(90_000));
    }

    [Fact]
    public void Aborting_the_painting_run_releases_the_next_without_a_hold()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunStarted("b", 1_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 10_000, 0, true), queue.At(20_000));
        Assert.Equal(1, queue.QueuedCount);

        queue.RunEnded("a", 20_000, false);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 9_000, 9_000, true), queue.At(20_000));
        Assert.Equal(0, queue.QueuedCount);
    }

    [Fact]
    public void Aborting_a_run_during_hold_releases_the_queue_immediately()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunEnded("a", 60_000, true);
        queue.RunStarted("b", 60_000);
        Assert.Equal(LiveMode.Holding, queue.At(72_000).Mode);
        queue.RunEnded("a", 72_000, false);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 2_000, 2_000, true), queue.At(72_000));
    }

    [Fact]
    public void Aborting_a_queued_run_removes_it_without_disrupting_the_current_run()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunStarted("b", 1_000);
        Assert.Equal(LiveMode.Painting, queue.At(20_000).Mode);
        queue.RunEnded("b", 20_000, false);
        Assert.Equal(0, queue.QueuedCount);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 10_001, 0, false), queue.At(20_001));

        queue.RunEnded("a", 60_000, true);
        queue.RunStarted("c", 60_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "c", 8_000, 8_000, true), queue.At(78_000));
    }

    [Fact]
    public void Aborting_before_painting_never_emits_started_and_leaves_no_hold()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunStarted("b", 1_000);
        queue.RunEnded("a", 2_000, false);

        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(2_000));
        Assert.Equal(LiveMode.Idle, queue.At(10_999).Mode);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 0, 0, true), queue.At(11_000));
    }

    [Fact]
    public void Reset_during_hold_clears_the_queue_identifiers_and_remembered_time()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunEnded("a", 60_000, true);
        queue.RunStarted("b", 60_000);
        Assert.Equal(LiveMode.Holding, queue.At(70_000).Mode);
        Assert.Equal(1, queue.QueuedCount);

        queue.Reset();
        Assert.Equal(0, queue.QueuedCount);
        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(1_000));
        queue.RunStarted("a", 1_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 0, 0, true), queue.At(11_000));
    }

    [Fact]
    public void Unknown_ends_and_duplicate_starts_are_ignored_even_after_completion_until_reset()
    {
        var queue = new LiveMapQueue();
        queue.RunEnded("unknown", 0, true);
        queue.RunEnded("unknown", 0, false);
        queue.RunStarted("a", 0);
        queue.RunStarted("a", 5_000);
        Assert.Equal(0, queue.QueuedCount);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 0, 0, true), queue.At(10_000));
        queue.RunEnded("a", 60_000, true);
        Assert.Equal(LiveMode.Idle, queue.At(78_000).Mode);
        queue.RunStarted("a", 80_000);
        Assert.Equal(LiveMode.Idle, queue.At(90_000).Mode);

        queue.Reset();
        queue.RunStarted("a", 80_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 0, 0, true), queue.At(90_000));
    }

    [Fact]
    public void Unknown_ends_do_not_reserve_an_identifier_and_aborted_ids_remain_reserved()
    {
        var queue = new LiveMapQueue();
        queue.RunEnded("a", 0, true);
        queue.RunEnded("a", 0, false);
        queue.RunStarted("a", 1_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 0, 0, true), queue.At(11_000));
        queue.RunEnded("a", 12_000, false);
        queue.RunStarted("a", 13_000);
        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(23_000));

        queue.Reset();
        queue.RunStarted("a", 13_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 0, 0, true), queue.At(23_000));
    }

    [Fact]
    public void The_first_completed_end_is_used_and_an_end_before_start_is_zero_length()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 1_000);
        queue.RunEnded("a", 5_000, true);
        queue.RunEnded("a", 6_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 4_000, 0, false), queue.At(15_000));

        queue.Reset();
        queue.RunStarted("b", 10_000);
        queue.RunEnded("b", 9_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "b", 0, 0, false), queue.At(20_000));
        Assert.Equal(LiveMode.Idle, queue.At(28_000).Mode);
    }

    [Fact]
    public void Backward_times_do_not_rewind_painting_or_restore_a_completed_run()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 15_000, 0, true), queue.At(25_000));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 15_000, 0, false), queue.At(12_000));
        queue.RunEnded("a", 60_000, true);
        Assert.Equal(LiveMode.Holding, queue.At(75_000).Mode);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(30_000));
        Assert.Equal(LiveMode.Idle, queue.At(78_000).Mode);
        Assert.Equal(LiveMode.Idle, queue.At(20_000).Mode);
    }

    [Fact]
    public void Three_runs_are_displayed_in_fifo_order_with_independent_skips()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunEnded("a", 60_000, true);
        queue.RunStarted("b", 60_000);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(77_999));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 8_000, 8_000, true), queue.At(78_000));
        queue.RunEnded("b", 120_000, true);
        queue.RunStarted("c", 123_000);
        Assert.Equal(1, queue.QueuedCount);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "b", 60_000, 8_000, false), queue.At(137_999));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "c", 5_000, 5_000, true), queue.At(138_000));
        queue.RunEnded("c", 183_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "c", 60_000, 5_000, false), queue.At(193_000));
        Assert.Equal(LiveMode.Idle, queue.At(201_000).Mode);
    }

    [Fact]
    public void Three_waiting_runs_are_processed_in_fifo_order()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunStarted("b", 10_000);
        queue.RunStarted("c", 20_000);
        queue.RunStarted("d", 30_000);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "a", 20_000, 0, true), queue.At(30_000));
        Assert.Equal(3, queue.QueuedCount);

        queue.RunEnded("a", 60_000, true);
        queue.RunEnded("b", 70_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(77_999));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", 58_000, 58_000, true), queue.At(78_000));
        Assert.Equal(2, queue.QueuedCount);
        queue.RunEnded("c", 80_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "b", 60_000, 58_000, false), queue.At(87_999));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "c", 58_000, 58_000, true), queue.At(88_000));
        Assert.Equal(1, queue.QueuedCount);
        queue.RunEnded("d", 90_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "c", 60_000, 58_000, false), queue.At(97_999));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "d", 58_000, 58_000, true), queue.At(98_000));
        Assert.Equal(0, queue.QueuedCount);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "d", 60_000, 58_000, false), queue.At(100_000));
        Assert.Equal(LiveMode.Idle, queue.At(108_000).Mode);
    }

    [Fact]
    public void A_fully_overlapped_run_does_not_extend_the_schedule_or_emit_started()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunStarted("b", 1_000);
        queue.RunEnded("b", 6_000, true);
        Assert.Equal(LiveMode.Painting, queue.At(10_000).Mode);
        queue.RunEnded("a", 60_000, true);
        queue.RunStarted("c", 65_000);
        Assert.Equal(2, queue.QueuedCount);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(77_999));
        Assert.Equal(new LiveFrame(LiveMode.Painting, "c", 3_000, 3_000, true), queue.At(78_000));
        Assert.Equal(0, queue.QueuedCount);
    }

    [Fact]
    public void A_partially_overlapped_hold_ends_at_its_original_wall_time()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("a", 0);
        queue.RunStarted("b", 2_000);
        queue.RunEnded("a", 60_000, true);
        queue.RunEnded("b", 62_000, true);

        Assert.Equal(new LiveFrame(LiveMode.Holding, "a", 60_000, 0, false), queue.At(77_999));
        Assert.Equal(new LiveFrame(LiveMode.Holding, "b", 60_000, 66_000, false), queue.At(78_000));
        Assert.Equal(new LiveFrame(LiveMode.Holding, "b", 60_000, 66_000, false), queue.At(79_999));
        Assert.Equal(LiveMode.Idle, queue.At(80_000).Mode);
    }

    [Fact]
    public void Timestamp_arithmetic_does_not_wrap_at_long_limits()
    {
        var queue = new LiveMapQueue();
        queue.RunStarted("late", long.MaxValue - 5_000);
        Assert.Equal(new LiveFrame(LiveMode.Idle, null, 0, 0, false), queue.At(long.MaxValue));

        queue.Reset();
        long start = long.MinValue + 1_000;
        queue.RunStarted("early", start);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "early", 0, 0, true), queue.At(start + 10_000));
        queue.RunEnded("early", start + 60_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "early", 60_000, 0, false), queue.At(start + 70_000));
        Assert.Equal(LiveMode.Idle, queue.At(start + 78_000).Mode);

        queue.Reset();
        start = long.MaxValue - 75_000;
        queue.RunStarted("hold", start);
        queue.RunEnded("hold", start + 60_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Holding, "hold", 60_000, 0, false), queue.At(long.MaxValue));

        queue.Reset();
        start = long.MaxValue - 65_000;
        queue.RunStarted("painting", start);
        queue.RunEnded("painting", start + 60_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "painting", 55_000, 0, true), queue.At(long.MaxValue));

        queue.Reset();
        queue.RunStarted("a", long.MinValue);
        queue.RunEnded("a", long.MaxValue - 30_000, true);
        queue.RunStarted("b", long.MinValue + 1);
        queue.RunEnded("b", long.MaxValue - 10_000, true);
        Assert.Equal(new LiveFrame(LiveMode.Painting, "b", long.MaxValue, long.MaxValue, true), queue.At(long.MaxValue - 12_000));
    }

    [Fact]
    public void Seeded_irregular_frames_match_fifo_wall_time_schedule()
    {
        var random = new Random(0x4A34);
        for (var trial = 0; trial < 100; trial++)
        {
            const int count = 5;
            var starts = new long[count];
            var ends = new long[count];
            var releases = new long[count];
            var ids = new string[count];
            var events = new List<(long Time, int Kind, int Run)>();
            for (var i = 0; i < count; i++)
            {
                ids[i] = string.Create(CultureInfo.InvariantCulture, $"run-{i}");
                starts[i] = i == 0 ? 0 : ends[i - 1] + random.Next(0, 20_001);
                ends[i] = starts[i] + random.Next(40_000, 60_001);
                releases[i] = Math.Max(starts[i] + LiveMapQueue.DelayMs,
                    i == 0 ? long.MinValue : ends[i - 1] + LiveMapQueue.DelayMs + LiveMapQueue.HoldMs);
                long complete = ends[i] + LiveMapQueue.DelayMs;
                long holdEnd = complete + LiveMapQueue.HoldMs;
                events.Add((starts[i], 0, i));
                events.Add((ends[i], 1, i));
                foreach (long time in new[] { releases[i] - 1, releases[i], complete - 1, complete, holdEnd - 1, holdEnd })
                {
                    events.Add((time, 2, i));
                }
                for (var j = 0; j < 8; j++)
                {
                    events.Add((starts[i] + random.Next(0, (int)(holdEnd - starts[i] + 1)), 2, i));
                }
            }

            var queue = new LiveMapQueue();
            var seen = new bool[count];
            var lastCursor = Enumerable.Repeat(-1L, count).ToArray();
            var holdVisits = new int[count];
            string? lastHoldingId = null;
            foreach (var (time, kind, run) in events.OrderBy(e => e.Time).ThenBy(e => e.Kind))
            {
                if (kind == 0)
                {
                    queue.RunStarted(ids[run], starts[run]);
                }
                else if (kind == 1)
                {
                    queue.RunEnded(ids[run], ends[run], true);
                }
                else
                {
                    var expected = new LiveFrame(LiveMode.Idle, null, 0, 0, false);
                    for (var i = 0; i < count; i++)
                    {
                        long nominal = starts[i] + LiveMapQueue.DelayMs;
                        long complete = ends[i] + LiveMapQueue.DelayMs;
                        if (time >= releases[i] && time < complete + LiveMapQueue.HoldMs)
                        {
                            bool painting = time < complete;
                            expected = new LiveFrame(painting ? LiveMode.Painting : LiveMode.Holding, ids[i],
                                painting ? time - nominal : ends[i] - starts[i], releases[i] - nominal,
                                painting && !seen[i]);
                            if (painting)
                            {
                                seen[i] = true;
                            }
                            break;
                        }
                    }
                    var actual = queue.At(time);
                    Assert.Equal(expected, actual);
                    Assert.True(actual.SkipMs >= 0);
                    if (actual.RunId is not null)
                    {
                        int index = Array.IndexOf(ids, actual.RunId);
                        Assert.True(actual.CursorMs <= time - starts[index] - LiveMapQueue.DelayMs);
                        Assert.True(actual.CursorMs >= lastCursor[index]);
                        lastCursor[index] = actual.CursorMs;
                        if (actual.Mode == LiveMode.Holding && lastHoldingId != actual.RunId)
                        {
                            holdVisits[index]++;
                        }
                    }
                    lastHoldingId = actual.Mode == LiveMode.Holding ? actual.RunId : null;
                }
            }
            Assert.All(seen, Assert.True);
            Assert.All(holdVisits, visits => Assert.Equal(1, visits));
        }
    }
}