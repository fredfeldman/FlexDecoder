using System.Numerics;
using FlexDecoder.Modes.Psk;

namespace FlexDecoder.Modes.Psk.Tests;

public sealed class BrowserTests
{
    private const double Rate = 8000;

    /// <summary>Signals as they sit in a 3 kHz USB passband (0 Hz = 1500 Hz audio).</summary>
    private static readonly (double Hz, double Baud, string Text)[] Signals =
    [
        (-1100, 31.25, "ALPHA station calling cq on twenty metres"),
        (-640, 31.25, "BRAVO here with a report of five nine nine"),
        (-560, 62.5, "CHARLIE testing the sixty three baud mode"),
        (150, 125, "DELTA sending fast text at one two five baud now"),
        (900, 31.25, "ECHO signing off and going qrt for tonight"),
    ];

    [Fact]
    public void Every_trace_in_the_passband_is_found_and_decoded_at_its_speed()
    {
        var lines = Run(Mix(Signals, snrDb3k: 10, seed: 1));
        Assert.True(lines.Count == Signals.Length, string.Join(" | ", lines));
        foreach (var (hz, baud, text) in Signals)
        {
            var line = Assert.Single(lines, l => Math.Abs(l.OffsetHz - hz) < 3);
            Assert.Equal(baud, line.Baud);
            Assert.Contains(text[..^4], line.Text);
        }

        // 10 dB in 3 kHz is 10 + 10·log(3000 / baud) in the symbol bandwidth; the clear ones (not
        // the PSK63 trace 80 Hz from a PSK31 one) should read about that.
        foreach (var hz in new[] { -1100.0, 150, 900 })
        {
            var line = lines.Single(l => Math.Abs(l.OffsetHz - hz) < 3);
            Assert.InRange(line.SnrDb, 10 + (10 * Math.Log10(3000 / line.Baud)) - 4, 10 + (10 * Math.Log10(3000 / line.Baud)) + 4);
        }
    }

    [Fact]
    public void Noise_alone_gives_no_lines()
    {
        var random = new Random(3);
        var iq = new float[2 * (int)(Rate * 20)];
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] = (float)DemodulatorTests.Gauss(random);
        }

        Assert.Empty(Run(iq));
    }

    [Fact]
    public void A_steady_carrier_gives_no_lines()
    {
        var iq = new float[2 * (int)(Rate * 20)];
        var random = new Random(4);
        for (var i = 0; i < iq.Length / 2; i++)
        {
            iq[2 * i] = (float)(Math.Cos(2 * Math.PI * 400 * i / Rate) + (0.1 * DemodulatorTests.Gauss(random)));
            iq[(2 * i) + 1] = (float)(Math.Sin(2 * Math.PI * 400 * i / Rate) + (0.1 * DemodulatorTests.Gauss(random)));
        }

        Assert.Empty(Run(iq));
    }

    internal static List<PskLine> Run(float[] iq, double halfWidth = 1500, Action<PskBrowser>? watch = null)
    {
        var browser = new PskBrowser(Rate, halfWidth);
        var lines = new List<PskLine>();
        browser.LineDecoded += lines.Add;
        var x = DemodulatorTests.ToComplex(iq);
        const int block = 2048;
        for (var i = 0; i < x.Length; i += block)
        {
            browser.Process(x.AsSpan(i, Math.Min(block, x.Length - i)));
            watch?.Invoke(browser);
        }

        browser.Flush();
        return lines;
    }

    /// <summary>The signals, each repeated to fill a few seconds, staggered, at equal power, with noise at the SNR in 3 kHz of one signal.</summary>
    internal static float[] Mix((double Hz, double Baud, string Text)[] signals, double snrDb3k, int seed)
    {
        var random = new Random(seed);
        var parts = signals.Select((s, i) => (Start: (int)(Rate * 0.3 * i), Iq: PskEncoder.Encode(" " + s.Text + "\n", s.Baud, Rate, s.Hz, random.NextDouble() * 6))).ToArray();
        var n = parts.Max(p => p.Start + (p.Iq.Length / 2)) + (int)(Rate * 2);
        var iq = new float[2 * n];
        foreach (var (start, signal) in parts)
        {
            for (var i = 0; i < signal.Length; i++)
            {
                iq[(2 * start) + i] += signal[i];
            }
        }

        // An idle PSK31 signal has mean power 0.5 (its envelope is a cosine).
        var noise = Math.Sqrt(0.5 * 0.5 * Rate / 3000 / Math.Pow(10, snrDb3k / 10));
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] += (float)(noise * DemodulatorTests.Gauss(random));
        }

        return iq;
    }
}
