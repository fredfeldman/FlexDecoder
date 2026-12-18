using FlexDecoder.Dsp;

namespace FlexDecoder.Dsp.Tests;

public sealed class SpectrumTests
{
    [Fact]
    public void Fft_matches_a_direct_dft()
    {
        const int size = 64;
        var random = new Random(5);
        var data = new float[size * 2];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (float)(random.NextDouble() - 0.5);
        }

        var expected = new double[size * 2];
        for (var k = 0; k < size; k++)
        {
            for (var n = 0; n < size; n++)
            {
                var a = -2 * Math.PI * k * n / size;
                expected[2 * k] += (data[2 * n] * Math.Cos(a)) - (data[(2 * n) + 1] * Math.Sin(a));
                expected[(2 * k) + 1] += (data[2 * n] * Math.Sin(a)) + (data[(2 * n) + 1] * Math.Cos(a));
            }
        }

        new Fft(size).Forward(data);

        for (var i = 0; i < data.Length; i++)
        {
            Assert.Equal(expected[i], data[i], 3);
        }
    }

    [Fact]
    public void Fft_rejects_sizes_that_are_not_powers_of_two() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Fft(100));

    [Fact]
    public void Complex_tone_shows_at_its_frequency_at_full_scale()
    {
        const double rate = 48_000;
        const double centre = 7_000_000;
        var analyzer = new SpectrumAnalyzer(1024, framesPerSecond: 10, averaging: 2);
        var iq = new float[48_000 * 2];
        for (var n = 0; n < 48_000; n++)
        {
            var phase = 2 * Math.PI * -6_000 * n / rate;
            iq[2 * n] = (float)Math.Cos(phase);
            iq[(2 * n) + 1] = (float)Math.Sin(phase);
        }

        var frames = analyzer.Process(iq, complex: true, rate, centre);

        Assert.InRange(frames.Count, 9, 11);
        var frame = frames[^1];
        Assert.Equal(1024, frame.PowerDb.Length);
        Assert.Equal(centre - 24_000, frame.LowHz);
        var peak = Array.IndexOf(frame.PowerDb, frame.PowerDb.Max());
        Assert.InRange(frame.FrequencyOf(peak), centre - 6_000 - frame.BinWidthHz, centre - 6_000 + frame.BinWidthHz);
        Assert.InRange(frame.PowerDb[peak], -2, 0.5);
    }

    [Fact]
    public void Real_audio_shows_dial_to_half_the_rate()
    {
        const double rate = 24_000;
        const double dial = 14_000_000;
        var analyzer = new SpectrumAnalyzer(2048, framesPerSecond: 5, averaging: 1);
        var audio = new float[24_000];
        for (var n = 0; n < audio.Length; n++)
        {
            audio[n] = (float)Math.Cos(2 * Math.PI * 1_500 * n / rate);
        }

        var frame = analyzer.Process(audio, complex: false, rate, dial)[^1];

        Assert.Equal(1024, frame.PowerDb.Length);
        Assert.Equal(dial, frame.LowHz);
        Assert.Equal(dial + 12_000, frame.HighHz);
        var peak = Array.IndexOf(frame.PowerDb, frame.PowerDb.Max());
        Assert.InRange(frame.FrequencyOf(peak), dial + 1_500 - frame.BinWidthHz, dial + 1_500 + frame.BinWidthHz);
        Assert.InRange(frame.PowerDb[peak], -2, 0.5);
    }

    [Fact]
    public void Retuning_starts_a_new_frame_at_the_new_frequency()
    {
        var analyzer = new SpectrumAnalyzer(256, framesPerSecond: 100, averaging: 1);
        var iq = new float[2_000];

        Assert.NotEmpty(analyzer.Process(iq, true, 24_000, 1_000_000));
        var frame = analyzer.Process(iq, true, 24_000, 2_000_000)[0];

        Assert.Equal(2_000_000 - 12_000, frame.LowHz);
    }
}
