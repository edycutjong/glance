namespace Glance.Core.Tests;

public class SessionTests
{
    private static SessionStateMachine NewMachine(ulong firstSeed = 1000)
    {
        var next = firstSeed;
        return new SessionStateMachine(() => next++, 60);
    }

    /// <summary>Drive time in 1/60 s steps with the cursor inside the ring and a mouse move every frame.</summary>
    private static void Play(SessionStateMachine m, ref long now, long untilMs, bool moving = true)
    {
        while (now < untilMs)
        {
            now += 16;
            if (moving)
            {
                m.Activity(now);
            }
            else
            {
                m.Update(now);
            }
            m.RingTick(true);
        }
    }

    [Fact]
    public void Full_loop_attract_countdown_play_result_reset()
    {
        var m = NewMachine();
        var finished = 0;
        m.RunFinished += _ => finished++;
        long now = 0;
        Assert.Equal(SessionState.Attract, m.State);
        Assert.Null(m.Run);

        m.Click(now);
        Assert.Equal(SessionState.Countdown, m.State);
        Assert.NotNull(m.Run);

        Play(m, ref now, 2_990);
        Assert.Equal(SessionState.Countdown, m.State);
        Play(m, ref now, 3_010);
        Assert.Equal(SessionState.Playing, m.State);

        Play(m, ref now, 3_000 + 59_990);
        Assert.Equal(SessionState.Playing, m.State);
        Play(m, ref now, 3_000 + 60_010);
        Assert.Equal(SessionState.Result, m.State);
        Assert.Equal(1, finished);
        Assert.NotNull(m.LastResult);

        Play(m, ref now, 63_000 + 15_990);
        Assert.Equal(SessionState.Result, m.State);
        Play(m, ref now, 63_000 + 16_010);
        Assert.Equal(SessionState.Attract, m.State);
        Assert.Null(m.Run);
        Assert.Equal(1, finished);
    }

    [Fact]
    public void Clicks_during_play_reach_the_run_and_clicks_elsewhere_do_not()
    {
        var m = NewMachine();
        long now = 0;
        m.Click(now);
        Assert.Null(m.Click(1_000)); // countdown: ignored
        Play(m, ref now, 3_000 + 7_000);
        Assert.Equal(SessionState.Playing, m.State);
        Assert.NotNull(m.Click(now));
    }

    [Fact]
    public void Again_is_locked_briefly_then_starts_a_new_run_in_the_same_sitting()
    {
        var m = NewMachine();
        long now = 0;
        m.Click(now);
        Play(m, ref now, 63_020);
        Assert.Equal(SessionState.Result, m.State);
        var first = m.LastResult!;
        Assert.False(m.Again(now)); // inside the 1.5 s lock
        Play(m, ref now, 63_000 + 1_600);
        Assert.True(m.Again(now));
        Assert.Equal(SessionState.Countdown, m.State);
        Assert.Same(first, m.PreviousInSitting);
        Assert.NotEqual(first.Seed, m.Run!.Seed);
    }

    [Fact]
    public void Ten_seconds_idle_shows_the_pulse_and_three_more_abort_the_run_unrecorded()
    {
        var m = NewMachine();
        var finished = 0;
        var aborted = 0;
        m.RunFinished += _ => finished++;
        m.RunAborted += () => aborted++;
        long now = 0;
        m.Click(now);
        Play(m, ref now, 3_000 + 5_000);
        var idleFrom = now;
        Play(m, ref now, idleFrom + 9_900, moving: false);
        Assert.False(m.IdleWarning);
        Play(m, ref now, idleFrom + 10_010, moving: false);
        Assert.True(m.IdleWarning);
        Play(m, ref now, idleFrom + 13_010, moving: false);
        Assert.Equal(SessionState.Attract, m.State);
        Assert.Null(m.Run);
        Assert.Equal(1, aborted);
        Assert.Equal(0, finished);
    }

    [Fact]
    public void Moving_during_the_pulse_cancels_the_abort()
    {
        var m = NewMachine();
        long now = 0;
        m.Click(now);
        Play(m, ref now, 3_000 + 2_000);
        var idleFrom = now;
        Play(m, ref now, idleFrom + 11_000, moving: false);
        Assert.True(m.IdleWarning);
        m.Activity(now);
        Assert.False(m.IdleWarning);
        Play(m, ref now, idleFrom + 14_000, moving: false);
        Assert.Equal(SessionState.Playing, m.State);
    }

    [Theory]
    [InlineData(31_900, true)]
    [InlineData(32_000, false)]
    public void Going_idle_aborts_only_if_the_abort_lands_before_45_s_of_play(int lastMoveAtPlayMs, bool aborts)
    {
        var m = NewMachine();
        long now = 0;
        m.Click(now);
        m.Update(3_000);
        Assert.Equal(SessionState.Playing, m.State);
        var start = m.StateStartMs;
        for (now = start; now < start + lastMoveAtPlayMs; now += 100)
        {
            m.Activity(now);
            m.RingTick(true);
        }
        m.Activity(start + lastMoveAtPlayMs);
        for (now = start + lastMoveAtPlayMs; now <= start + 46_000; now += 50)
        {
            m.Update(now);
        }
        Assert.Equal(aborts ? 1 : 0, m.RunsAborted);
        Assert.Equal(aborts ? SessionState.Attract : SessionState.Playing, m.State);
    }

    [Fact]
    public void A_player_who_stops_after_32_s_still_gets_a_recorded_run()
    {
        var m = NewMachine();
        var finished = 0;
        m.RunFinished += _ => finished++;
        long now = 0;
        m.Click(now);
        Play(m, ref now, 3_000 + 32_100);
        Play(m, ref now, 3_000 + 60_100, moving: false);
        Assert.Equal(SessionState.Result, m.State);
        Assert.Equal(1, finished);
        Assert.Equal(0, m.RunsAborted);
    }

    [Fact]
    public void A_thousand_back_to_back_sessions_leave_no_live_run_and_count_exactly()
    {
        var m = NewMachine();
        var finished = 0;
        m.RunFinished += _ => finished++;
        long now = 0;
        for (var i = 0; i < 1000; i++)
        {
            m.Click(now);
            // large steps: the machine must not depend on frame-by-frame updates
            now += 3_000;
            m.Activity(now);
            for (var t = 0; t < 60; t++)
            {
                now += 1_000;
                m.Activity(now);
            }
            Assert.Equal(SessionState.Result, m.State);
            now += 16_001;
            m.Update(now);
            Assert.Equal(SessionState.Attract, m.State);
            Assert.Null(m.Run);
            Assert.Null(m.PreviousInSitting);
        }
        Assert.Equal(1000, finished);
        Assert.Equal(1000, m.RunsFinished);
        Assert.Equal(0, m.RunsAborted);
    }

    [Fact]
    public void Operator_reset_returns_to_attract_from_any_state()
    {
        var m = NewMachine();
        long now = 0;
        m.Click(now);
        Play(m, ref now, 10_000);
        m.ResetToAttract();
        Assert.Equal(SessionState.Attract, m.State);
        Assert.Null(m.Run);
    }
}

public class CallsignTests
{
    [Fact]
    public void Sixty_four_distinct_clean_words_each_side()
    {
        Assert.Equal(64, Callsigns.Adjectives.Distinct().Count());
        Assert.Equal(64, Callsigns.Nouns.Distinct().Count());
        Assert.All(Callsigns.Adjectives.Concat(Callsigns.Nouns), w => Assert.Matches("^[A-Z]{3,8}$", w));
        Assert.Empty(Callsigns.Adjectives.Intersect(Callsigns.Nouns));
    }

    [Fact]
    public void A_day_deck_never_repeats_a_callsign_in_4096_draws()
    {
        var deck = new CallsignDeck(20261226);
        var drawn = Enumerable.Range(0, Callsigns.Capacity).Select(_ => deck.Draw()).ToList();
        Assert.Equal(Callsigns.Capacity, drawn.Distinct().Count());
        Assert.Matches("^[A-Z]+-[A-Z]+-2$", deck.Draw());
    }

    [Fact]
    public void Callsigns_already_used_today_are_skipped_after_a_restart()
    {
        var first = new CallsignDeck(7);
        var used = Enumerable.Range(0, 10).Select(_ => first.Draw()).ToList();
        var restarted = new CallsignDeck(7, used);
        Assert.DoesNotContain(restarted.Draw(), used);
    }

    [Fact]
    public void Same_sitting_delta_states_the_change_with_counts()
    {
        var a = new BotPlayer(BotProfile.Median, 1).Play(11);
        var b = new BotPlayer(BotProfile.Median, 2).Play(12);
        var line = SittingDelta.Line(a, b);
        Assert.StartsWith("vs your last run: ", line);
        Assert.Contains($"edge speed {b.EdgeSpeedMs} ms (was {a.EdgeSpeedMs})", line);
        var clicker = new BotPlayer(BotProfile.Clicker, 3).Play(13);
        Assert.EndsWith("stamped both runs", SittingDelta.Line(clicker, clicker));
    }
}

public class DemoRunTests
{
    [Fact]
    public void The_demo_run_is_identical_every_time()
    {
        var a = BotPlayer.Demo(20261226, BotProfile.BlindLowerRight).Finish();
        var b = BotPlayer.Demo(20261226, BotProfile.BlindLowerRight).Finish();
        Assert.Equal(DemoSummary.Line(a), DemoSummary.Line(b));
        Assert.Equal(20261226UL, a.Seed);
    }

    [Fact]
    public void Bot_profile_slugs_round_trip()
    {
        foreach (var p in Enum.GetValues<BotProfile>())
        {
            Assert.Equal(p, BotProfiles.Parse(p.Slug()));
        }
        Assert.Throws<ArgumentException>(() => BotProfiles.Parse("nope"));
    }
}
