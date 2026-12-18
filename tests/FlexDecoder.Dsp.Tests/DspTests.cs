namespace FlexDecoder.Dsp.Tests;

public sealed class DspTests
{
    /// <summary>Complex tone at <paramref name="freqHz"/> as interleaved I/Q.</summary>
    private static float[] Tone(double freqHz, double rate, int pairs, double amplitude = 0.5)
    {
        var s = new float[pairs * 2];
        for (var n = 0; n < pairs; n++)
        {
            var ph = 2 * Math.PI * freqHz * n / rate;
            s[2 * n] = (float)(amplitude * Math.Cos(ph));
            s[(2 * n) + 1] = (float)(amplitude * Math.Sin(ph));
        }

        return s;
    }

    /// <summary>RMS magnitude of interleaved I/Q, skipping the first <paramref name="skipPairs"/> (filter start-up).</summary>
    private static double Rms(ReadOnlySpan<float> iq, int skipPairs = 0)
    {
        double sum = 0;
        var count = 0;
        for (var i = skipPairs * 2; i + 1 < iq.Length; i += 2)
        {
            sum += (iq[i] * iq[i]) + (iq[i + 1] * iq[i + 1]);
            count++;
        }

        return Math.Sqrt(sum / count);
    }

    private static double Db(double ratio) => 20 * Math.Log10(ratio);

    [Fact]
    public void Nco_moves_a_tone_to_dc()
    {
        const double rate = 48_000;
        var input = Tone(5_000, rate, 4800);
        var output = new float[input.Length];

        new Nco(5_000, rate).MixDown(input, output);

        // At DC the output is constant: I ≈ 0.5, Q ≈ 0 throughout.
        for (var i = 0; i < output.Length; i += 2)
        {
            Assert.InRange(output[i], 0.499f, 0.501f);
            Assert.InRange(output[i + 1], -0.001f, 0.001f);
        }
    }

    [Fact]
    public void Nco_is_continuous_across_blocks()
    {
        const double rate = 48_000;
        var input = Tone(1_234, rate, 10_000);
        var whole = new float[input.Length];
        new Nco(3_000, rate).MixDown(input, whole);

        var nco = new Nco(3_000, rate);
        var pieces = new float[input.Length];
        var offset = 0;
        foreach (var len in new[] { 1000, 2, 4998, 6000, 8000 })
        {
            nco.MixDown(input.AsSpan(offset, len), pieces.AsSpan(offset, len));
            offset += len;
        }

        Assert.Equal(whole.Length, offset);
        for (var i = 0; i < whole.Length; i++)
        {
            Assert.Equal(whole[i], pieces[i], 1e-4f);
        }
    }

    [Fact]
    public void Nco_rejects_half_an_iq_pair()
    {
        Assert.Throws<ArgumentException>(() => new Nco(1, 48_000).MixDown(new float[3], new float[3]));
    }

    [Fact]
    public void Lowpass_has_unity_dc_gain_and_is_symmetric()
    {
        var taps = FirDesign.LowPass(101, 0.1);

        Assert.Equal(1.0, taps.Sum(t => (double)t), 1e-5);
        for (var i = 0; i < taps.Length / 2; i++)
        {
            Assert.Equal(taps[i], taps[taps.Length - 1 - i], 1e-7f);
        }
    }

    [Fact]
    public void Decimator_passes_inband_and_rejects_stopband()
    {
        const double rate = 48_000;
        var taps = FirDesign.LowPass(FirDesign.TapsForTransition(1_500 / rate), 3_750 / rate);

        float[] Run(double f)
        {
            var dec = new ComplexFirDecimator(taps, 4);
            var input = Tone(f, rate, 48_000);
            var output = new float[dec.OutputCountFor(48_000) * 2];
            dec.Process(input, output);
            return output;
        }

        var skip = taps.Length / 4 + 1;
        Assert.InRange(Db(Rms(Run(1_000), skip) / 0.5), -0.1, 0.1);   // passband: ~0 dB
        Assert.True(Db(Rms(Run(9_000), skip) / 0.5) < -80);           // would alias: well rejected
    }

    [Fact]
    public void Decimator_is_independent_of_block_boundaries()
    {
        var taps = FirDesign.LowPass(63, 0.1);
        var input = Tone(700, 48_000, 5000);

        var whole = new float[5000];
        var w = new ComplexFirDecimator(taps, 4).Process(input, whole);

        var dec = new ComplexFirDecimator(taps, 4);
        var pieces = new float[5000];
        var written = 0;
        var offset = 0;
        foreach (var len in new[] { 2, 998, 3000, 6000 })
        {
            written += dec.Process(input.AsSpan(offset, len), pieces.AsSpan(written * 2));
            offset += len;
        }

        Assert.Equal(w, written);
        for (var i = 0; i < w * 2; i++)
        {
            Assert.Equal(whole[i], pieces[i], 1e-6f);
        }
    }

    [Theory]
    [InlineData(24_000, 2)]
    [InlineData(48_000, 4)]
    [InlineData(96_000, 8)]
    [InlineData(192_000, 16)]
    public void Extractor_picks_a_12_kHz_output_rate_for_each_DAX_IQ_rate(double inputRate, int expectedDecimation)
    {
        var x = new ChannelExtractor(inputRate, 8_900_000, 8_900_000);

        Assert.Equal(12_000, x.OutputRate);
        Assert.Equal(inputRate / expectedDecimation, x.OutputRate);
    }

    [Fact]
    public void Extractor_centres_the_HFDL_signal_and_rejects_neighbours()
    {
        const double rate = 192_000;
        const double center = 8_900_000;
        const double dial = 8_927_000; // channel 27 kHz above the stream centre
        var signalOffset = dial + ChannelExtractor.HfdlCarrierOffsetHz - center;

        double OutputDb(double toneOffsetFromSignal)
        {
            var x = new ChannelExtractor(rate, center, dial);
            var output = x.Process(Tone(signalOffset + toneOffsetFromSignal, rate, 192_000));
            return Db(Rms(output, x.TapCount / 16 + 1) / 0.5);
        }

        Assert.InRange(OutputDb(0), -0.1, 0.1);       // HFDL centre lands at DC, unchanged
        Assert.InRange(OutputDb(1_000), -0.5, 0.1);   // still inside the ±1.5 kHz passband
        Assert.True(OutputDb(10_000) < -80);          // the next HFDL channel over is gone
        Assert.True(OutputDb(-50_000) < -80);         // far signals are gone
    }

    [Fact]
    public void Extractor_rejects_channels_outside_the_stream()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChannelExtractor(48_000, 8_900_000, 8_930_000));
    }
}
