using System.Numerics;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Psk;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Psk.Tests;

public sealed class QpskTests(ITestOutputHelper output)
{
    private const string Text = "CQ CQ de TEST1 TEST1 pse k - the quick brown fox jumps over the lazy dog 0123456789\n";

    [Fact]
    public void The_table_matches_the_specification()
    {
        // Rows of the ARRL specification's table, in quarter turns (+90 = 1, 180 = 2, −90 = 3).
        Assert.Equal(2, Qpsk.PhaseQuarters[0b00000]);
        Assert.Equal(0, Qpsk.PhaseQuarters[0b01000]);
        Assert.Equal(1, Qpsk.PhaseQuarters[0b10000]);
        Assert.Equal(3, Qpsk.PhaseQuarters[0b11000]);
        Assert.Equal(3, Qpsk.PhaseQuarters[0b00010]);
        Assert.Equal(0, Qpsk.PhaseQuarters[0b11111]);
        Assert.Equal(8, Qpsk.PhaseQuarters.Count(q => q == 0));
        Assert.Equal(8, Qpsk.PhaseQuarters.Count(q => q == 1));
        Assert.Equal(8, Qpsk.PhaseQuarters.Count(q => q == 2));
    }

    [Fact]
    public void The_space_example_follows_the_table()
    {
        // The specification's example, 00000 100000: 180, +90, −90, −90, 0, +90, 180 (its text drops
        // the minus of the two −90 steps; its table gives −90 for 00010 and 00100).
        var bits = "00000100000".Select(c => c == '1');
        Assert.Equal([2, 1, 3, 3, 0, 1, 2], Qpsk.PhaseChanges(bits).Skip(4));
    }

    [Fact]
    public void Idle_is_reversals_and_carrier_is_steady()
    {
        Assert.All(Qpsk.PhaseChanges(Enumerable.Repeat(false, 10)), q => Assert.Equal(2, q));
        Assert.All(Qpsk.PhaseChanges(Enumerable.Repeat(true, 10)).Skip(4), q => Assert.Equal(0, q));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Viterbi_recovers_the_bits_with_noise(bool inverted)
    {
        var random = new Random(1);
        var bits = Enumerable.Range(0, 400).Select(_ => random.Next(2) == 1).ToArray();
        var viterbi = new QpskViterbi(inverted);
        var decoded = new List<bool>();
        foreach (var q in Qpsk.PhaseChanges(bits.Concat(Enumerable.Repeat(false, 30))))
        {
            var step = Complex.FromPolarCoordinates(1, (inverted ? -1 : 1) * q * Math.PI / 2)
                + new Complex(0.5 * DemodulatorTests.Gauss(random), 0.5 * DemodulatorTests.Gauss(random));
            if (viterbi.Add(step) is { } b)
            {
                decoded.Add(b);
            }
        }

        Assert.Equal(bits, decoded.Take(bits.Length));
        Assert.True(viterbi.Fit > 0.5);
    }

    [Theory]
    [InlineData(31.25, 0)]
    [InlineData(31.25, 12)]
    [InlineData(62.5, -25)]
    [InlineData(125, 40)]
    public void A_clean_qpsk_signal_is_decoded_as_qpsk(double baud, double offsetHz)
    {
        const double rate = 2000;
        var iq = PskEncoder.Encode(Text + Text, baud, rate, offsetHz, phase: 0.7, qpsk: true);
        var demod = new PskDemodulator(rate, baud, qpsk: true);
        demod.SetOffset(offsetHz * 0.8);
        var chars = new List<PskCharacter>();
        demod.Process(DemodulatorTests.ToComplex(iq), chars);

        // A little after the signal, so the last bits come out of the Viterbi decoder.
        demod.Process(new Complex[(int)(60 * rate / baud)], chars);
        var text = new string([.. chars.Select(c => c.Value)]);
        output.WriteLine(text);
        Assert.True(demod.IsQpsk);
        Assert.False(demod.Inverted);
        Assert.Contains("quick brown fox jumps over the lazy dog 0123456789\nCQ CQ de TEST1", text);
        Assert.InRange(demod.OffsetHz, offsetHz - 1, offsetHz + 1);
    }

    /// <summary>
    /// Olivia-style FSK, tones a quarter of 125 Hz apart, steps by multiples of 90° at 125 Bd
    /// like QPSK125 does, but its envelope does not dip; seen on the air locking the decoder.
    /// </summary>
    [Theory]
    [InlineData(15.625, 31.25, 16)]
    [InlineData(31.25, 62.5, 8)]
    public void Fsk_does_not_lock_the_qpsk125_decoder(double fskBaud, double spacingHz, int tones)
    {
        const double rate = 2000;
        var random = new Random(3);
        var perSymbol = (int)(rate / fskBaud);
        var x = new Complex[perSymbol * (int)(fskBaud * 40)];
        double phase = 0;
        for (var s = 0; s < x.Length / perSymbol; s++)
        {
            var hz = (random.Next(tones) - ((tones - 1) / 2.0)) * spacingHz;
            for (var i = 0; i < perSymbol; i++)
            {
                phase += 2 * Math.PI * hz / rate;
                x[(s * perSymbol) + i] = Complex.FromPolarCoordinates(0.5, phase)
                    + new Complex(0.05 * DemodulatorTests.Gauss(random), 0.05 * DemodulatorTests.Gauss(random));
            }
        }

        var demod = new PskDemodulator(rate, 125, qpsk: true);
        var chars = new List<PskCharacter>();
        demod.Process(x, chars);
        Assert.Empty(chars);
    }

    [Fact]
    public void A_mirrored_signal_is_decoded_too()
    {
        const double rate = 2000;
        var iq = PskEncoder.Encode(Text + Text, 31.25, rate, 0, phase: 0.2, qpsk: true);
        for (var i = 1; i < iq.Length; i += 2)
        {
            iq[i] = -iq[i];
        }

        var demod = new PskDemodulator(rate, 31.25, qpsk: true);
        var chars = new List<PskCharacter>();
        demod.Process(DemodulatorTests.ToComplex(iq), chars);
        demod.Process(new Complex[(int)(60 * rate / 31.25)], chars);
        Assert.True(demod.IsQpsk);
        Assert.True(demod.Inverted);
        Assert.Contains("quick brown fox", new string([.. chars.Select(c => c.Value)]));
    }

    [Fact]
    public void The_browser_reports_qpsk_and_bpsk_side_by_side()
    {
        const double rate = 8000;
        var random = new Random(9);
        var q = PskEncoder.Encode(" QPSK station on the air with coded text\n", 31.25, rate, -400, 0.3, qpsk: true);
        var b = PskEncoder.Encode(" BPSK station on the air with plain text\n", 31.25, rate, 500, 1.1);
        var n = Math.Max(q.Length, b.Length) / 2 + (int)(3 * rate);
        var iq = new float[2 * n];
        for (var i = 0; i < q.Length; i++)
        {
            iq[i] += q[i];
        }

        for (var i = 0; i < b.Length; i++)
        {
            iq[i] += b[i];
        }

        var noise = Math.Sqrt(0.5 * 0.5 * rate / 3000 / Math.Pow(10, 10 / 10.0));
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] += (float)(noise * DemodulatorTests.Gauss(random));
        }

        var lines = BrowserTests.Run(iq);
        output.WriteLine(string.Join(" | ", lines));
        var ql = Assert.Single(lines, l => Math.Abs(l.OffsetHz + 400) < 3);
        Assert.True(ql.Qpsk);
        Assert.Equal("QPSK station on the air with coded text", ql.Text);
        var bl = Assert.Single(lines, l => Math.Abs(l.OffsetHz - 500) < 3);
        Assert.False(bl.Qpsk);
        Assert.Equal("BPSK station on the air with plain text", bl.Text);
    }

    /// <summary>
    /// QPSK31 puts half the energy into each of twice the bits; the code makes up most of that,
    /// so it copies within a couple of dB of BPSK31 in white noise.
    /// </summary>
    [Theory]
    [InlineData(-6, 0.9)]
    [InlineData(-8, 0.8)]
    public void Weak_qpsk_signals_in_noise_are_copied(double snrDb3k, double atLeast)
    {
        var words = ChannelTests.Words(31.25, HfChannelProfile.Awgn, snrDb3k, 0, 0, 1, qpsk: true);
        output.WriteLine($"QPSK31 {snrDb3k} dB: {words:P0}");
        Assert.InRange(words, atLeast, 1);
    }

    [Fact]
    public void Qpsk_under_moderate_fading_is_mostly_copied()
    {
        var words = ChannelTests.Words(31.25, HfChannelProfile.Moderate, 0, 0, 0, 2, qpsk: true);
        output.WriteLine($"QPSK31 Moderate 0 dB: {words:P0}");
        Assert.InRange(words, 0.85, 1);
    }

    [Fact]
    public void Bpsk_and_qpsk_sensitivity()
    {
        foreach (var snr in new[] { -6.0, -8, -10, -12 })
        {
            var b = Enumerable.Range(1, 3).Average(seed => ChannelTests.Words(31.25, HfChannelProfile.Awgn, snr, 0, 0, seed));
            var q = Enumerable.Range(1, 3).Average(seed => ChannelTests.Words(31.25, HfChannelProfile.Awgn, snr, 0, 0, seed, qpsk: true));
            output.WriteLine($"{snr} dB in 3 kHz: BPSK31 {b:P0}, QPSK31 {q:P0}");
        }
    }
}
