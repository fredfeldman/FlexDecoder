using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// The unidentified 8-tone chord heard on 8314.05 kHz: steady tones on a 160.7 Hz grid, a few
/// sounding at once, switched every 93.3 ms. The dips between its tones once split it in two.
/// </summary>
public sealed class ChordTests
{
    private const double Rate = 12000;
    private const double DialHz = 8_314_000;

    /// <summary>Tones at 14.5 + 160.7 k Hz from 8314 kHz, k = −4 … +3, keyed in bursts, in white noise.</summary>
    internal static SignalCapture Chord(int seed, double seconds = 60, double toneSnrDb = 20, double offsetHz = 2000)
    {
        var random = new Random(seed);
        var n = (int)(seconds * Rate);
        var iq = new float[2 * n];
        var step = (int)Math.Round(Rate / 10.714);
        var gap = (int)(0.003 * Rate);
        double[] tones = [.. Enumerable.Range(-4, 8).Select(k => offsetHz + 14.5 + (160.7 * k))];
        var phases = new double[tones.Length];
        var on = new bool[tones.Length];
        var held = 0;
        var burstLeft = 0;
        var pauseLeft = (int)(0.5 * Rate / step);

        // Noise of unit power per sample; each tone toneSnrDb over the noise in a 100 Hz bin.
        var amplitude = Math.Sqrt(Math.Pow(10, toneSnrDb / 10) * 100 / Rate);
        for (var s = 0; s * step < n; s++)
        {
            if (pauseLeft > 0)
            {
                pauseLeft--;
                Array.Clear(on);
                if (pauseLeft == 0)
                {
                    burstLeft = random.Next(10, 22);
                }
            }
            else if (--burstLeft <= 0)
            {
                pauseLeft = random.Next(20, 55);
                Array.Clear(on);
            }
            else if (--held <= 0)
            {
                held = random.Next(3, 5);
                var count = random.Next(1, 7);
                Array.Clear(on);
                foreach (var t in Enumerable.Range(0, tones.Length).OrderBy(_ => random.Next()).Take(count))
                {
                    on[t] = true;
                }
            }

            for (var i = s * step; i < Math.Min(n, (s + 1) * step); i++)
            {
                double re = 0, im = 0;
                var keyed = i - (s * step) >= gap;
                for (var t = 0; t < tones.Length; t++)
                {
                    phases[t] += 2 * Math.PI * tones[t] / Rate;
                    if (on[t] && keyed)
                    {
                        re += amplitude * Math.Cos(phases[t]);
                        im += amplitude * Math.Sin(phases[t]);
                    }
                }

                iq[2 * i] = (float)(re + Gaussian(random));
                iq[(2 * i) + 1] = (float)(im + Gaussian(random));
            }
        }

        return new SignalCapture(iq, Rate, DialHz - offsetHz, new DateTimeOffset(2026, 12, 11, 13, 27, 34, TimeSpan.Zero), "synthetic");
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>Band-limited noise filling each band (Hz from the capture centre), in white noise of unit power.</summary>
    private static SignalCapture Blocks(int seed, params (double Low, double High)[] bands)
    {
        var random = new Random(seed);
        var n = (int)(20 * Rate);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            iq[2 * i] = (float)Gaussian(random);
            iq[(2 * i) + 1] = (float)Gaussian(random);
        }

        // Random-phase sinusoids 2 Hz apart: 15 dB over the noise in each 5.9 Hz detector bin.
        var amplitude = Math.Sqrt(Math.Pow(10, 1.5) * 2 / Rate);
        foreach (var (low, high) in bands)
        {
            for (var f = low; f <= high; f += 2)
            {
                var phase = 2 * Math.PI * random.NextDouble();
                var w = 2 * Math.PI * f / Rate;
                for (var i = 0; i < n; i++)
                {
                    iq[2 * i] += (float)(amplitude * Math.Cos((w * i) + phase));
                    iq[(2 * i) + 1] += (float)(amplitude * Math.Sin((w * i) + phase));
                }
            }
        }

        return new SignalCapture(iq, Rate, DialHz, DateTimeOffset.UnixEpoch, "synthetic");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Two_halves_with_a_narrow_dip_between_are_one_signal(int seed)
    {
        // As the chord on 8314 kHz: 450 and 530 Hz of signal with 120 Hz of noise between,
        // more than the gap a region may span (after smoothing) but less than the margins either side.
        var found = SignalDetector.Detect(Blocks(seed, (-600, -150), (-30, 500)));
        var region = Assert.Single(found);
        Assert.True(region.LowHz <= DialHz - 600 && region.HighHz >= DialHz + 500, $"{region.LowHz - DialHz:0}…{region.HighHz - DialHz:0} Hz");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Two_signals_with_clear_noise_between_stay_apart(int seed)
    {
        var found = SignalDetector.Detect(Blocks(seed, (-1200, -600), (0, 600)));
        Assert.Equal(2, found.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_chord_is_identified(int seed)
    {
        var harness = new Harness();
        var result = harness.Identifier.Identify(Chord(seed), DialHz - 700, DialHz + 570, probe: false);
        Assert.True(result.Best?.Signature.Id == "chord8",
            string.Join(", ", result.Candidates.Take(3).Select(c => $"{c.Signature.Id} {c.Match:0.00}")));
    }
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_chord_sounds_several_tones_at_once(int seed)
    {
        var f = SignalIdentifier.Measure(Chord(seed), DialHz - 700, DialHz + 570);
        Assert.True(f.TonesAtOnce >= 2.5, $"{f.TonesAtOnce:0.00} tones at once");
        Assert.Equal(Core.Decoding.Modulation.ParallelTone, Classifier.ModulationEvidence(f).MaxBy(e => e.Value).Key);
    }

    [Theory]
    [InlineData(1, 20.0)]
    [InlineData(2, 10.0)]
    public void Mfsk_sounds_one_tone_at_a_time(int seed, double snrDb)
    {
        foreach (var profile in new[] { Dsp.HfChannelProfile.Awgn, Dsp.HfChannelProfile.Moderate })
        {
            var signal = Simulation.SyntheticSignals.Make("ale2g", 12, new Random(seed));
            var capture = Harness.Capture(signal, profile, snrDb, seed + 1000);
            var f = SignalIdentifier.Measure(capture, signal.CentreHz - 1300, signal.CentreHz + 1300);
            Assert.True(f.TonesAtOnce is >= 0.9 and <= 1.2, $"{profile.Name}: {f.TonesAtOnce:0.00} tones at once");
        }
    }
}
