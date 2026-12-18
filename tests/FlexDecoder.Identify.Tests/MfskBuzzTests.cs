using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// A slow MFSK signal many times wider than its symbol rate, heard under power-line buzz, as on
/// 7106 kHz on 2026-12-11: 13 tones 46.875 Hz apart at 23.4375 Bd, a 32-symbol frame repeated every
/// 3.25 s. The frequency was smoothed over a bandwidth-set 0.4 ms, so the frequency changes were
/// mostly noise and their strongest line was the buzz's 120 Hz; the levels, smoothed for 120 Bd
/// and binned 11 Hz wide, merged into 4 or 5 at 100–180 Hz.
/// </summary>
public sealed class MfskBuzzTests
{
    private const double Rate = 12_000;
    private const double Centre = 7_104_000;
    private const double SignalHz = 7_106_465;
    private const int Tones = 13;
    private const double Spacing = 46.875;
    private const double Baud = 23.4375;

    [Theory]
    [InlineData(12, 0, 1)]
    [InlineData(12, 0, 2)]
    [InlineData(8, 6, 3)]
    [InlineData(12, 15, 1)]
    [InlineData(8, 15, 2)]
    [InlineData(6, 15, 3)]
    public void A_wide_slow_MFSK_signal_shows_its_symbol_rate_and_tones(double snrDb, double buzz, int seed)
    {
        var capture = Capture(snrDb, buzz, seed);
        var f = SignalIdentifier.Measure(capture, SignalHz - 330, SignalHz + 330);

        var line = Assert.IsType<SpectralLine>(f.FrequencyRate);
        Assert.True(line.Clear, $"line {line.Value:0.00} Hz, {line.StrengthDb:0.0} dB");
        Assert.InRange(line.Value, Baud - 0.5, Baud + 0.5);
        Assert.InRange(f.FrequencyLevels, Tones - 1, Tones + 1);
        Assert.InRange(f.LevelSpacingHz ?? 0, Spacing - 2, Spacing + 2);
    }

    [Theory]
    [InlineData(new[] { 0.0, 47, 94, 141, 188 }, 47)]
    [InlineData(new[] { 0.0, 46, 141, 187, 235, 282 }, 47)] // two levels missing between the 2nd and 3rd
    [InlineData(new[] { 0.0, 170 }, 170)]
    public void The_level_spacing_is_the_ladder_the_levels_sit_on(double[] positions, double spacing)
    {
        Assert.InRange(FeatureExtractor.Ladder(positions).Spacing ?? 0, spacing - 1, spacing + 1);
    }

    /// <summary>
    /// The 32-symbol frame every 3.25 s over 20 s, noise at <paramref name="snrDb"/> in 3 kHz and,
    /// unless <paramref name="buzz"/> is 0, 120 times a second a 0.5 ms burst of noise that many
    /// times stronger (at 15 the buzz stands about 24 dB in the noise's power, as it did on the air).
    /// </summary>
    private static SignalCapture Capture(double snrDb, double buzz, int seed)
    {
        var random = new Random(seed);
        var frame = Enumerable.Range(0, 32).Select(_ => random.Next(Tones)).ToArray();
        var n = (int)(20 * Rate);
        var iq = new float[2 * n];
        var perSymbol = Rate / Baud;
        var noiseSd = Math.Sqrt(Rate / 3000 / Math.Pow(10, snrDb / 10) / 2);
        double phase = 0;
        for (var i = 0; i < n; i++)
        {
            var t = i / Rate;
            var inCycle = t % 3.25;
            var symbol = (int)(inCycle * Rate / perSymbol);
            double re = 0, im = 0;
            if (symbol < frame.Length && t > 0.5)
            {
                var hz = SignalHz - Centre + ((frame[symbol] - ((Tones - 1) / 2.0)) * Spacing);
                phase += 2 * Math.PI * hz / Rate;
                re = Math.Cos(phase);
                im = Math.Sin(phase);
            }

            var sd = noiseSd * (buzz > 0 && i % (int)(Rate / 120) < 6 ? buzz : 1);
            iq[2 * i] = (float)(re + (sd * Gaussian(random)));
            iq[(2 * i) + 1] = (float)(im + (sd * Gaussian(random)));
        }

        return new SignalCapture(iq, Rate, Centre, new DateTimeOffset(2026, 12, 11, 13, 43, 29, TimeSpan.Zero), "synthetic");
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}
