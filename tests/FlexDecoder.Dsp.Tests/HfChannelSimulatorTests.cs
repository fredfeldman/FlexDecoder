using FlexDecoder.Dsp;

namespace FlexDecoder.Dsp.Tests;

public class HfChannelSimulatorTests
{
    [Fact]
    public void Noise_power_matches_the_snr_in_3_khz()
    {
        // No signal; a signal power of 1 at 0 dB in 3 kHz means N0 = 1/3000, so N0·fs = 4 at 12 kHz.
        var silence = new float[2 * 120_000];
        var iq = HfChannelSimulator.Apply(silence, 12_000, HfChannelProfile.Awgn, signalPower: 1, snrDb: 0,
            offsetHz: 0, leadSamples: 0, tailSamples: 0, new Random(1));
        Assert.Equal(4.0, HfChannelSimulator.MeanPower(iq), 0.05);
    }

    [Theory]
    [InlineData("Good")]
    [InlineData("Poor")]
    [InlineData("Flat")]
    public void Fading_keeps_the_mean_power(string name)
    {
        var profile = HfChannelProfile.Parse(name);
        var tone = new float[2 * 12_000];
        for (var i = 0; i < tone.Length; i += 2)
        {
            tone[i] = 1;
        }

        var sum = 0.0;
        const int runs = 200;
        for (var seed = 0; seed < runs; seed++)
        {
            var iq = HfChannelSimulator.Apply(tone, 12_000, profile, 1, snrDb: 200, offsetHz: 0, 0, 0, new Random(seed));
            sum += HfChannelSimulator.MeanPower(iq);
        }

        // Rayleigh paths: individual runs fade, the average over many is the input power.
        Assert.Equal(1.0, sum / runs, 0.15);
    }

    [Fact]
    public void Awgn_with_no_noise_is_the_signal_shifted()
    {
        float[] signal = [1, 0, 0, 1, -1, 0];
        var iq = HfChannelSimulator.Apply(signal, 12_000, HfChannelProfile.Awgn, 1, snrDb: 300, offsetHz: 0, 2, 1, new Random(3));
        Assert.Equal(2 * 6, iq.Length);
        Assert.Equal(1.0, Math.Sqrt((iq[4] * iq[4]) + (iq[5] * iq[5])), 1e-6);
        Assert.Equal(0.0, iq[0], 1e-6);
    }
}
