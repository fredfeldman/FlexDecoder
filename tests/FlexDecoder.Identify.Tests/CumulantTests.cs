using FlexDecoder.Core.Decoding;
using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>The fourth-order cumulant C42/C21², measured with the noise removed.</summary>
public sealed class CumulantTests
{
    private const double Rate = 8000;
    private const int Samples = 4 * (int)Rate;

    /// <summary>Signal of unit power plus complex Gaussian noise of the given power.</summary>
    private static double? Measure(Func<int, (double Re, double Im)> signal, double noise, int seed = 1, double bandwidth = 500)
    {
        var random = new Random(seed);
        var y = new float[2 * Samples];
        for (var i = 0; i < Samples; i++)
        {
            var (re, im) = signal(i);
            y[2 * i] = (float)(re + (Gaussian(random) * Math.Sqrt(noise / 2)));
            y[(2 * i) + 1] = (float)(im + (Gaussian(random) * Math.Sqrt(noise / 2)));
        }

        var frame = (int)(0.01 * Rate);
        var on = Enumerable.Repeat(true, (Samples / frame) + 1).ToArray();
        return FeatureExtractor.Cumulant42(y, Samples, Rate, on, frame, bandwidth, noise);
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.3)] // 5 dB: the noise is removed, not counted as envelope variation
    public void A_constant_envelope_reads_minus_one(double noise)
    {
        // FSK-like: a tone hopping between two frequencies, never changing amplitude.
        var phase = 0.0;
        var c42 = Measure(i =>
        {
            phase += 2 * Math.PI * ((i / 80 % 2 == 0) ? 200 : -200) / Rate;
            return (Math.Cos(phase), Math.Sin(phase));
        }, noise);
        Assert.NotNull(c42);
        Assert.InRange(c42.Value, -1.15, -0.85);
    }

    [Fact]
    public void Unfiltered_bpsk_reads_minus_two()
    {
        var random = new Random(3);
        var symbol = 1.0;
        var c42 = Measure(i =>
        {
            if (i % 40 == 0)
            {
                symbol = random.Next(2) == 0 ? 1 : -1;
            }

            return (symbol, 0);
        }, 0.1);
        Assert.InRange(c42!.Value, -2.15, -1.8);
    }

    [Fact]
    public void A_gaussian_like_sum_of_many_tones_reads_near_zero()
    {
        // 40 tones of random phase, as OFDM: the sum is close to Gaussian.
        var random = new Random(5);
        var tones = Enumerable.Range(0, 40).Select(k => (Hz: -1000 + (50.0 * k), Phase: 2 * Math.PI * random.NextDouble())).ToArray();
        var scale = 1 / Math.Sqrt(tones.Length);
        var c42 = Measure(i =>
        {
            double re = 0, im = 0;
            foreach (var (hz, phase) in tones)
            {
                var p = (2 * Math.PI * hz * i / Rate) + phase;
                re += Math.Cos(p) * scale;
                im += Math.Sin(p) * scale;
            }

            return (re, im);
        }, 0.1, bandwidth: 2000);
        Assert.InRange(c42!.Value, -0.3, 0.3);
    }

    [Fact]
    public void Noise_alone_gives_no_value()
    {
        Assert.Null(Measure(_ => (0, 0), 1));
    }

    [Theory]
    [InlineData(-1.0, Modulation.Fsk, true)]
    [InlineData(-1.0, Modulation.Ofdm, false)]
    [InlineData(0.0, Modulation.Ofdm, true)]
    [InlineData(0.0, Modulation.Fsk, false)]
    [InlineData(0.05, Modulation.ParallelTone, true)]
    [InlineData(-0.6, Modulation.Psk, true)]
    [InlineData(3.0, Modulation.Analog, true)]
    [InlineData(0.7, Modulation.Analog, false)] // PACTOR-III's shaped tones are not speech
    [InlineData(0.7, Modulation.Noise, false)]
    [InlineData(0.0, Modulation.Noise, true)]
    [InlineData(5.0, Modulation.Noise, true)] // impulses
    public void Each_modulation_expects_its_own_range(double c42, Modulation modulation, bool inside)
    {
        var ranges = Classifier.Cumulant42Ranges(modulation)!;
        Assert.Equal(inside, ranges.Any(r => c42 >= r.Min && c42 <= r.Max));
    }
}
