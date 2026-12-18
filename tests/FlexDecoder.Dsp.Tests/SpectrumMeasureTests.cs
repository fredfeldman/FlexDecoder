using FlexDecoder.Dsp;

namespace FlexDecoder.Dsp.Tests;

public sealed class SpectrumMeasureTests
{
    private const double Rate = 48_000;
    private const double Centre = 7_000_000;

    [Fact]
    public void Blackman_harris_noise_bandwidth_is_about_two_bins()
    {
        var frame = Analyse(Noise(0.01, 8192, 1), 1024).First();
        Assert.InRange(frame.NoiseBandwidthBins, 1.95, 2.05);
    }

    [Fact]
    public void Band_power_of_a_tone_reads_the_tone_power()
    {
        // Amplitude 0.1: −20 dBFS, at +3 kHz, off a bin centre so the window's scalloping shows.
        var iq = Tone(0.1, 3_013.7, 48_000);
        Add(iq, Noise(1e-4, 48_000, 2));
        var frame = Analyse(iq, 4096).Last();

        var peak = SpectrumMeasure.PeakBin(frame, frame.LowHz, frame.HighHz);
        Assert.InRange(frame.FrequencyOf(peak), Centre + 3_000, Centre + 3_030);
        Assert.InRange(SpectrumMeasure.BandPowerDb(frame, Centre + 2_800, Centre + 3_200), -20.3, -19.7);

        var (low, high) = SpectrumMeasure.OccupiedBandwidth(frame, Centre + 2_000, Centre + 4_000);
        Assert.InRange(high - low, 1, 8 * frame.BinWidthHz);
        Assert.True(low < Centre + 3_013.7 && high > Centre + 3_013.7);
    }

    [Fact]
    public void Band_power_and_noise_density_of_white_noise_read_its_power()
    {
        // I and Q each of standard deviation 0.01: total power 2e-4, −37.0 dBFS over 48 kHz.
        var traces = new SpectrumTraces { AverageCount = 1000 };
        foreach (var f in Analyse(Noise(0.01, 480_000, 3), 2048))
        {
            traces.Add(f);
        }

        var frame = traces.Average!;
        var expected = 10 * Math.Log10(2e-4);
        Assert.InRange(SpectrumMeasure.BandPowerDb(frame, frame.LowHz, frame.HighHz), expected - 0.3, expected + 0.3);

        var density = SpectrumMeasure.DensityDbPerHz(frame, SpectrumMeasure.NoiseFloorDb(frame, frame.LowHz, frame.HighHz));
        Assert.InRange(density, expected - (10 * Math.Log10(Rate)) - 0.5, expected - (10 * Math.Log10(Rate)) + 0.5);
    }

    [Fact]
    public void Next_peak_steps_down_from_the_strongest_signal()
    {
        var iq = Tone(0.1, -8_000, 48_000);
        Add(iq, Tone(0.0316, 5_000, 48_000));
        Add(iq, Noise(1e-4, 48_000, 4));
        var frame = Analyse(iq, 4096).Last();

        var first = SpectrumMeasure.PeakBin(frame, frame.LowHz, frame.HighHz);
        Assert.InRange(frame.FrequencyOf(first) - Centre, -8_020, -7_980);
        Assert.InRange(frame.PowerDb[first], -21.0, -19.0);

        var second = SpectrumMeasure.NextPeakBin(frame, frame.LowHz, frame.HighHz, frame.PowerDb[first]);
        Assert.NotNull(second);
        Assert.InRange(frame.FrequencyOf(second.Value) - Centre, 4_980, 5_020);
        Assert.InRange(frame.PowerDb[second.Value], -31.0, -29.0);
    }

    [Fact]
    public void Next_peak_is_null_below_the_lowest_peak() =>
        Assert.Null(SpectrumMeasure.NextPeakBin(new SpectrumFrame([-50, -40, -50], 0, 3), 0, 3, -40));

    [Fact]
    public void Traces_hold_the_highest_lowest_and_mean_power()
    {
        var traces = new SpectrumTraces();
        traces.Add(new SpectrumFrame([0, -10], 0, 100));
        traces.Add(new SpectrumFrame([-10, -20], 0, 100));

        Assert.Equal([-10f, -20f], traces.Live!.PowerDb);
        Assert.Equal([0f, -10f], traces.MaxHold!.PowerDb);
        Assert.Equal([-10f, -20f], traces.MinHold!.PowerDb);
        Assert.Equal(10 * Math.Log10(0.55), traces.Average!.PowerDb[0], 3);
        Assert.Equal(2, traces.Frames);
    }

    [Fact]
    public void Traces_start_again_when_the_span_changes()
    {
        var traces = new SpectrumTraces();
        traces.Add(new SpectrumFrame([0, 0], 0, 100));
        traces.Add(new SpectrumFrame([-30, -30], 50, 150));

        Assert.Equal([-30f, -30f], traces.MaxHold!.PowerDb);
        Assert.Equal(1, traces.Frames);
    }

    private static List<SpectrumFrame> Analyse(float[] iq, int fftSize)
    {
        var analyzer = new SpectrumAnalyzer(fftSize, framesPerSecond: 10, averaging: 4);
        return [.. analyzer.Process(iq, complex: true, Rate, Centre)];
    }

    private static float[] Tone(double amplitude, double offsetHz, int samples)
    {
        var iq = new float[samples * 2];
        for (var n = 0; n < samples; n++)
        {
            var phase = 2 * Math.PI * offsetHz * n / Rate;
            iq[2 * n] = (float)(amplitude * Math.Cos(phase));
            iq[(2 * n) + 1] = (float)(amplitude * Math.Sin(phase));
        }

        return iq;
    }

    private static float[] Noise(double sigma, int samples, int seed)
    {
        var random = new Random(seed);
        var iq = new float[samples * 2];
        for (var i = 0; i < iq.Length; i++)
        {
            // Box–Muller.
            var u1 = 1.0 - random.NextDouble();
            var u2 = random.NextDouble();
            iq[i] = (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }

        return iq;
    }

    private static void Add(float[] into, float[] other)
    {
        for (var i = 0; i < into.Length; i++)
        {
            into[i] += other[i];
        }
    }
}
