namespace FlexDecoder.Dsp.Tests;

public sealed class BurstDetectorTests
{
    private const double Rate = 12_000;

    /// <summary>Complex Gaussian noise with the given total power, plus PSK bursts at (start s, length s, SNR dB).</summary>
    private static float[] Signal(double seconds, double noisePower, params (double Start, double Length, double SnrDb)[] bursts)
    {
        var random = new Random(1234);
        var pairs = (int)(seconds * Rate);
        var iq = new float[pairs * 2];
        var sigma = Math.Sqrt(noisePower / 2);
        for (var i = 0; i < iq.Length; i++)
        {
            // Box-Muller.
            var u1 = 1.0 - random.NextDouble();
            var u2 = random.NextDouble();
            iq[i] = (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }

        const double symbolRate = 1800;
        foreach (var (start, length, snrDb) in bursts)
        {
            var amplitude = Math.Sqrt(noisePower * Math.Pow(10, snrDb / 10));
            var first = (int)(start * Rate);
            var count = (int)(length * Rate);
            double phase = 0;
            var lastSymbol = -1;
            for (var n = 0; n < count && first + n < pairs; n++)
            {
                var symbol = (int)(n * symbolRate / Rate);
                if (symbol != lastSymbol)
                {
                    phase = random.Next(8) * Math.PI / 4; // 8PSK
                    lastSymbol = symbol;
                }

                iq[2 * (first + n)] += (float)(amplitude * Math.Cos(phase));
                iq[(2 * (first + n)) + 1] += (float)(amplitude * Math.Sin(phase));
            }
        }

        return iq;
    }

    private static List<Burst> RunAll(BurstDetector detector, float[] iq, int blockPairs)
    {
        var bursts = new List<Burst>();
        for (var i = 0; i < iq.Length; i += blockPairs * 2)
        {
            bursts.AddRange(detector.Process(iq.AsSpan(i, Math.Min(blockPairs * 2, iq.Length - i))));
        }

        if (detector.Flush() is { } last)
        {
            bursts.Add(last);
        }

        return bursts;
    }

    [Fact]
    public void Finds_bursts_at_the_right_times()
    {
        var iq = Signal(8, 1e-4, (1.0, 1.8, 12), (4.0, 0.5, 6), (6.0, 1.0, 20));

        var bursts = RunAll(new BurstDetector(Rate), iq, 1000);

        Assert.Equal(3, bursts.Count);
        double[] starts = [1.0, 4.0, 6.0];
        double[] lengths = [1.8, 0.5, 1.0];
        for (var i = 0; i < 3; i++)
        {
            // Lead-in is 40 ms, windows are 10 ms.
            Assert.InRange(bursts[i].Start.TotalSeconds, starts[i] - 0.06, starts[i]);
            Assert.InRange(bursts[i].ActiveDuration.TotalSeconds, lengths[i] - 0.03, lengths[i] + 0.03);
            Assert.True(bursts[i].Start + bursts[i].Duration >= TimeSpan.FromSeconds(starts[i] + lengths[i]),
                "the burst's samples must cover the whole transmission");
        }

        Assert.InRange(bursts[0].MeanSnrDb, 10.5, 13.5);
        Assert.InRange(bursts[2].MeanSnrDb, 18.5, 21.5);
        Assert.InRange(bursts[0].NoiseDbfs, -41, -39);
    }

    [Fact]
    public void Burst_samples_are_the_input_samples()
    {
        var iq = Signal(4, 1e-4, (1.5, 1.0, 15));

        var burst = Assert.Single(RunAll(new BurstDetector(Rate), iq, 777));

        var offset = (int)burst.StartSample * 2;
        Assert.Equal(iq.AsSpan(offset, burst.Samples.Length).ToArray(), burst.Samples);
    }

    [Fact]
    public void Noise_alone_gives_no_bursts()
    {
        var iq = Signal(20, 1e-4);

        Assert.Empty(RunAll(new BurstDetector(Rate), iq, 4096));
    }

    [Fact]
    public void Short_clicks_are_ignored()
    {
        var iq = Signal(4, 1e-4, (1.0, 0.03, 25), (2.5, 0.08, 25));

        Assert.Empty(RunAll(new BurstDetector(Rate), iq, 4096));
    }

    [Fact]
    public void Result_does_not_depend_on_block_size()
    {
        var iq = Signal(6, 1e-4, (1.0, 1.2, 10), (3.5, 0.7, 8));

        var whole = RunAll(new BurstDetector(Rate), iq, iq.Length / 2);
        var small = RunAll(new BurstDetector(Rate), iq, 37);

        Assert.Equal(whole.Count, small.Count);
        for (var i = 0; i < whole.Count; i++)
        {
            Assert.Equal(whole[i].StartSample, small[i].StartSample);
            Assert.Equal(whole[i].Samples, small[i].Samples);
            Assert.Equal(whole[i].MeanSnrDb, small[i].MeanSnrDb, 9);
        }
    }

    [Fact]
    public void A_short_fade_does_not_split_a_burst()
    {
        // 1 s burst with a 40 ms gap in the middle: shorter than the 60 ms hangover.
        var iq = Signal(4, 1e-4, (1.0, 0.48, 15), (1.52, 0.48, 15));

        var burst = Assert.Single(RunAll(new BurstDetector(Rate), iq, 4096));
        Assert.InRange(burst.ActiveDuration.TotalSeconds, 0.97, 1.03);
    }

    [Fact]
    public void Flush_returns_a_burst_still_in_progress()
    {
        var iq = Signal(3, 1e-4, (2.0, 5.0, 15));
        var detector = new BurstDetector(Rate);

        Assert.Empty(detector.Process(iq));
        var burst = detector.Flush();

        Assert.NotNull(burst);
        Assert.InRange(burst.ActiveDuration.TotalSeconds, 0.95, 1.0);
        Assert.Null(detector.Flush());
    }

    [Fact]
    public void A_steady_carrier_is_cut_into_bounded_bursts()
    {
        var iq = Signal(14, 1e-4, (1.0, 13.0, 15));

        var bursts = RunAll(new BurstDetector(Rate), iq, 4096);

        Assert.NotEmpty(bursts);
        Assert.All(bursts, b => Assert.True(b.ActiveDuration <= TimeSpan.FromSeconds(5.01)));
    }

    [Fact]
    public void Rejects_half_an_iq_pair()
    {
        Assert.Throws<ArgumentException>(() => new BurstDetector(Rate).Process(new float[3]));
    }
}
