using Godot;

namespace Glance.Game;

/// <summary>
/// Procedural sound: every effect is synthesised in code at start-up (sines, filtered noise, envelopes) into 16-bit
/// PCM <see cref="AudioStreamWav"/> buffers, so there is no audio asset to license and nothing to download.
/// The palette is a visual-field analyser's: short clean beeps, a thermal printer's chatter, a rubber stamp.
/// Rule: no sound ever marks a flare's ONSET (that would turn a peripheral-vision test into a hearing test);
/// sounds only answer the player's own click, the countdown, the end of the run and the printout.
/// The game is fully playable muted (F5); the visuals carry every state.
/// </summary>
public sealed partial class Sfx : Node
{
    public enum Cue { Count, Go, CatchInner, CatchMiddle, CatchOuter, CatchMinimap, FalseAlarm, RingLost, RunEnd, Print, Stamp, Even, Hover, Press }

    private const int Rate = 44_100;
    private const int Voices = 10;
    private const int DotNotes = 12;
    private readonly Dictionary<Cue, AudioStreamWav> _cues = [];
    private readonly AudioStreamWav[] _dots = new AudioStreamWav[DotNotes];
    private readonly AudioStreamPlayer[] _voices = new AudioStreamPlayer[Voices];
    private int _next;

    /// <summary>Cues played so far, by name (the capture/soak logs read this; nothing is inferred from silence).</summary>
    public Dictionary<string, int> Played { get; } = [];

    public override void _Ready()
    {
        for (var i = 0; i < Voices; i++)
        {
            _voices[i] = new AudioStreamPlayer { Bus = "Master" };
            AddChild(_voices[i]);
        }
        // a perimeter's tone pair: A5 for the count, E6 for go
        _cues[Cue.Count] = Wav(Beep(880, 0.085, 0.32));
        _cues[Cue.Go] = Wav(Beep(1318.5, 0.16, 0.36));
        // a caught flare: a soft two-partial bell; the further out it was caught, the lower and rounder it rings
        _cues[Cue.CatchInner] = Wav(Bell(1046.5, 0.22, 0.30));
        _cues[Cue.CatchMiddle] = Wav(Bell(880.0, 0.24, 0.30));
        _cues[Cue.CatchOuter] = Wav(Bell(659.3, 0.28, 0.32));
        _cues[Cue.CatchMinimap] = Wav(Mix(Bell(1174.7, 0.16, 0.22), Delay(Bell(1568.0, 0.18, 0.20), 0.055)));
        // a false alarm: a dull low tick, deliberately unmusical, quiet
        _cues[Cue.FalseAlarm] = Wav(Tick(150, 0.05, 0.30));
        // the ring lost: a short falling blip
        _cues[Cue.RingLost] = Wav(Glide(520, 330, 0.13, 0.16));
        // the run is over: the analyser's two-tone "test complete"
        _cues[Cue.RunEnd] = Wav(Mix(Beep(880, 0.11, 0.28), Delay(Beep(1318.5, 0.22, 0.28), 0.12)));
        // the printout feeds: a thermal print head stepping line by line
        _cues[Cue.Print] = Wav(Printer(0.52, 0.22));
        // the red-ink finding lands: a rubber stamp on paper
        _cues[Cue.Stamp] = Wav(Stamp(0.42));
        // an even field: a settled, open fifth (nothing to flag)
        _cues[Cue.Even] = Wav(Mix(Bell(523.3, 0.5, 0.18), Bell(784.0, 0.5, 0.14)));
        _cues[Cue.Hover] = Wav(Tick(2400, 0.012, 0.06));
        _cues[Cue.Press] = Wav(Tick(1600, 0.025, 0.16));
        // the bloom: one soft dot per caught spot, climbing a pentatonic scale as the map fills
        double[] scale = [1, 9 / 8.0, 5 / 4.0, 3 / 2.0, 5 / 3.0];
        for (var i = 0; i < DotNotes; i++)
        {
            var f = 523.25 * scale[i % 5] * Math.Pow(2, i / 5);
            _dots[i] = Wav(Mix(Bell(f, 0.12, 0.13), Noise(0.006, 0.05, 7)));
        }
    }

    /// <summary>Write every cue (and the bloom's dot scale) as 16-bit WAV files into <paramref name="dir"/>.</summary>
    public void Dump(string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var (cue, wav) in _cues)
        {
            wav.SaveToWav(Path.Combine(dir, cue + ".wav"));
        }
        for (var i = 0; i < DotNotes; i++)
        {
            _dots[i].SaveToWav(Path.Combine(dir, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Dot{i:00}.wav")));
        }
        GD.Print("SFX dumped " + (_cues.Count + DotNotes) + " cues to " + dir);
    }

    public void Play(Cue cue, float volumeDb = 0f) => Start(_cues[cue], volumeDb, cue.ToString());

    /// <summary>The k-th spot of the bloom (0-based); the pitch climbs with k, so a full map sounds like a full map.</summary>
    public void Dot(int k, int of)
    {
        var idx = of <= 1 ? 0 : (int)Math.Round(k * (DotNotes - 1) / (double)Math.Max(of - 1, DotNotes - 1));
        Start(_dots[Math.Clamp(idx, 0, DotNotes - 1)], -2f, "Dot");
    }

    private void Start(AudioStreamWav wav, float volumeDb, string name)
    {
        Played[name] = Played.GetValueOrDefault(name) + 1;
        var v = _voices[_next];
        _next = (_next + 1) % Voices;
        v.Stream = wav;
        v.VolumeDb = volumeDb;
        v.Play();
    }

    // ---------------- synthesis (pure functions of their arguments: identical bytes on every start) ----------------
    private static float[] Buffer(double seconds) => new float[(int)(seconds * Rate)];

    private static float Env(int i, int n, double attack, double decayK)
    {
        var t = i / (double)Rate;
        var a = Math.Min(1.0, t / attack);
        var tail = Math.Min(1.0, (n - i) / (Rate * 0.004)); // 4 ms anti-click tail
        return (float)(a * Math.Exp(-decayK * t) * tail);
    }

    private static float[] Beep(double f, double dur, double amp)
    {
        var b = Buffer(dur);
        for (var i = 0; i < b.Length; i++)
        {
            var t = i / (double)Rate;
            var hold = Math.Min(1.0, Math.Min(t / 0.004, (b.Length - i) / (Rate * 0.012)));
            b[i] = (float)(amp * hold * (Math.Sin(Math.Tau * f * t) + (0.12 * Math.Sin(Math.Tau * 2 * f * t))));
        }
        return b;
    }

    private static float[] Bell(double f, double dur, double amp)
    {
        var b = Buffer(dur);
        for (var i = 0; i < b.Length; i++)
        {
            var t = i / (double)Rate;
            var e = Env(i, b.Length, 0.003, 4.6 / dur);
            b[i] = (float)(amp * e * (Math.Sin(Math.Tau * f * t) + (0.35 * Math.Sin(Math.Tau * 2.01 * f * t) * Math.Exp(-18 * t)) + (0.08 * Math.Sin(Math.Tau * 3.0 * f * t))));
        }
        return b;
    }

    private static float[] Tick(double f, double dur, double amp)
    {
        var b = Buffer(dur);
        for (var i = 0; i < b.Length; i++)
        {
            var t = i / (double)Rate;
            var s = Math.Sin(Math.Tau * f * t);
            b[i] = (float)(amp * Env(i, b.Length, 0.0008, 5.5 / dur) * Math.Tanh(2.2 * s));
        }
        return b;
    }

    private static float[] Glide(double f0, double f1, double dur, double amp)
    {
        var b = Buffer(dur);
        var ph = 0.0;
        for (var i = 0; i < b.Length; i++)
        {
            var u = i / (double)b.Length;
            ph += Math.Tau * (f0 + ((f1 - f0) * u)) / Rate;
            b[i] = (float)(amp * Env(i, b.Length, 0.004, 3.0 / dur) * Math.Sin(ph));
        }
        return b;
    }

    private static float[] Noise(double dur, double amp, int seed)
    {
        var rng = new Glance.Core.SeededRandom((ulong)seed);
        var b = Buffer(dur);
        for (var i = 0; i < b.Length; i++)
        {
            b[i] = (float)(amp * Env(i, b.Length, 0.0005, 4.0 / dur) * ((rng.NextDouble() * 2) - 1));
        }
        return b;
    }

    private static float[] Printer(double dur, double amp)
    {
        // a print head steps ~95 lines/s: each step is a tiny band-passed noise burst plus a faint motor whine
        var rng = new Glance.Core.SeededRandom(9_301);
        var b = Buffer(dur);
        double lp = 0, hp = 0, prev = 0;
        for (var i = 0; i < b.Length; i++)
        {
            var t = i / (double)Rate;
            var stepPhase = (t * 95.0) % 1.0;
            var burst = Math.Exp(-stepPhase * 38.0);
            var n = (rng.NextDouble() * 2) - 1;
            lp += 0.35 * (n - lp);          // low-pass
            hp = 0.92 * (hp + lp - prev);   // high-pass: a papery band
            prev = lp;
            var whine = 0.05 * Math.Sin(Math.Tau * 1900 * t);
            var fade = Math.Min(1.0, Math.Min(t / 0.01, (b.Length - i) / (Rate * 0.05)));
            b[i] = (float)(amp * fade * ((burst * hp * 1.8) + whine));
        }
        return b;
    }

    private static float[] Stamp(double amp)
    {
        // a thump (pitch dropping 140 -> 60 Hz) under a short papery slap
        var rng = new Glance.Core.SeededRandom(4_242);
        var b = Buffer(0.24);
        var ph = 0.0;
        double lp = 0;
        for (var i = 0; i < b.Length; i++)
        {
            var t = i / (double)Rate;
            ph += Math.Tau * (60 + (80 * Math.Exp(-t * 30))) / Rate;
            var body = Math.Sin(ph) * Math.Exp(-t * 16);
            lp += 0.5 * ((((rng.NextDouble() * 2) - 1) * Math.Exp(-t * 70)) - lp);
            var tail = Math.Min(1.0, (b.Length - i) / (Rate * 0.01));
            b[i] = (float)(amp * tail * Math.Tanh((1.6 * body) + (1.1 * lp)));
        }
        return b;
    }

    private static float[] Delay(float[] src, double seconds)
    {
        var pad = (int)(seconds * Rate);
        var b = new float[src.Length + pad];
        Array.Copy(src, 0, b, pad, src.Length);
        return b;
    }

    private static float[] Mix(float[] a, float[] b)
    {
        var m = new float[Math.Max(a.Length, b.Length)];
        for (var i = 0; i < m.Length; i++)
        {
            m[i] = (i < a.Length ? a[i] : 0) + (i < b.Length ? b[i] : 0);
        }
        return m;
    }

    private static AudioStreamWav Wav(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var s = (short)Math.Clamp((int)Math.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            bytes[2 * i] = (byte)(s & 0xFF);
            bytes[(2 * i) + 1] = (byte)((s >> 8) & 0xFF);
        }
        return new AudioStreamWav { Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = Rate, Stereo = false, Data = bytes };
    }
}
