using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>The PSK symbol rate the feature extractor finds on root-raised-cosine modems.</summary>
public sealed class SymbolRateTests
{
    internal const double Rate = 8000;

    /// <summary>
    /// 8PSK (2000 baud at the default 4 samples a symbol), root-raised-cosine with the given
    /// roll-off, unit power while on, plus complex Gaussian noise at the given SNR in the
    /// signal's bandwidth (noise across the whole span). <paramref name="on"/> keys the signal
    /// by sample index; the noise is always there.
    /// </summary>
    internal static float[] Psk8(double rollOff, double snrDb, double seconds, int seed, int sps = 4, Func<int, bool>? on = null)
    {
        var random = new Random(seed);
        var symbols = (int)(seconds * Rate / sps);
        var taps = RootRaisedCosine(rollOff, sps, 8);
        var n = symbols * sps;
        var re = new double[n];
        var im = new double[n];
        for (var s = 0; s < symbols; s++)
        {
            var phase = 2 * Math.PI * random.Next(8) / 8;
            for (var t = 0; t < taps.Length; t++)
            {
                var i = (s * sps) + t - (taps.Length / 2);
                if (i >= 0 && i < n)
                {
                    re[i] += Math.Cos(phase) * taps[t];
                    im[i] += Math.Sin(phase) * taps[t];
                }
            }
        }

        var power = 0.0;
        for (var i = 0; i < n; i++)
        {
            power += (re[i] * re[i]) + (im[i] * im[i]);
        }

        var scale = 1 / Math.Sqrt(power / n);
        var bandwidth = (Rate / sps) * (1 + rollOff);
        var noise = Rate / bandwidth * Math.Pow(10, -snrDb / 10);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            var gain = on is null || on(i) ? scale : 0;
            iq[2 * i] = (float)((re[i] * gain) + (Gaussian(random) * Math.Sqrt(noise / 2)));
            iq[(2 * i) + 1] = (float)((im[i] * gain) + (Gaussian(random) * Math.Sqrt(noise / 2)));
        }

        return iq;
    }

    private static double[] RootRaisedCosine(double beta, int sps, int span)
    {
        var taps = new double[(2 * span * sps) + 1];
        for (var k = 0; k < taps.Length; k++)
        {
            var x = (k - (span * sps)) / (double)sps;
            if (Math.Abs(x) < 1e-9)
            {
                taps[k] = 1 - beta + (4 * beta / Math.PI);
            }
            else if (Math.Abs(Math.Abs(4 * beta * x) - 1) < 1e-9)
            {
                taps[k] = beta / Math.Sqrt(2) * (((1 + (2 / Math.PI)) * Math.Sin(Math.PI / (4 * beta)))
                    + ((1 - (2 / Math.PI)) * Math.Cos(Math.PI / (4 * beta))));
            }
            else
            {
                taps[k] = (Math.Sin(Math.PI * x * (1 - beta)) + (4 * beta * x * Math.Cos(Math.PI * x * (1 + beta))))
                    / (Math.PI * x * (1 - Math.Pow(4 * beta * x, 2)));
            }
        }

        return taps;
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    [Theory]
    [InlineData(0.35, 3.0, 1)] // at 3 dB the signal once read as on a third of the time, chopped up
    [InlineData(0.2, 3.0, 2)]
    [InlineData(0.1, 3.0, 3)]
    [InlineData(0.1, 3.0, 4)]
    [InlineData(0.35, 4.0, 11)]
    [InlineData(0.2, 4.0, 11)]
    [InlineData(0.1, 10.0, 5)]
    // The envelope barely varies: before the |Δx|² line these failed.
    [InlineData(0.1, 4.0, 11)]
    [InlineData(0.1, 4.0, 12)]
    [InlineData(0.1, 4.0, 13)]
    [InlineData(0.1, 4.0, 14)]
    [InlineData(0.1, 6.0, 11)]
    [InlineData(0.1, 6.0, 12)]
    [InlineData(0.1, 6.0, 14)]
    [InlineData(0.1, 8.0, 11)]
    public void The_symbol_rate_of_weak_wide_psk_is_found(double rollOff, double snrDb, int seed)
    {
        var f = FeatureExtractor.Measure(Psk8(rollOff, snrDb, 6, seed), Rate, 0, 1300);
        Assert.NotNull(f.EnvelopeRate);
        var seen = $"line {f.EnvelopeRate.Value:0} Hz at {f.EnvelopeRate.StrengthDb:0.0} dB, duty {f.DutyCycle:0.00}";
        Assert.True(f.EnvelopeRate.Clear, seen);
        Assert.True(f.EnvelopeRate.Value is >= 1980 and <= 2020, seen);
    }
}
