using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>The repeat periods (autocorrelation peaks) the feature extractor lists.</summary>
public sealed class RepeatPeriodTests
{
    private const double Rate = 8000;

    [Fact]
    public void MultiplesOfAListedPeriodAreDroppedUnlessClearlyStronger()
    {
        var candidates = new[]
        {
            new RepeatPeriod(25, 0.20), new RepeatPeriod(50, 0.19), new RepeatPeriod(75, 0.18),
            new RepeatPeriod(40, 0.15), new RepeatPeriod(80, 0.14),
            new RepeatPeriod(200, 0.30), // common multiple, but stronger than both: a header
        };

        var periods = FeatureExtractor.DistinctPeriods(candidates, 0.5).Select(p => p.Ms).ToList();

        Assert.Equal([200, 25, 40], periods);
    }

    [Fact]
    public void AnEquallyStrongMultipleDoesNotDisplaceThePeriod()
    {
        // A strictly periodic signal correlates as well at 8 × its period as at the period.
        var periods = FeatureExtractor.DistinctPeriods([new RepeatPeriod(200, 0.951), new RepeatPeriod(25, 0.949)], 0.5);

        Assert.Equal(25, Assert.Single(periods).Ms);
    }

    [Fact]
    public void AClearlyStrongerMultipleIsAPeriodOfItsOwn()
    {
        // WEFAX in fading: its 500 ms line over a 20.8 ms pattern (24 times), 18 % stronger.
        var periods = FeatureExtractor.DistinctPeriods([new RepeatPeriod(20.8, 0.28), new RepeatPeriod(500, 0.33)], 0.5).Select(p => p.Ms).ToList();

        Assert.Equal([500, 20.8], periods);
    }

    [Fact]
    public void NearbyPeaksMergeIntoTheStrongest()
    {
        var periods = FeatureExtractor.DistinctPeriods([new RepeatPeriod(25.3, 0.1), new RepeatPeriod(25, 0.2)], 0.5);

        Assert.Equal(25, Assert.Single(periods).Ms);
    }

    [Fact]
    public void WeakPeaksAreDroppedButTheStrongestStays()
    {
        var periods = FeatureExtractor.DistinctPeriods([new RepeatPeriod(30, 0.02), new RepeatPeriod(47, 0.01)], 0.5);

        Assert.Equal(30, Assert.Single(periods).Ms);
    }

    [Fact]
    public void FindsBothPeriodsOfTwoInterleavedStructures()
    {
        // Two PSK streams in the same band, one repeating every 25 ms and one every 40 ms.
        var iq = Repeating(seconds: 3, snrDb: 15, seed: 4, 25, 40);

        var f = FeatureExtractor.Measure(iq, Rate, 0, 1400);

        Assert.Contains(f.RepeatPeriods, p => Math.Abs(p.Ms - 25) <= 0.75);
        Assert.Contains(f.RepeatPeriods, p => Math.Abs(p.Ms - 40) <= 1.2);
        Assert.DoesNotContain(f.RepeatPeriods, p => Math.Abs(p.Ms - 50) <= 1.5);
        Assert.Equal(f.Repeat, f.RepeatPeriods[0].Ms);
    }

    [Fact]
    public void ASinglePeriodIsListedOnce()
    {
        var iq = Repeating(seconds: 3, snrDb: 15, seed: 5, 25);

        var f = FeatureExtractor.Measure(iq, Rate, 0, 1400);

        var listed = f.RepeatPeriods.Where(p => p.Strength >= FeatureExtractor.RepeatFloor).ToList();
        Assert.Contains(listed, p => Math.Abs(p.Ms - 25) <= 0.75);
        Assert.DoesNotContain(listed, p => Math.Abs(p.Ms - 50) <= 1.5 || Math.Abs(p.Ms - 75) <= 2.25);
    }

    [Fact]
    public void Cis1200IsRecognisedByItsFrame()
    {
        // BPSK 1200 Bd at 8 samples a symbol: 512-symbol frames, each led by the same 64 symbols.
        const double rate = 9600;
        const int sps = 8;
        var random = new Random(7);
        var sync = Enumerable.Range(0, 64).Select(_ => random.Next(2)).ToArray();
        var n = (int)(4 * rate);
        var iq = new float[2 * n];
        var bit = 0;
        for (var i = 0; i < n; i++)
        {
            if (i % sps == 0)
            {
                var s = i / sps % 512;
                bit = s < 64 ? sync[s] : random.Next(2);
            }

            iq[2 * i] = (float)((bit == 0 ? 1 : -1) + (Gaussian(random) * 0.2));
            iq[(2 * i) + 1] = (float)(Gaussian(random) * 0.2);
        }

        // Band-limit to about 2.4 kHz with a 4-sample moving average.
        var smooth = new float[2 * n];
        for (var i = 3; i < n; i++)
        {
            for (var k = 0; k < 4; k++)
            {
                smooth[2 * i] += iq[2 * (i - k)] / 4;
                smooth[(2 * i) + 1] += iq[(2 * (i - k)) + 1] / 4;
            }
        }

        var f = FeatureExtractor.Measure(smooth, rate, 0, 1500);

        Assert.Contains(f.RepeatPeriods, p => Math.Abs(p.Ms - 426.67) <= 13);
        var ranked = Classifier.Rank(f, SignatureDatabase.Bundled, [], new HashSet<string>());
        Assert.Equal("cis1200", ranked[0].Signature.Id);
    }

    [Fact]
    public void ASecondPeriodMustBeFoundAsItself()
    {
        var wale = SignatureDatabase.Bundled.Single(s => s.Id == "wale");
        var f = FeatureExtractor.Measure(Repeating(seconds: 1, snrDb: 15, seed: 8, 40), Rate, 0, 1400);

        double RepeatFit(params RepeatPeriod[] periods) =>
            Classifier.Rank(f with { Repeats = periods, Repeat = periods[0].Ms, RepeatStrength = periods[0].Strength },
                    [wale], [], new HashSet<string>())[0]
                .Checks.Single(c => c.Feature == "Repeating pattern").Fit;

        var both = RepeatFit(new RepeatPeriod(40, 0.2), new RepeatPeriod(13.33, 0.15));
        var firstOnly = RepeatFit(new RepeatPeriod(40, 0.2));
        var multipleOnly = RepeatFit(new RepeatPeriod(40, 0.2), new RepeatPeriod(26.67, 0.15));

        Assert.True(both > 0.95, $"both {both:0.00}");
        Assert.True(firstOnly < 0.7, $"first only {firstOnly:0.00}");
        Assert.True(multipleOnly < 0.7, $"multiple only {multipleOnly:0.00}");
    }

    /// <summary>
    /// The sum of QPSK streams at 2000 baud, each cycling through its own random symbols with
    /// the given period, smoothed by a 4-sample moving average, plus complex Gaussian noise.
    /// </summary>
    private static float[] Repeating(double seconds, double snrDb, int seed, params double[] periodsMs)
    {
        const int sps = 4;
        var random = new Random(seed);
        var n = (int)(seconds * Rate);
        var re = new double[n];
        var im = new double[n];
        foreach (var period in periodsMs)
        {
            var length = (int)Math.Round(period / 1000 * Rate / sps);
            var phases = Enumerable.Range(0, length).Select(_ => (Math.PI / 4) + (Math.PI / 2 * random.Next(4))).ToArray();
            for (var i = 0; i < n; i++)
            {
                var phase = phases[(i / sps) % length];
                re[i] += Math.Cos(phase);
                im[i] += Math.Sin(phase);
            }
        }

        var noise = Math.Pow(10, -snrDb / 10) * periodsMs.Length;
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            double sr = 0, si = 0;
            for (var k = 0; k < sps; k++)
            {
                var j = Math.Max(0, i - k);
                sr += re[j];
                si += im[j];
            }

            iq[2 * i] = (float)((sr / sps) + (Gaussian(random) * Math.Sqrt(noise / 2)));
            iq[(2 * i) + 1] = (float)((si / sps) + (Gaussian(random) * Math.Sqrt(noise / 2)));
        }

        return iq;
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}
