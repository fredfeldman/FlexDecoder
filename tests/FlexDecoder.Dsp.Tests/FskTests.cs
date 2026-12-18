using FlexDecoder.Dsp;

namespace FlexDecoder.Dsp.Tests;

public sealed class FskTests
{
    private static bool[] RandomBits(int count, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => random.Next(2) == 1)];
    }

    private static float[] AddNoise(float[] iq, double snrDb, double sampleRate, int seed)
    {
        var signal = HfChannelSimulator.MeanPower(iq);
        return HfChannelSimulator.Apply(iq, sampleRate, HfChannelProfile.Awgn, signal, snrDb, 0, 0, 0, new Random(seed));
    }

    /// <summary>Symbols out against bits in, aligned by the best of a few offsets; returns the error count.</summary>
    private static int Errors(bool[] sent, List<FskSymbol> got)
    {
        var best = int.MaxValue;
        for (var shift = -3; shift <= 3; shift++)
        {
            var errors = 0;
            var compared = 0;
            for (var i = 10; i < sent.Length - 10; i++)
            {
                var j = i + shift;
                if (j >= 0 && j < got.Count)
                {
                    compared++;
                    errors += got[j].Mark == sent[i] ? 0 : 1;
                }
            }

            if (compared > sent.Length / 2)
            {
                best = Math.Min(best, errors);
            }
        }

        return best;
    }

    [Theory]
    [InlineData(100, 170, 2000, 0)]
    [InlineData(50, 450, 4000, 60)]
    [InlineData(45.45, 170, 4000, -40)]
    [InlineData(300, 200, 4000, 0)]
    public void Clean_fsk_comes_back_bit_for_bit(double baud, double shift, double rate, double centre)
    {
        var bits = RandomBits(600, 3);
        var iq = FskModulator.Modulate(bits, rate, baud, shift, centre);
        var soft = new List<float>();
        new FskDemodulator(rate, baud, shift, centre).Process(iq, soft);
        var symbols = new List<FskSymbol>();
        new FskSymbolSync(rate / baud).Process(soft, symbols);

        Assert.Equal(0, Errors(bits, symbols));
    }

    [Fact]
    public void Timing_locks_from_any_starting_phase_and_survives_noise()
    {
        var bits = RandomBits(2000, 4);
        var lead = FskModulator.Modulate([true], 2000, 100 / 0.37, 170); // a fraction of a symbol first
        var iq = lead.Concat(FskModulator.Modulate(bits, 2000, 100, 170)).ToArray();
        var soft = new List<float>();
        new FskDemodulator(2000, 100, 170).Process(AddNoise(iq, 6, 2000, 5), soft);
        var symbols = new List<FskSymbol>();
        new FskSymbolSync(20).Process(soft, symbols);

        // 6 dB in 3 kHz is about 21 dB in a 100 Hz symbol: well under one error per thousand.
        Assert.True(Errors(bits, symbols) <= 2, $"{Errors(bits, symbols)} errors");
    }

    [Fact]
    public void Clock_off_by_a_few_hundred_ppm_is_tracked()
    {
        var bits = RandomBits(3000, 6);
        var iq = FskModulator.Modulate(bits, 2000, 100.05, 170);
        var soft = new List<float>();
        new FskDemodulator(2000, 100, 170).Process(iq, soft);
        var symbols = new List<FskSymbol>();
        new FskSymbolSync(20).Process(soft, symbols);

        Assert.True(Errors(bits[..2900], symbols) <= 3);
    }

    [Theory]
    [InlineData(170, 35)]
    [InlineData(450, -80)]
    [InlineData(850, 20)]
    public void Estimator_finds_the_centre_and_the_shift(double shift, double centre)
    {
        var iq = AddNoise(FskModulator.Modulate(RandomBits(400, 7), 4000, 50, shift, centre), 10, 4000, 8);
        var estimator = new FskToneEstimator(4000);
        estimator.Add(iq);

        var tones = estimator.Estimate([85, 170, 200, 425, 450, 850], 200);

        Assert.NotNull(tones);
        Assert.Equal(shift, tones.ShiftHz);
        Assert.InRange(tones.CentreHz, centre - 6, centre + 6);
        Assert.True(tones.WeakerToneDb > 10);
    }

    [Fact]
    public void Estimator_on_noise_alone_finds_nothing_strong()
    {
        var noise = AddNoise(new float[8000 * 2], -100, 4000, 9);
        var estimator = new FskToneEstimator(4000);
        estimator.Add(noise);

        var tones = estimator.Estimate([170, 450, 850], 200);

        Assert.NotNull(tones);
        Assert.True(tones.WeakerToneDb < 8, $"{tones.WeakerToneDb:0.0} dB");
    }
}
