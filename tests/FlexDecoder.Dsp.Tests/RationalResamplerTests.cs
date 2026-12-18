namespace FlexDecoder.Dsp.Tests;

public sealed class RationalResamplerTests
{
    private static float[] Tone(double hz, double rate, int pairs, double amplitude = 0.5)
    {
        var s = new float[pairs * 2];
        for (var n = 0; n < pairs; n++)
        {
            var ph = 2 * Math.PI * hz * n / rate;
            s[2 * n] = (float)(amplitude * Math.Cos(ph));
            s[(2 * n) + 1] = (float)(amplitude * Math.Sin(ph));
        }

        return s;
    }

    /// <summary>Amplitude and frequency of the strongest component, by correlating at <paramref name="hz"/>.</summary>
    private static double AmplitudeAt(ReadOnlySpan<float> iq, double hz, double rate, int skipPairs)
    {
        double re = 0, im = 0;
        var count = 0;
        for (var n = skipPairs; n < iq.Length / 2; n++)
        {
            var ph = -2 * Math.PI * hz * n / rate;
            re += (iq[2 * n] * Math.Cos(ph)) - (iq[(2 * n) + 1] * Math.Sin(ph));
            im += (iq[2 * n] * Math.Sin(ph)) + (iq[(2 * n) + 1] * Math.Cos(ph));
            count++;
        }

        return Math.Sqrt((re * re) + (im * im)) / count;
    }

    [Fact]
    public void Twelve_khz_to_7200_gives_four_samples_per_hfdl_symbol()
    {
        var r = new RationalResampler(3, 5, 12_000, 1_500);

        Assert.Equal(7_200, r.OutputRate);
        Assert.Equal(4, r.OutputRate / 1_800);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(700)]
    [InlineData(-1_200)]
    public void Passband_tone_keeps_frequency_and_level(double hz)
    {
        var r = new RationalResampler(3, 5, 12_000, 1_500);
        var output = r.Process(Tone(hz, 12_000, 12_000));

        Assert.Equal(7_200, output.Length / 2);
        Assert.InRange(AmplitudeAt(output, hz, 7_200, 200), 0.49, 0.51);
    }

    [Fact]
    public void Tone_that_would_alias_is_removed()
    {
        // 5 kHz is fine at 12 kHz but would fold to -2.2 kHz at 7.2 kHz.
        var r = new RationalResampler(3, 5, 12_000, 1_500);
        var output = r.Process(Tone(5_000, 12_000, 12_000));

        Assert.True(AmplitudeAt(output, -2_200, 7_200, 200) < 0.5 * 1e-4, "alias should be at least 80 dB down");
    }

    [Fact]
    public void Output_does_not_depend_on_block_size()
    {
        var input = Tone(900, 12_000, 6_000);
        var whole = new RationalResampler(3, 5, 12_000, 1_500).Process(input);

        var split = new RationalResampler(3, 5, 12_000, 1_500);
        var pieces = new List<float>();
        var offset = 0;
        foreach (var pairs in new[] { 1, 2, 7, 333, 1000, 4657 })
        {
            pieces.AddRange(split.Process(input.AsSpan(offset, pairs * 2)));
            offset += pairs * 2;
        }

        Assert.Equal(input.Length, offset);
        Assert.Equal(whole, pieces);
    }
}
