using FlexDecoder.Dsp;
using FlexDecoder.Modes.Psk;

namespace FlexDecoder.Modes.Psk.Tests;

public sealed class ChannelTests
{
    private const double Rate = 8000;

    internal const string Text =
        "cq cq cq de alpha bravo charlie the weather here is sunny and warm my rig is a homebrew transceiver running fifty watts into a dipole " +
        "name is fred and qth is a small town near the coast how copy over\n";

    /// <summary>Weak signals in white noise: about 9 dB in the symbol bandwidth is the limit (SNR here in 3 kHz).</summary>
    [Theory]
    [InlineData(31.25, -6)]
    [InlineData(62.5, -3)]
    [InlineData(125, 0)]
    public void Weak_signals_in_noise_are_copied(double baud, double snrDb3k) =>
        Assert.InRange(Words(baud, HfChannelProfile.Awgn, snrDb3k, 0, 0, 1), 0.9, 1);

    [Theory]
    [InlineData(31.25, 0, 0.85)]
    [InlineData(31.25, 5, 0.9)]
    [InlineData(62.5, 3, 0.9)]
    [InlineData(125, 6, 0.9)]
    public void Moderate_fading_is_mostly_copied(double baud, double snrDb3k, double words) =>
        Assert.InRange(Words(baud, HfChannelProfile.Moderate, snrDb3k, 0, 0, 2), words, 1);

    [Theory]
    [InlineData(300, 0)]
    [InlineData(-300, 0)]
    [InlineData(0, 10)]
    [InlineData(0, -10)]
    public void Sound_card_clock_error_and_transmitter_drift_are_followed(double ppm, double hzPerMinute) =>
        Assert.InRange(Words(31.25, HfChannelProfile.Awgn, 0, ppm, hzPerMinute, 3), 0.95, 1);

    /// <summary>
    /// Fraction of the text's words found in what the browser decoded from one signal at
    /// 300 Hz in the passband.
    /// </summary>
    /// <param name="snrDb3k">SNR in 3 kHz.</param>
    /// <param name="clockPpm">Sample clock error of the receiver.</param>
    /// <param name="driftHzPerMinute">Transmitter frequency drift.</param>
    internal static double Words(double baud, HfChannelProfile profile, double snrDb3k, double clockPpm, double driftHzPerMinute, int seed, bool qpsk = false, bool inverted = false, Action<PskLine>? log = null, Action<PskBrowser>? watch = null)
    {
        var random = new Random(seed);
        var signal = PskEncoder.Encode(Text, baud, Rate, 0, random.NextDouble() * 6, qpsk);
        if (inverted)
        {
            for (var i = 1; i < signal.Length; i += 2)
            {
                signal[i] = -signal[i];
            }
        }
        if (driftHzPerMinute != 0)
        {
            double phase = 0;
            for (var i = 0; i < signal.Length / 2; i++)
            {
                phase += 2 * Math.PI * (driftHzPerMinute / 60 * i / Rate) / Rate;
                var (sin, cos) = Math.SinCos(phase);
                var re = signal[2 * i];
                var im = signal[(2 * i) + 1];
                signal[2 * i] = (float)((re * cos) - (im * sin));
                signal[(2 * i) + 1] = (float)((re * sin) + (im * cos));
            }
        }

        if (clockPpm != 0)
        {
            signal = HfChannelSimulator.ClockOffset(signal, clockPpm);
        }

        var iq = HfChannelSimulator.Apply(signal, Rate, profile, HfChannelSimulator.MeanPower(signal), snrDb3k, 300,
            (int)(Rate * 0.5), (int)(Rate * 2), random);
        var lines = BrowserTests.Run(iq, watch: watch);
        lines.ForEach(l => log?.Invoke(l));
        var decoded = string.Join(" ", lines.Select(l => l.Text)).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var words = Text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var found = 0;
        foreach (var word in words)
        {
            if (decoded.Remove(word))
            {
                found++;
            }
        }

        return found / (double)words.Length;
    }
}
