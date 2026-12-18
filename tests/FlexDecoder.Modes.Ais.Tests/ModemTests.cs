using FlexDecoder.Core.Decoding;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Ais.Tests;

public sealed class ModemTests(ITestOutputHelper output)
{
    [Fact]
    public void Packet_bits_reverse_each_octet_and_check_with_the_hdlc_fcs()
    {
        var message = new byte[] { 0x80, 0, 0, 0, 0, 0, 0, 0, 0x01 };
        var bits = AisLink.Packet(message, bufferBits: 0);

        // Training (24), flag (8), then the first octet's least significant bit first: seven 0s, then its top bit.
        Assert.Equal(Enumerable.Range(0, 24).Select(i => (i & 1) == 1), bits.Take(24));
        Assert.Equal([false, true, true, true, true, true, true, false], bits.Skip(24).Take(8));
        Assert.Equal([false, false, false, false, false, false, false, true], bits.Skip(32).Take(8));

        var deframer = new AisDeframer();
        AisPacket? got = null;
        foreach (var b in bits)
        {
            got ??= deframer.Add(b, 0);
        }

        Assert.Equal(message, got!.Message);
    }

    [Fact]
    public void Clean_bursts_come_back_exactly()
    {
        var messages = Air.Messages();
        var heard = Air.Receive(Air.Stream(messages));
        Assert.Equal(messages, heard.Select(h => h.Message));
    }

    [Theory]
    [InlineData(48_000)]
    [InlineData(37_500)]
    [InlineData(96_000)]
    public void Any_channel_rate_above_24_kHz_works(double rate)
    {
        var messages = Air.Messages();
        var heard = Air.Receive(Air.Channel(Air.Stream(messages, rate: rate), 20, 300, 1, rate), rate);
        Assert.Equal(messages, heard.Select(h => h.Message));
    }

    [Theory]
    [InlineData(0, 14)]
    [InlineData(1000, 14)]
    [InlineData(-1000, 14)]
    [InlineData(2000, 15)]
    public void Bursts_survive_noise_and_tuning_error(double offsetHz, double cnrDb)
    {
        var messages = Air.Messages();
        var sent = Air.Stream(Enumerable.Repeat(messages, 10).SelectMany(m => m));
        var heard = 0;
        for (var seed = 1; seed <= 3; seed++)
        {
            var got = Air.Receive(Air.Channel(sent, cnrDb, offsetHz, seed));
            Assert.All(got, g => Assert.Contains(messages, m => m.SequenceEqual(g.Message)));
            heard += got.Count;
        }

        var total = 3 * 10 * messages.Count;
        output.WriteLine($"{offsetHz} Hz, C/N {cnrDb} dB: {heard} of {total}");
        Assert.True(heard >= 0.9 * total, $"{heard} of {total} bursts");
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        var messages = Air.Messages();
        var sent = Air.Stream(Enumerable.Repeat(messages, 25).SelectMany(m => m));
        foreach (var cnr in new[] { 4.0, 6, 8, 10, 12, 14 })
        {
            var heard = Air.Receive(Air.Channel(sent, cnr, 500, 11)).Count;
            output.WriteLine($"C/N {cnr,4} dB in 14 kHz: {heard,3} of {25 * messages.Count} ({100.0 * heard / (25 * messages.Count):0} %)");
        }
    }

    /// <summary>
    /// Both channels cut from one 192 kHz stream centred on 162 MHz, bursts alternating between
    /// them, with a tuning error. Noise once crossed the burst threshold just before a burst and
    /// spoiled its DC estimate; every burst must decode.
    /// </summary>
    [Fact]
    public void Both_channels_from_a_wide_stream_decode_every_burst()
    {
        const double rate = 192_000;
        var messages = Air.Messages();
        var random = new Random(4);
        var total = (int)(rate * 3.0);
        var iq = new float[2 * total];
        var sigma = Math.Sqrt(Math.Pow(10, -2.5) / Air.NoiseBandwidthHz * rate / 2);
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] = (float)(sigma * FlexDecoder.Dsp.HfChannelSimulator.Gaussian(random));
        }

        for (var k = 0; k < 40; k++)
        {
            var burst = GmskEncoder.Encode(messages[k % 2], rate);
            var offset = (k % 2 == 0 ? -25_000 : 25_000) + 300;
            var start = (int)(rate * (0.03 + (k * 0.07)));
            var step = 2 * Math.PI * offset / rate;
            for (var j = 0; j < burst.Length / 2 && start + j < total; j++)
            {
                var c = Math.Cos(step * j);
                var s = Math.Sin(step * j);
                iq[2 * (start + j)] += (float)((burst[2 * j] * c) - (burst[(2 * j) + 1] * s));
                iq[(2 * (start + j)) + 1] += (float)((burst[2 * j] * s) + (burst[(2 * j) + 1] * c));
            }
        }

        foreach (var hz in new[] { AisLink.ChannelAHz, AisLink.ChannelBHz })
        {
            var extractor = new FlexDecoder.Dsp.ChannelExtractor(rate, 162_000_000, hz, 0, 10_000, 48_000);
            var receiver = new AisReceiver(extractor.OutputRate);
            var found = new List<AisPacket>();
            for (var i = 0; i < iq.Length; i += 8192)
            {
                receiver.Process(extractor.Process(iq.AsSpan(i, Math.Min(8192, iq.Length - i))), found);
            }

            Assert.Equal(20, found.Count);
            Assert.Equal(0, receiver.BadFrames);
        }
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var noise = Air.Channel(new float[2 * 48_000 * 60], 0, 0, 5);
        var receiver = new AisReceiver(Air.Rate);
        var found = new List<AisPacket>();
        receiver.Process(noise, found);
        Assert.Empty(found);
        Assert.Equal(0, receiver.BadFrames);
    }

    [Fact]
    public void The_plug_in_decodes_a_channel_and_writes_nmea()
    {
        var mode = new AisDecoderMode();
        var events = new List<DecodeEvent>();
        var receptions = new List<AisReception>();
        mode.MessageDecoded += (_, r) => receptions.Add(r);
        var context = new ChannelContext(AisLink.ChannelAHz, Air.Rate, "test", events.Add);
        using var decoder = mode.CreateDecoder(context);

        var iq = Air.Channel(Air.Stream(Air.Messages()), 20, 0, 2);
        var start = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < iq.Length; i += 4800)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(4800, iq.Length - i)), start + TimeSpan.FromSeconds(i / 2 / Air.Rate));
        }

        var messages = events.OfType<DecodedMessage>().ToList();
        Assert.Equal(4, messages.Count);
        Assert.Equal("!AIVDM,1,1,,A,15RTgt0PAso;90TKcjM8h6g208CQ,0*4A", messages[0].Raw);
        Assert.Contains("EVER DIADEM", messages[1].Summary);
        Assert.Equal(4, receptions.Count);
        Assert.InRange((receptions[0].Time - start).TotalMilliseconds, 20, 30);
        Assert.Equal(4, decoder.Stats.Decoded);
        Assert.True(receptions[0].SnrDb > 5, $"SNR {receptions[0].SnrDb}");
    }
}
