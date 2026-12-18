using FlexDecoder.Core.Decoding;
using Xunit;
using Xunit.Abstractions;

namespace FlexDecoder.Identify.Tests;

/// <summary>Swept (FMCW) and pulsed radars and sounders: told apart from data signals as their own class.</summary>
public sealed class RadarTests(ITestOutputHelper output)
{
    public static TheoryData<string, Modulation, string> Radars => new()
    {
        { "fmcw 10 kHz, 40 sweeps/s", Modulation.RadarSweep, "oth-fmcw" },
        { "fmcw 4 kHz, 25 sweeps/s", Modulation.RadarSweep, "oth-fmcw" },
        { "fmop 14 kHz, 40 pulses/s", Modulation.RadarPulse, "kontayner" },
        { "coded pulses 30 kHz, 200/s", Modulation.RadarPulse, "digisonde" },
    };

    [Theory]
    [MemberData(nameof(Radars))]
    public void RadarIsItsOwnClassAndTheRightSignatureLeads(string name, Modulation form, string expected)
    {
        var (iq, rate, half) = Signal(name);
        var f = FeatureExtractor.Measure(iq, rate, 0, half);

        var evidence = Classifier.ModulationEvidence(f);
        var ranked = Classifier.Rank(f, SignatureDatabase.Bundled, [], new HashSet<string>());
        output.WriteLine($"{name}: " + string.Join(" ", evidence.OrderByDescending(e => e.Value).Take(3).Select(e => $"{e.Key}={e.Value:0.00}"))
            + " | " + string.Join(", ", ranked.Take(3).Select(c => $"{c.Signature.Id} {c.Match:0.00}")));

        Assert.Equal(form, evidence.MaxBy(e => e.Value).Key);
        Assert.True(evidence[form] > 0.8);
        Assert.True(evidence[form == Modulation.RadarSweep ? Modulation.RadarPulse : Modulation.RadarSweep] < 0.1);
        Assert.Equal(expected, ranked[0].Signature.Id);
    }

    [Fact]
    public void PowerLineBuzzIsNoiseNotRadar()
    {
        // Wideband impulses 100 times a second, each with a new random waveform: periodic in
        // power only, not in the signal itself.
        const double rate = 48000;
        var random = new Random(11);
        var n = (int)(3 * rate);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            var inPulse = i % 480 < 12;
            iq[2 * i] = (float)((inPulse ? Gaussian(random) * 3 : 0) + (Gaussian(random) * 0.1));
            iq[(2 * i) + 1] = (float)((inPulse ? Gaussian(random) * 3 : 0) + (Gaussian(random) * 0.1));
        }

        var f = FeatureExtractor.Measure(iq, rate, 0, 9000);
        var evidence = Classifier.ModulationEvidence(f);
        output.WriteLine(string.Join(" ", evidence.OrderByDescending(e => e.Value).Take(3).Select(e => $"{e.Key}={e.Value:0.00}")));

        Assert.True(Math.Max(evidence[Modulation.RadarSweep], evidence[Modulation.RadarPulse]) < 0.2, "buzz read as radar");
    }

    [Fact]
    public void A2400BaudModemIsNotRadar()
    {
        var f = FeatureExtractor.Measure(SymbolRateTests.Psk8(0.35, 15, 3, seed: 12), SymbolRateTests.Rate, 0, 1600);

        Assert.True(Classifier.ModulationEvidence(f) is var e && Math.Max(e[Modulation.RadarSweep], e[Modulation.RadarPulse]) < 0.05);
    }

    private static (float[] Iq, double Rate, double HalfWidth) Signal(string name) => name switch
    {
        "fmcw 10 kHz, 40 sweeps/s" => (Fmcw(48000, 10000, 40, 3, 15, 1), 48000, 7000),
        "fmcw 4 kHz, 25 sweeps/s" => (Fmcw(48000, 4000, 25, 3, 10, 2), 48000, 3000),
        "fmop 14 kHz, 40 pulses/s" => (PulsedChirp(48000, 14000, 40, 0.004, 3, 15, 3), 48000, 9000),
        "coded pulses 30 kHz, 200/s" => (PulsedCode(96000, 30000, 200, 16, 3, 15, 4), 96000, 20000),
        _ => throw new ArgumentException(name),
    };

    /// <summary>A sawtooth sweep across <paramref name="widthHz"/>, <paramref name="sweepsPerSecond"/> times a second, centred on 0.</summary>
    internal static float[] Fmcw(double rate, double widthHz, double sweepsPerSecond, double seconds, double snrDb, int seed)
    {
        var random = new Random(seed);
        var n = (int)(seconds * rate);
        var period = rate / sweepsPerSecond;
        var noise = Noise(rate, widthHz, snrDb);
        var iq = new float[2 * n];
        var phase = 0.0;
        for (var i = 0; i < n; i++)
        {
            var frequency = ((i % period / period) - 0.5) * widthHz;
            phase += 2 * Math.PI * frequency / rate;
            iq[2 * i] = (float)(Math.Cos(phase) + (Gaussian(random) * noise));
            iq[(2 * i) + 1] = (float)(Math.Sin(phase) + (Gaussian(random) * noise));
        }

        return iq;
    }

    /// <summary>Chirped pulses (FMOP): each pulse sweeps <paramref name="widthHz"/> in <paramref name="pulseSeconds"/>.</summary>
    internal static float[] PulsedChirp(double rate, double widthHz, double pulsesPerSecond, double pulseSeconds, double seconds, double snrDb, int seed)
    {
        var random = new Random(seed);
        var n = (int)(seconds * rate);
        var period = rate / pulsesPerSecond;
        var length = pulseSeconds * rate;
        var noise = Noise(rate, widthHz, snrDb);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            var t = i % period;
            double re = 0, im = 0;
            if (t < length)
            {
                // Linear chirp from −w/2 to +w/2: phase = 2π(−w/2·τ + w/(2T)·τ²).
                var tau = t / rate;
                var phase = 2 * Math.PI * ((-widthHz / 2 * tau) + (widthHz / (2 * pulseSeconds) * tau * tau));
                re = Math.Cos(phase);
                im = Math.Sin(phase);
            }

            iq[2 * i] = (float)(re + (Gaussian(random) * noise));
            iq[(2 * i) + 1] = (float)(im + (Gaussian(random) * noise));
        }

        return iq;
    }

    /// <summary>Phase-coded pulses: <paramref name="chips"/> random BPSK chips of 1/<paramref name="widthHz"/> s each.</summary>
    internal static float[] PulsedCode(double rate, double widthHz, double pulsesPerSecond, int chips, double seconds, double snrDb, int seed)
    {
        var random = new Random(seed);
        var code = Enumerable.Range(0, chips).Select(_ => random.Next(2) == 0 ? 1.0 : -1.0).ToArray();
        var n = (int)(seconds * rate);
        var period = rate / pulsesPerSecond;
        var chip = rate / widthHz;
        var noise = Noise(rate, widthHz, snrDb);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            var c = (int)(i % period / chip);
            var re = c < chips ? code[c] : 0;
            iq[2 * i] = (float)(re + (Gaussian(random) * noise));
            iq[(2 * i) + 1] = (float)(Gaussian(random) * noise);
        }

        return iq;
    }

    private static double Noise(double rate, double widthHz, double snrDb) => Math.Sqrt(rate / widthHz * Math.Pow(10, -snrDb / 10) / 2);

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}
