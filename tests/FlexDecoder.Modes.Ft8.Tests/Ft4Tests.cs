using FlexDecoder.Core.Decoding;
using FlexDecoder.Modes.Ft8;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Ft8.Tests;

public sealed class Ft4Tests(ITestOutputHelper output)
{
    private const double Rate = 12000;
    private static readonly FtxProtocol Ft4 = FtxProtocol.Ft4;

    private static Ft8Decoder Decoder() => new(Rate, 1500, protocol: Ft4);

    [Fact]
    public void The_frame_has_the_four_costas_arrays_and_105_symbols_with_ramps()
    {
        var tones = Ft4.Tones(Ft8Message.Pack("CQ K1ABC FN42")!);
        Assert.Equal(103, tones.Length);
        Assert.Equal([0, 1, 3, 2], tones[..4]);
        Assert.Equal([1, 0, 2, 3], tones[33..37]);
        Assert.Equal([2, 3, 1, 0], tones[66..70]);
        Assert.Equal([3, 2, 0, 1], tones[99..]);
        Assert.All(tones, t => Assert.InRange(t, 0, 3));
        Assert.Equal(2 * 105 * 576, Ft8Waveform.Generate(Ft4, tones, Rate, 0).Length);
    }

    [Fact]
    public void Scrambling_is_undone_and_changes_the_tones()
    {
        var bits = Ft8Message.Pack("CQ K1ABC FN42")!;
        Assert.Equal(bits, Ft4.Scrambled(Ft4.Scrambled(bits)));
        Assert.NotEqual(bits, Ft4.Scrambled(bits));
    }

    [Fact]
    public void A_clean_signal_is_decoded_with_its_frequency_and_time()
    {
        var x = DecoderTests.Slot([("K1ABC W9XYZ R-07", -500, -5, 0.5)], 1, 7.5, Ft4);
        var d = Assert.Single(Decoder().Decode(x));
        Assert.Equal("K1ABC W9XYZ R-07", d.Text);
        Assert.InRange(d.FrequencyHz, -503, -497);
        Assert.InRange(d.StartSeconds, 0.45, 0.55);
        Assert.InRange(d.SnrDb, -8, -2);
    }

    [Fact]
    public void A_busy_slot_is_decoded()
    {
        var signals = Enumerable.Range(0, 15).Select(i => ($"K{i % 10}A{(char)('A' + i)}C W9XYZ EN{i + 10}", -1400.0 + (i * 185.3), -12.0 + (i % 5 * 4), 0.3 + (i % 4 * 0.1))).ToArray();
        var results = Decoder().Decode(DecoderTests.Slot(signals, 2, 7.5, Ft4));
        Assert.All(signals, s => Assert.Contains(results, r => r.Text == s.Item1));
        Assert.Equal(signals.Length, results.Count);
    }

    [Theory]
    [InlineData(-13, 9)]
    [InlineData(-14, 6)]
    public void Weak_signals_are_decoded(double snrDb, int atLeast)
    {
        var decoded = 0;
        for (var seed = 0; seed < 10; seed++)
        {
            var x = DecoderTests.Slot([("W9XYZ K1ABC +03", 300 + seed, snrDb, 0.5 + (seed % 5 * 0.02))], 30 + seed, 7.5, Ft4);
            decoded += Decoder().Decode(x).Count(r => r.Text == "W9XYZ K1ABC +03");
        }

        output.WriteLine($"{decoded}/10 at {snrDb} dB");
        Assert.True(decoded >= atLeast, $"{decoded}/10 at {snrDb} dB");
    }

    [Fact]
    public void The_channel_decodes_in_7_5_second_slots_with_the_time_error()
    {
        var mode = new Ft4DecoderMode(null!, null!);
        Assert.Equal("ft4", mode.Id);
        var events = new List<DecodeEvent>();
        var context = new ChannelContext(14_140_000, Rate, "test", e => { lock (events) { events.Add(e); } });
        using var decoder = mode.CreateDecoder(context);

        // From 12:00:04 UTC; the transmission starts 0.2 s late in the 12:00:07.5 slot, 800 Hz above the dial.
        var origin = new DateTimeOffset(2026, 12, 9, 12, 0, 4, TimeSpan.Zero);
        var slot = new DateTimeOffset(2026, 12, 9, 12, 0, 7, 500, TimeSpan.Zero);
        var x = DecoderTests.Slot([("CQ TEST K1ABC FN42", -700, -6, (slot - origin).TotalSeconds + 0.5 + 0.2)], 4, 15, Ft4);
        const int block = 1200;
        var iq = new float[2 * block];
        for (var i = 0; i + block <= x.Length; i += block)
        {
            for (var k = 0; k < block; k++)
            {
                iq[2 * k] = (float)x[i + k].Real;
                iq[(2 * k) + 1] = (float)x[i + k].Imaginary;
            }

            decoder.Process(iq, origin + TimeSpan.FromSeconds(i / Rate));
        }

        decoder.Flush();
        var m = Assert.Single(events.OfType<DecodedMessage>());
        Assert.Equal("ft4", m.ModeId);
        Assert.Equal("CQ TEST K1ABC FN42", m.Summary);
        Assert.Equal(slot, m.Time);
        Assert.InRange(m.FrequencyHz, 14_140_800 - 4, 14_140_800 + 4);
        Assert.Equal("+0.2 s", m.Fields.Single(f => f.Key == "DT").Value);
    }

    [Fact]
    public void Noise_alone_decodes_nothing()
    {
        for (var seed = 0; seed < 5; seed++)
        {
            Assert.Empty(Decoder().Decode(DecoderTests.Slot([], 200 + seed, 7.5, Ft4)));
        }
    }

    [Fact]
    public void Ft8_is_not_decoded_as_ft4()
    {
        var x = DecoderTests.Slot([("CQ K1ABC FN42", 0, 0, 0.5)], 3, 7.5);
        Assert.Empty(Decoder().Decode(x));
    }
}
