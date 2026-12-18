using FlexDecoder.Core.Decoding;
using FlexDecoder.Identify;
using Xunit;
using Xunit.Abstractions;

namespace FlexDecoder.Identify.Tests;

/// <summary>Receiver birdies and external noise are named as such, never as a transmission.</summary>
public sealed class InterferenceTests(ITestOutputHelper output)
{
    private const double Rate = 24_000;

    [Fact]
    public void Birdies_and_noise_are_not_taken_for_signals()
    {
        var harness = new Harness();
        var wrong = new List<string>();
        var cases = new (string Name, Func<Random, float[]> Make)[]
        {
            ("carrier 25 dB", r => Tones(r, 10, [(1200, 25, 0, 0)])),
            ("carrier 12 dB", r => Tones(r, 10, [(1200, 12, 0, 0)])),
            ("wobbling carrier ±15 Hz/0.7 Hz", r => Tones(r, 10, [(1200, 20, 15, 0)])),
            ("phase-noise carrier 30 Hz", r => Tones(r, 10, [(1200, 22, 0, 30)])),
            ("birdie pair 400 Hz", r => Tones(r, 10, [(1000, 18, 0, 0), (1400, 18, 0, 0)])),
            ("birdie family 250 Hz x5", r => Tones(r, 10, [(500, 15, 2, 0), (750, 17, 2, 0), (1000, 18, 2, 0), (1250, 16, 2, 0), (1500, 14, 2, 0)])),
            ("noise hump 2.5 kHz +8 dB", r => Hump(r, 10, 2500, 8, 0)),
            ("noise hump 2.5 kHz +15 dB", r => Hump(r, 10, 2500, 15, 0)),
            ("noise hump 6 kHz +10 dB", r => Hump(r, 10, 6000, 10, 0)),
            ("buzz 100 Hz pulses 3 kHz", r => Hump(r, 10, 3000, 14, 100)),
            ("impulses 7/s 3 kHz", r => Hump(r, 10, 3000, 14, -7)),
        };
        foreach (var (name, make) in cases)
        {
            for (var seed = 1; seed <= 2; seed++)
            {
                var iq = make(new Random(seed));
                var capture = new SignalCapture(iq, Rate, 8_000_000, DateTimeOffset.UtcNow, "probe");
                var found = harness.Identifier.Detect(capture);
                output.WriteLine($"{name} #{seed}: {found.Count} region(s)");
                foreach (var d in found)
                {
                    var id = harness.Identifier.Identify(capture, d.LowHz, d.HighHz, probe: false);
                    var f = id.Features;
                    output.WriteLine($"   {d.LowHz - 8e6:0}..{d.HighHz - 8e6:0} -> {id.Best?.Signature.Id} {id.Best?.Confidence:P0} | bw {f.BandwidthHz:0} snr {f.SnrDb:0} cv {f.EnvelopeCv:0.00} lv {f.FrequencyLevels} spr {f.FrequencySpreadHz:0} rep {f.Repeat:0.#}/{f.RepeatStrength:0.00} env {f.EnvelopeRate?.Value:0.#}/{f.EnvelopeRate?.StrengthDb:0} frq {f.FrequencyRate?.Value:0.#}/{f.FrequencyRate?.StrengthDb:0} comb {f.CombSpacingHz:0}/{f.CombStrength:0.00}x{f.CombTones} syl {f.Syllabic:0.00} st {f.SteadyToneFraction:0.00}x{f.SteadyTones} | "
                        + string.Join(", ", id.Candidates.Take(3).Select(c => $"{c.Signature.Id} {c.Match:0.00}")));
                    if (!id.OnlyNoiseFloor && id.Best?.Signature.Category is not (ModeCategory.Interference or ModeCategory.Test))
                    {
                        wrong.Add($"{name} #{seed} at {d.CentreHz - 8e6:0} Hz taken for {id.Best?.Signature.Id}");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>Noise at unit power per 3 kHz plus tones (offset, dB over the noise in 3 kHz... per bin it stands far higher), wobble Hz, phase-noise Hz.</summary>
    private static float[] Tones(Random r, double seconds, (double Hz, double Db, double Wobble, double PhaseNoise)[] tones)
    {
        var n = (int)(seconds * Rate);
        var iq = Noise(r, n);
        foreach (var (hz, db, wobble, pn) in tones)
        {
            var a = Math.Sqrt(Math.Pow(10, db / 10) * 3000 / Rate);
            double phase = 0, walk = 0;
            for (var i = 0; i < n; i++)
            {
                walk += pn > 0 ? Gauss(r) * Math.Sqrt(2 * Math.PI * pn / Rate) : 0;
                phase += 2 * Math.PI * (hz + (wobble * Math.Sin(2 * Math.PI * 0.7 * i / Rate))) / Rate;
                iq[2 * i] += (float)(a * Math.Cos(phase + walk));
                iq[(2 * i) + 1] += (float)(a * Math.Sin(phase + walk));
            }
        }

        return iq;
    }

    /// <summary>A band of noise <paramref name="width"/> wide, <paramref name="db"/> over the floor; pulsed at a rate (negative: random impulses per second).</summary>
    private static float[] Hump(Random r, double seconds, double width, double db, double pulses)
    {
        var n = (int)(seconds * Rate);
        var iq = Noise(r, n);
        var band = Noise(r, n);
        // Crude low-pass by moving average, then shift to +1 kHz.
        var taps = Math.Max(1, (int)(Rate / width));
        var gain = Math.Sqrt(Math.Pow(10, db / 10) * taps);
        double sr = 0, si = 0;
        for (var i = 0; i < n; i++)
        {
            sr += band[2 * i];
            si += band[(2 * i) + 1];
            if (i >= taps)
            {
                sr -= band[2 * (i - taps)];
                si -= band[(2 * (i - taps)) + 1];
            }

            var on = pulses > 0 ? ((i * pulses / Rate) % 1) < 0.15 : pulses < 0 ? r.NextDouble() < -pulses * 0.003 / Rate * 1000 / 3 : true;
            var g = on ? gain / taps * (pulses != 0 ? 3 : 1) : 0;
            var ph = 2 * Math.PI * 1000 * i / Rate;
            iq[2 * i] += (float)(g * ((sr * Math.Cos(ph)) - (si * Math.Sin(ph))));
            iq[(2 * i) + 1] += (float)(g * ((sr * Math.Sin(ph)) + (si * Math.Cos(ph))));
        }

        return iq;
    }

    private static float[] Noise(Random r, int n)
    {
        var iq = new float[2 * n];
        var s = Math.Sqrt(Rate / 3000 / 2);
        for (var i = 0; i < 2 * n; i++)
        {
            iq[i] = (float)(Gauss(r) * s);
        }

        return iq;
    }

    private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
