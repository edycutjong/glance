namespace Glance.Core.Tests;

public class RunTests
{
    private const ulong Seed = 20261226;

    private static Run NewRun() => new(Seed, 60);

    private static Slot FirstFlare(Run run, int skip = 0) => run.Schedule.Slots.Where(s => s.IsFlare).Skip(skip).First();

    private static Slot FirstCatch(Run run) => run.Schedule.Slots.First(s => s.Kind == SlotKind.Catch);

    [Fact]
    public void A_click_120_ms_after_onset_is_a_hit_and_119_ms_is_a_false_alarm()
    {
        var a = NewRun();
        var slot = FirstFlare(a);
        Assert.Equal(ClickOutcome.FalseAlarm, a.Click(slot.OnsetMs + 119));
        var b = NewRun();
        Assert.Equal(ClickOutcome.Hit, b.Click(slot.OnsetMs + 120));
        Assert.True(b.Flares[slot.FlareIndex].Hit);
        Assert.Equal(120, b.Flares[slot.FlareIndex].ReactionMs);
    }

    [Fact]
    public void The_window_end_is_inclusive_and_one_ms_later_the_flare_is_a_miss()
    {
        var a = NewRun();
        var slot = FirstFlare(a);
        Assert.Equal(ClickOutcome.Hit, a.Click(slot.WindowEndMs));
        var b = NewRun();
        Assert.Equal(ClickOutcome.FalseAlarm, b.Click(slot.WindowEndMs + 1));
        Assert.True(b.Flares[slot.FlareIndex].Resolved);
        Assert.False(b.Flares[slot.FlareIndex].Hit);
    }

    [Fact]
    public void A_click_in_a_catch_window_is_a_false_alarm_and_counted_as_catch()
    {
        var run = NewRun();
        var c = FirstCatch(run);
        Assert.Equal(ClickOutcome.CatchFalseAlarm, run.Click(c.OnsetMs + 300));
        Assert.Equal(1, run.FalseAlarms);
        Assert.Equal(1, run.CatchFalseAlarms);
    }

    [Fact]
    public void A_second_click_within_250_ms_of_a_hit_is_an_echo_not_a_false_alarm()
    {
        var run = NewRun();
        var slot = FirstFlare(run);
        Assert.Equal(ClickOutcome.Hit, run.Click(slot.OnsetMs + 300));
        Assert.Equal(ClickOutcome.Echo, run.Click(slot.OnsetMs + 550));
        Assert.Equal(0, run.FalseAlarms);
        Assert.Equal(ClickOutcome.FalseAlarm, run.Click(slot.OnsetMs + 801));
        Assert.Equal(1, run.FalseAlarms);
    }

    [Theory]
    [InlineData(250, ClickOutcome.Echo)]
    [InlineData(251, ClickOutcome.FalseAlarm)]
    public void The_echo_window_ends_at_exactly_250_ms(int after, ClickOutcome expected)
    {
        var run = NewRun();
        var slot = FirstFlare(run);
        Assert.Equal(ClickOutcome.Hit, run.Click(slot.OnsetMs + 300));
        Assert.Equal(expected, run.Click(slot.OnsetMs + 300 + after));
        Assert.Equal(expected == ClickOutcome.Echo ? 0 : 1, run.FalseAlarms);
    }

    [Theory]
    [InlineData(119, ClickOutcome.Ignored)]
    [InlineData(120, ClickOutcome.WarmupHit)]
    [InlineData(1_000, ClickOutcome.WarmupHit)]
    [InlineData(1_001, ClickOutcome.Ignored)]
    public void Warmup_windows_use_the_same_120_to_1000_ms_edges(int after, ClickOutcome expected)
    {
        var run = NewRun();
        Assert.Equal(expected, run.Click(Constants.WarmupOnsetsMs[0] + after));
        Assert.Equal(0, run.FalseAlarms);
    }

    [Fact]
    public void More_than_three_false_alarms_in_5_s_throttle_input_and_throttled_clicks_resolve_nothing()
    {
        var run = NewRun();
        var target = run.Schedule.Slots.First(s => s.IsFlare && s.OnsetMs > 12_000);
        // four false alarms in the 4.5 s before the target's onset (avoiding every open window)
        var t0 = target.OnsetMs - 4_500;
        var fa = new List<int>();
        for (var t = Constants.ScoredStartMs; fa.Count < 4 && t < target.OnsetMs; t += 37)
        {
            if (t >= t0 && !run.Schedule.Slots.Any(s => t - s.OnsetMs >= 120 && t <= s.WindowEndMs))
            {
                fa.Add(t);
            }
        }
        Assert.Equal(4, fa.Count);
        foreach (var t in fa)
        {
            Assert.Equal(ClickOutcome.FalseAlarm, run.Click(t));
        }
        Assert.True(run.ThrottledAt(target.OnsetMs + 300));
        Assert.Equal(ClickOutcome.Throttled, run.Click(target.OnsetMs + 300));
        Assert.Equal(5, run.FalseAlarms);
        run.AdvanceTo(target.WindowEndMs + 1);
        Assert.False(run.Flares[target.FlareIndex].Hit);
    }

    [Fact]
    public void Steady_spam_stays_throttled_and_stops_catching_flares()
    {
        var run = NewRun();
        var outcomes = new List<(int T, ClickOutcome O)>();
        for (var t = 6_000; t < 60_000; t += 300)
        {
            outcomes.Add((t, run.Click(t)));
        }
        var afterFirstTrigger = outcomes.SkipWhile(o => o.O != ClickOutcome.Throttled).ToList();
        Assert.NotEmpty(afterFirstTrigger);
        Assert.DoesNotContain(afterFirstTrigger, o => o.O == ClickOutcome.Hit);
        Assert.True(run.Flares.Count(f => f.Hit) <= 4, $"spam caught {run.Flares.Count(f => f.Hit)} flares");
    }

    [Fact]
    public void An_honest_burst_of_four_false_alarms_costs_only_the_rest_of_that_window()
    {
        var run = NewRun();
        var target = run.Schedule.Slots.Last(s => s.IsFlare && s.OnsetMs < 50_000);
        // four false alarms 6..8 s before the target (outside every window), then nothing: the throttle must be over
        var fa = new List<int>();
        for (var t = target.OnsetMs - 8_000; fa.Count < 4 && t < target.OnsetMs - 5_200; t += 41)
        {
            if (!run.Schedule.Slots.Any(s => t - s.OnsetMs >= 120 && t <= s.WindowEndMs))
            {
                fa.Add(t);
            }
        }
        Assert.Equal(4, fa.Count);
        fa.ForEach(t => run.Click(t));
        Assert.False(run.ThrottledAt(target.OnsetMs + 300));
        Assert.Equal(ClickOutcome.Hit, run.Click(target.OnsetMs + 300));
    }

    [Fact]
    public void Warmup_clicks_get_feedback_but_no_score_and_other_early_clicks_are_free()
    {
        var run = NewRun();
        Assert.Equal(ClickOutcome.WarmupHit, run.Click(1_200 + 300));
        Assert.Equal(ClickOutcome.Ignored, run.Click(2_000));
        Assert.Equal(ClickOutcome.Ignored, run.Click(5_950)); // 1,150 ms after the last warm-up: outside its window
        Assert.Equal(0, run.FalseAlarms);
        Assert.All(run.Flares, f => Assert.False(f.Hit));
    }

    [Fact]
    public void The_shared_staircase_moves_on_hits_and_misses_in_order()
    {
        var run = NewRun();
        var f0 = FirstFlare(run, 0);
        var f1 = FirstFlare(run, 1);
        var f2 = FirstFlare(run, 2);
        run.Click(f0.OnsetMs + 300); // hit -> 130.5
        run.AdvanceTo(f2.OnsetMs + 1); // f1 missed -> 195.75
        Assert.Equal(150, run.Flares[0].PresentedMs, 6);
        Assert.Equal(133.33, run.Flares[1].PresentedMs, 2); // 130.5 ms -> 8 frames
        Assert.Equal(200, run.Flares[2].PresentedMs, 6); // 195.75 ms -> 12 frames
        Assert.True(run.Flares[f1.FlareIndex].Resolved && !run.Flares[f1.FlareIndex].Hit);
    }

    [Fact]
    public void Hit_miss_hit_steps_the_staircase_down_up_down_in_whole_frames()
    {
        var run = NewRun();
        var f = run.Schedule.Slots.Where(s => s.IsFlare).Take(4).ToArray();
        Assert.Equal(ClickOutcome.Hit, run.Click(f[0].OnsetMs + 300)); // 150 -> 130.5
        run.AdvanceTo(f[2].OnsetMs + 1); // f1 missed: 130.5 -> 195.75
        Assert.Equal(ClickOutcome.Hit, run.Click(f[2].OnsetMs + 300)); // 195.75 -> 170.30
        run.AdvanceTo(f[3].OnsetMs + 1);
        var presented = run.Flares.Take(4).Select(x => Math.Round(x.PresentedMs, 2)).ToArray();
        Assert.Equal(new[] { 150.0, 133.33, 200.0, 166.67 }, presented); // 9, 8, 12, 10 frames at 60 Hz
        Assert.Equal(new[] { true, false, true }, run.Flares.Take(3).Select(x => x.Hit).ToArray());
    }

    [Fact]
    public void A_continuous_second_outside_the_ring_is_one_ring_loss()
    {
        var run = NewRun();
        for (var i = 0; i < 59; i++)
        {
            run.RingTick(false);
        }
        Assert.Equal(0, run.RingLosses);
        run.RingTick(false);
        Assert.Equal(1, run.RingLosses);
        for (var i = 0; i < 200; i++)
        {
            run.RingTick(false);
        }
        Assert.Equal(1, run.RingLosses);
        run.RingTick(true);
        for (var i = 0; i < 60; i++)
        {
            run.RingTick(false);
        }
        Assert.Equal(2, run.RingLosses);
    }

    [Fact]
    public void Clicks_after_60_s_are_not_part_of_the_run()
    {
        var run = NewRun();
        Assert.Equal(ClickOutcome.AfterEnd, run.Click(60_001));
        run.Finish();
        Assert.Equal(ClickOutcome.AfterEnd, run.Click(30_000));
    }

    [Fact]
    public void Missing_ring_ticks_at_the_end_count_as_out()
    {
        var run = NewRun();
        for (var i = 0; i < 1_800; i++)
        {
            run.RingTick(true);
        }
        var r = run.Finish();
        Assert.Equal(0.5, r.Fix, 6);
    }

    [Fact]
    public void Flare_envelope_fades_in_holds_and_fades_out()
    {
        Assert.Equal(0, Run.FlareAlpha(-1, 100));
        Assert.Equal(0.5, Run.FlareAlpha(15, 100), 6);
        Assert.Equal(1, Run.FlareAlpha(30, 100));
        Assert.Equal(1, Run.FlareAlpha(130, 100));
        Assert.Equal(0.5, Run.FlareAlpha(145, 100), 6);
        Assert.Equal(0, Run.FlareAlpha(161, 100));
    }

    [Theory]
    [InlineData(BotProfile.Median, 1UL)]
    [InlineData(BotProfile.Noisy, 2UL)]
    [InlineData(BotProfile.Clicker, 3UL)]
    [InlineData(BotProfile.DoubleClicker, 4UL)]
    [InlineData(BotProfile.WalkAway, 5UL)]
    public void Replaying_the_trace_reproduces_the_exact_result(BotProfile profile, ulong seed)
    {
        var played = new BotPlayer(profile, seed * 31).Play(seed);
        var trace = RunTrace.FromJson(played.Trace.ToJson());
        var replayed = Run.Replay(trace);
        Assert.Equal(played.Score, replayed.Score);
        Assert.Equal(played.Det, replayed.Det);
        Assert.Equal(played.Fix, replayed.Fix);
        Assert.Equal(played.FalseAlarms, replayed.FalseAlarms);
        Assert.Equal(played.RingLosses, replayed.RingLosses);
        Assert.Equal(played.FlareHits, replayed.FlareHits);
        Assert.Equal(played.PresentedMs, replayed.PresentedMs);
        Assert.Equal(played.Finding.Sentence(), replayed.Finding.Sentence());
    }

    [Fact]
    public void Visible_reports_the_flare_on_screen_with_its_presented_duration()
    {
        var run = NewRun();
        var slot = FirstFlare(run);
        run.AdvanceTo(slot.OnsetMs + 50);
        var v = run.Visible(slot.OnsetMs + 50).Single();
        Assert.Equal(slot.Index, v.Flare.Slot.Index);
        Assert.Equal(1, v.Alpha);
        Assert.Empty(run.Visible(slot.OnsetMs + 400));
    }
}
