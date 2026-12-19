namespace Glance.Core;

/// <summary>
/// Bot profiles (specs: seed-data "Bot response model"). A stress model for tests and the soak, never a claim about
/// human perception; nothing a human sees is tuned on it alone, and the attract ghost map is never a bot.
/// </summary>
public enum BotProfile
{
    Novice,
    Median,
    Strong,
    Fatigue,
    Learning,
    Lapse,
    Hesitant,
    DoubleClicker,
    BlindLowerRight,
    BlindUpperLeft,
    Clicker,
    RhythmClicker,
    WalkAway,
    Noisy,
    Perfect,
    NeverNotices,
}

public static class BotProfiles
{
    /// <summary>The eight profiles with no weak region (the false-finding bar applies to each).</summary>
    public static readonly BotProfile[] EvenField =
    [
        BotProfile.Strong, BotProfile.Median, BotProfile.Novice, BotProfile.Fatigue,
        BotProfile.Learning, BotProfile.Lapse, BotProfile.Hesitant, BotProfile.DoubleClicker,
    ];

    public static string Slug(this BotProfile p) => p switch
    {
        BotProfile.DoubleClicker => "double-clicker",
        BotProfile.BlindLowerRight => "blind-lower-right",
        BotProfile.BlindUpperLeft => "blind-upper-left",
        BotProfile.RhythmClicker => "rhythm-clicker",
        BotProfile.WalkAway => "walk-away",
        BotProfile.NeverNotices => "never-notices",
        _ => p.ToString().ToLowerInvariant(),
    };

    public static BotProfile Parse(string slug) =>
        Enum.GetValues<BotProfile>().FirstOrDefault(p => p.Slug() == slug, (BotProfile)(-1)) is var p && (int)p >= 0
            ? p
            : throw new ArgumentException($"unknown bot profile '{slug}'", nameof(slug));
}

/// <summary>
/// Plays one run as a bot: P(notice) = 1 / (1 + exp(-k ln(D / D50))), k = 2.5, D50 = base x eccentricity x corner x g(t);
/// log-normal reaction time; profile-specific clicking habits. Drives a real <see cref="Run"/>, so the scoring under
/// test is the shipped code path.
/// </summary>
public sealed class BotPlayer
{
    private const double K = 2.5;
    private readonly BotProfile _profile;
    private readonly SeededRandom _rng;
    private readonly double _ringIn;
    private readonly double _lapseStartMs;
    private readonly double _walkAwayMs;

    /// <param name="profile">Which habits and sensitivity the bot has.</param>
    /// <param name="botSeed">Seed for the bot's own draws (independent of the schedule seed).</param>
    /// <param name="ringIn">Only for <see cref="BotProfile.NeverNotices"/>: the exact ring-in fraction to produce.</param>
    public BotPlayer(BotProfile profile, ulong botSeed, double ringIn = 0.95)
    {
        _profile = profile;
        _rng = new SeededRandom(botSeed);
        _ringIn = ringIn;
        _lapseStartMs = Constants.ScoredStartMs + (_rng.NextDouble() * (Constants.RunLengthMs - Constants.ScoredStartMs - 6_000));
        _walkAwayMs = 6_000 + (_rng.NextDouble() * 26_000); // stops before 32 s of play (soak.md mix)
    }

    public BotProfile Profile => _profile;

    /// <summary>The fixed demo run (`--demo-seed S --bot P`): the bot's own seed is derived from the schedule seed,
    /// so the game, the soak tool and the tests replay the identical run.</summary>
    public static Run Demo(ulong seed, BotProfile profile, double refreshHz = 60) =>
        new BotPlayer(profile, seed ^ 0xB07_DE40UL).PlayRun(seed, refreshHz);

    /// <summary>Play a full run on this seed and return the finished result.</summary>
    public RunResult Play(ulong seed, double refreshHz = 60) => PlayRun(seed, refreshHz).Finish();

    /// <summary>Play a full run and return it unfinished-scored (the caller can read the trace and call Finish).</summary>
    public Run PlayRun(ulong seed, double refreshHz = 60)
    {
        var run = new Run(seed, refreshHz);
        var pending = new PriorityQueue<int, int>();
        foreach (var t in BackgroundClicks())
        {
            pending.Enqueue(t, t);
        }
        foreach (var w in Schedule.Warmup)
        {
            if (Notices(Constants.WarmupDurationMs, w.Location, w.OnsetMs) && Reaction() is { } rt && rt <= Constants.MaxResponseMs)
            {
                var t = w.OnsetMs + rt;
                pending.Enqueue(t, t);
            }
        }

        foreach (var slot in run.Schedule.Slots)
        {
            Drain(run, pending, slot.OnsetMs);
            run.AdvanceTo(slot.OnsetMs + 1);
            if (!slot.IsFlare)
            {
                continue;
            }
            var flare = run.Flares[slot.FlareIndex];
            if (!Notices(flare.PresentedMs, slot.Location, slot.OnsetMs) || Reaction() is not { } reaction)
            {
                continue;
            }
            var late = _profile == BotProfile.Noisy && _rng.NextDouble() < 0.10;
            if (late)
            {
                reaction += 300 + (int)(_rng.NextDouble() * 300);
            }
            else if (reaction < Constants.MinResponseMs || slot.OnsetMs + reaction > slot.WindowEndMs)
            {
                continue; // too fast or too slow for its window: a miss (the bot does not press)
            }
            var click = slot.OnsetMs + reaction;
            pending.Enqueue(click, click);
            if (_profile == BotProfile.DoubleClicker && _rng.NextDouble() < 0.30)
            {
                var second = click + 80 + (int)(_rng.NextDouble() * 120);
                pending.Enqueue(second, second);
            }
        }
        Drain(run, pending, Constants.RunLengthMs);

        foreach (var inside in RingSamples())
        {
            run.RingTick(inside);
        }
        return run;
    }

    private static void Drain(Run run, PriorityQueue<int, int> pending, int untilInclusiveMs)
    {
        while (pending.TryPeek(out var t, out _) && t <= untilInclusiveMs)
        {
            pending.Dequeue();
            run.Click(t);
        }
    }

    private bool Notices(double durationMs, int location, int onsetMs)
    {
        switch (_profile)
        {
            case BotProfile.Perfect:
                return true;
            case BotProfile.NeverNotices or BotProfile.Clicker or BotProfile.RhythmClicker:
                return false;
            case BotProfile.Lapse when onsetMs >= _lapseStartMs && onsetMs < _lapseStartMs + 6_000:
                return false;
            case BotProfile.WalkAway when onsetMs >= _walkAwayMs:
                return false;
            default:
                break;
        }
        var d50 = BaseD50() * Eccentricity(location) * CornerFactor(location) * TimeFactor(onsetMs);
        var p = 1.0 / (1.0 + Math.Exp(-K * Math.Log(durationMs / d50)));
        return _rng.NextDouble() < p;
    }

    private int? Reaction()
    {
        if (_profile == BotProfile.Perfect)
        {
            return 200;
        }
        var (median, sigma) = _profile == BotProfile.Hesitant ? (800.0, 0.45) : (420.0, 0.25);
        return (int)Math.Round(median * Math.Exp(sigma * Gaussian()));
    }

    private double BaseD50() => _profile switch
    {
        BotProfile.Strong => 60,
        BotProfile.Novice => 100,
        BotProfile.Hesitant => 90,
        _ => 75,
    };

    private static double Eccentricity(int location) => Geometry.EccentricityRing(location) switch
    {
        0 => 1.0,
        1 => 1.3,
        2 => 1.7,
        _ => 1.5,
    };

    private double CornerFactor(int location) => (_profile, Geometry.CornerOf(location)) switch
    {
        (BotProfile.BlindLowerRight, Corner.LowerRight) => 3.0,
        (BotProfile.BlindUpperLeft, Corner.UpperLeft) => 3.0,
        _ => 1.0,
    };

    private double TimeFactor(int onsetMs)
    {
        var u = Math.Clamp(onsetMs / (double)Constants.RunLengthMs, 0, 1);
        return _profile switch
        {
            BotProfile.Fatigue => 0.8 + (0.8 * u),
            BotProfile.Learning => 1.6 - (0.8 * u),
            _ => 1.0,
        };
    }

    /// <summary>Clicks not tied to a flare: spam, rhythm, honest phantom presses.</summary>
    private List<int> BackgroundClicks()
    {
        var clicks = new List<int>();
        switch (_profile)
        {
            case BotProfile.Clicker:
                for (var t = 500.0 + (_rng.NextDouble() * 300); t < Constants.RunLengthMs; t += 220 + (_rng.NextDouble() * 160))
                {
                    clicks.Add((int)t);
                }
                break;
            case BotProfile.RhythmClicker:
                for (var t = 1_000.0 + (_rng.NextDouble() * 1_250); t < Constants.RunLengthMs; t += 1_100 + (_rng.NextDouble() * 300))
                {
                    clicks.Add((int)t);
                }
                break;
            case BotProfile.Noisy:
                var n = Poisson(2.0);
                for (var i = 0; i < n; i++)
                {
                    clicks.Add(Constants.ScoredStartMs + (int)(_rng.NextDouble() * (Constants.RunLengthMs - Constants.ScoredStartMs)));
                }
                break;
            default:
                break;
        }
        return clicks;
    }

    /// <summary>3,600 ring samples. Most profiles: a two-state chain (mean out-episode 0.4 s) around a profile fix level.</summary>
    private bool[] RingSamples()
    {
        var samples = new bool[Constants.RingTicks];
        if (_profile == BotProfile.Perfect)
        {
            Array.Fill(samples, true);
            return samples;
        }
        if (_profile == BotProfile.NeverNotices)
        {
            // exact fraction, spread evenly: in each 1 s block the first (1 - r) x 60 ticks are out (never a 1 s loss)
            var outPerSecond = (int)Math.Round((1 - _ringIn) * Constants.RingTickHz);
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = i % Constants.RingTickHz >= outPerSecond;
            }
            return samples;
        }
        var fix = _profile switch
        {
            BotProfile.Strong => 0.93,
            BotProfile.Novice => 0.76,
            BotProfile.Hesitant => 0.84,
            BotProfile.Clicker => 0.80,
            _ => 0.86,
        };
        const double meanOut = 24; // ticks
        var pBack = 1 / meanOut;
        var pLeave = (1 - fix) / fix / meanOut;
        var inside = true;
        for (var i = 0; i < samples.Length; i++)
        {
            if (_profile == BotProfile.WalkAway && Run.TickTimeMs(i) >= _walkAwayMs)
            {
                samples[i] = false;
                continue;
            }
            inside = inside ? _rng.NextDouble() >= pLeave : _rng.NextDouble() < pBack;
            samples[i] = inside;
        }
        return samples;
    }

    private double Gaussian()
    {
        var u1 = 1.0 - _rng.NextDouble();
        var u2 = _rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    private int Poisson(double mean)
    {
        var l = Math.Exp(-mean);
        var k = 0;
        var p = 1.0;
        do
        {
            k++;
            p *= _rng.NextDouble();
        }
        while (p > l);
        return k - 1;
    }
}
