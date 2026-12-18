using System.Numerics;
using FlexDecoder.Modes.Ft8;

namespace FlexDecoder.Modes.Ft8.Tests;

public sealed class DecoderTests
{
    private const double Rate = 12000;

    /// <summary>15 s of noise with the messages at the given offsets (Hz from 0) and SNRs (dB in 2500 Hz).</summary>
    internal static Complex[] Slot((string Text, double Hz, double SnrDb, double StartSeconds)[] signals, int seed, double seconds = 15, FtxProtocol? protocol = null)
    {
        var random = new Random(seed);
        var n = (int)(Rate * seconds);
        var x = new Complex[n];

        // Noise: unit power per complex sample over the whole rate, i.e. (2500 / rate) in 2500 Hz.
        var sigma = Math.Sqrt(0.5);
        for (var i = 0; i < n; i++)
        {
            x[i] = new Complex(sigma * MessageTests.Gauss(random), sigma * MessageTests.Gauss(random));
        }

        foreach (var (text, hz, snr, start) in signals)
        {
            var p = protocol ?? FtxProtocol.Ft8;
            var tones = p.Tones(Ft8Message.Pack(text)!);
            var iq = Ft8Waveform.Generate(p, tones, Rate, hz, random.NextDouble() * 6);
            var amplitude = Math.Sqrt(Math.Pow(10, snr / 10) * 2500 / Rate);
            var at = (int)(start * Rate);
            for (var i = 0; i < iq.Length / 2 && at + i < n; i++)
            {
                if (at + i >= 0)
                {
                    x[at + i] += amplitude * new Complex(iq[2 * i], iq[(2 * i) + 1]);
                }
            }
        }

        return x;
    }

    [Fact]
    public void A_clean_signal_is_decoded_with_its_frequency_time_and_snr()
    {
        var decoder = new Ft8Decoder(Rate, 1500);
        var results = decoder.Decode(Slot([("CQ K1ABC FN42", -312.5, 0, 0.5)], 1));
        var d = Assert.Single(results);
        Assert.Equal("CQ K1ABC FN42", d.Text);
        Assert.InRange(d.FrequencyHz, -315, -310);
        Assert.InRange(d.StartSeconds, 0.4, 0.6);
        Assert.InRange(d.SnrDb, -3, 3);
    }

    [Fact]
    public void Many_signals_in_one_slot_are_all_decoded()
    {
        var signals = Enumerable.Range(0, 12).Select(i => ($"K{i}ABC W9XYZ EN{i + 10}", -1300.0 + (i * 211.3), -10.0 + (i % 4 * 3), 0.3 + (i % 5 * 0.1))).ToArray();
        var results = new Ft8Decoder(Rate, 1500).Decode(Slot(signals, 2));
        foreach (var s in signals)
        {
            Assert.Contains(results, r => r.Text == s.Item1);
        }
    }

    [Theory]
    [InlineData(-16)]
    [InlineData(-18)]
    public void Weak_signals_are_decoded(double snrDb)
    {
        var decoded = 0;
        for (var seed = 0; seed < 10; seed++)
        {
            var results = new Ft8Decoder(Rate, 1500).Decode(Slot([("W9XYZ K1ABC -18", 200, snrDb, 0.5)], 10 + seed));
            decoded += results.Count(r => r.Text == "W9XYZ K1ABC -18");
        }

        Assert.True(decoded >= 8, $"{decoded}/10 at {snrDb} dB");
    }

    [Fact]
    public void A_weak_signal_under_a_strong_one_is_decoded_after_subtraction()
    {
        // Same time, overlapping tones (25 Hz apart, 30 dB stronger).
        var results = new Ft8Decoder(Rate, 1500).Decode(Slot([("CQ K1ABC FN42", 300, 10, 0.5), ("W9XYZ G4ABC IO91", 325, -14, 0.6)], 4));
        Assert.Contains(results, r => r.Text == "CQ K1ABC FN42");
        Assert.Contains(results, r => r.Text == "W9XYZ G4ABC IO91");
    }

    [Fact]
    public void Noise_alone_decodes_nothing()
    {
        for (var seed = 0; seed < 5; seed++)
        {
            Assert.Empty(new Ft8Decoder(Rate, 1500).Decode(Slot([], 100 + seed)));
        }
    }
}
