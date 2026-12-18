using System.Numerics;
using FlexDecoder.Modes.Psk;

namespace FlexDecoder.Modes.Psk.Tests;

public sealed class DemodulatorTests
{
    private const string Text = "CQ CQ de TEST1 TEST1 pse k - the quick brown fox jumps over the lazy dog 0123456789\n";

    [Fact]
    public void Every_character_round_trips_through_varicode()
    {
        var decoder = new VaricodeDecoder();
        var text = new string([.. Enumerable.Range(1, 127).Select(i => (char)i)]);
        var output = PskEncoder.Bits(text).Select(b => decoder.Add(b)).Where(c => c is not null).Select(c => c!.Value);
        Assert.Equal(text, new string([.. output]));
    }

    [Theory]
    [InlineData(31.25, 0)]
    [InlineData(31.25, 12)]
    [InlineData(31.25, -20)]
    [InlineData(62.5, 25)]
    [InlineData(125, -40)]
    public void A_clean_signal_is_decoded_at_its_speed_and_offset(double baud, double offsetHz)
    {
        const double rate = 2000;
        var iq = PskEncoder.Encode(Text, baud, rate, offsetHz, phase: 0.7);
        var demod = new PskDemodulator(rate, baud);
        demod.SetOffset(offsetHz * 0.8); // as the squared-signal line would place it, roughly
        var chars = new List<PskCharacter>();
        demod.Process(ToComplex(iq), chars);

        var text = new string([.. chars.Select(c => c.Value)]);
        Assert.Contains("quick brown fox jumps over the lazy dog", text);
        Assert.InRange(demod.OffsetHz, offsetHz - 1, offsetHz + 1);
        Assert.True(demod.Locked);
    }

    [Theory]
    [InlineData(31.25, 0)]
    [InlineData(62.5, 3)]
    [InlineData(125, 6)]
    public void Noise_in_a_3_kHz_band_at_a_few_dB_still_decodes(double baud, double snrDb)
    {
        // SNR in 3 kHz: PSK31 is ≈ 20 dB better off in its own 31 Hz.
        const double rate = 8000;
        var iq = PskEncoder.Encode(Text + Text, baud, rate, 0, phase: 0.3);
        var random = new Random(5);
        var noise = Math.Sqrt(0.5 * rate / 3000 / Math.Pow(10, snrDb / 10));
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] += (float)(noise * Gauss(random));
        }

        var demod = new PskDemodulator(rate, baud);
        var chars = new List<PskCharacter>();
        demod.Process(ToComplex(iq), chars);
        var text = new string([.. chars.Select(c => c.Value)]);
        Assert.Contains("lazy dog", text);
    }

    internal static Complex[] ToComplex(float[] iq) => [.. Enumerable.Range(0, iq.Length / 2).Select(i => new Complex(iq[2 * i], iq[(2 * i) + 1]))];

    internal static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
