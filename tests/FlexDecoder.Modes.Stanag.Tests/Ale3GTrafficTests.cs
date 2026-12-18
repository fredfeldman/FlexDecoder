using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag.Tests;

public class Ale3GTrafficTests
{
    private static readonly Ale3GPdu[] Bw1Kinds =
    [
        new Ale3GTm(2, 1201, 300, 0, 5),
        new Ale3GTm(3, 1201, 300, 1, 5),
        new Ale3GTm(3, 2047, 1777, 2, 1),
        new Ale3GHdlAck(0b1011_0000_1111_0000_1010_0101),
        new Ale3GHdlEom(),
    ];

    [Fact]
    public void Tables_have_their_lengths()
    {
        Assert.Equal(576, Ale3G.Bw1Preamble.Count);
        Assert.Equal(640, Ale3G.Bw3Preamble.Count);
        Assert.Equal(32, Ale3G.Bw3Pn.Count);
        Assert.Equal(1280, Ale3G.Bw4Pn.Count);
    }

    [Fact]
    public void Bw1_interleaver_stuffs_rows_and_fetches_columns() =>
        Assert.Equal(Enumerable.Range(0, 144).Select(f => (f % 16 * 9) + (f / 16)), Ale3G.Bw1InterleaverOrder);

    [Fact]
    public void Bw3_interleaver_is_a_permutation_of_the_coded_bits()
    {
        var order = Ale3G.Bw3InterleaverOrder(64);
        Assert.Equal((8 * 64) + 64, order.Length);
        Assert.Equal(Enumerable.Range(0, order.Length), order.Order());
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(512)]
    public void Table_C_XVI_as_published_gives_no_permutation_for_larger_packets(int n)
    {
        // Why only 64-byte LDL packets are decoded: these sizes' stuffing revisits cells.
        var order = Ale3G.Bw3InterleaverOrder(n);
        Assert.Equal((8 * n) + 64, order.Length);
        Assert.True(order.Distinct().Count() < order.Length);
        Assert.Throws<ArgumentException>(() => Ale3GEncoder.Bw3Burst(Packet(n, "x", 0x10001)));
    }

    [Fact]
    public void Bw1_pdus_round_trip_and_a_flipped_bit_is_caught()
    {
        foreach (var pdu in Bw1Kinds)
        {
            var bits = pdu.Bits();
            Assert.Equal(48, bits.Length);
            Assert.Equal(pdu, Ale3GBw1.Read(bits));
            if (pdu is not Ale3GHdlEom)
            {
                for (var i = 0; i < 48; i++)
                {
                    var bad = (byte[])bits.Clone();
                    bad[i] ^= 1;
                    Assert.NotEqual(pdu, Ale3GBw1.Read(bad));
                }
            }
        }

        // Table C-XLVIII: after the protocol and type bits the check pattern starts 1, 0, 1, 0.
        Assert.Equal([0, 0, 0, 1, 1, 0, 1, 0], new Ale3GHdlEom().Bits()[..8]);
    }

    [Fact]
    public void Bw1_code_decodes_its_own_output()
    {
        var random = new Random(1);
        for (var trial = 0; trial < 20; trial++)
        {
            var bits = Enumerable.Range(0, 48).Select(_ => (byte)random.Next(2)).ToArray();
            var coded = Ale3GCodes.EncodeTailBiting(bits, Ale3G.Bw1Code);
            var soft = coded.Select(c => c == 0 ? 1f : -1f).ToArray();
            for (var i = 0; i < 6; i++)
            {
                soft[random.Next(soft.Length)] *= -1; // a few wrong chips
            }

            Assert.Equal(bits, Ale3GCodes.DecodeTailBiting(soft, Ale3G.Bw1Code));
        }
    }

    [Fact]
    public void One_coded_stream_inverts_to_its_input()
    {
        var random = new Random(2);
        var bits = Enumerable.Range(0, 300).Select(_ => (byte)random.Next(2)).ToArray();
        foreach (var mask in Ale3G.Bw0Code)
        {
            Assert.Equal(bits, Ale3GCodes.Invert(Ale3GCodes.Encode(bits, [mask]), mask));
        }
    }

    [Fact]
    public void Ldl_packet_round_trips_through_its_crc()
    {
        var packet = Packet(64, "HELLO", 0x10000 | 5);
        var bits = new List<byte>(packet.Bits());
        Assert.Equal((8 * 64) + 25, bits.Count);
        Ale3GBw1.Put(bits, Ale3G.Crc([.. bits], Ale3G.Crc32, 32), 32);
        var read = Ale3GLdlData.Read([.. bits], 64);
        Assert.NotNull(read);
        Assert.Equal(packet.Payload, read.Payload);
        Assert.Equal(5, read.DataBytes);
        Assert.Equal("last packet", read.Position);
        bits[100] ^= 1;
        Assert.Null(Ale3GLdlData.Read([.. bits], 64));
    }

    [Fact]
    public void Follows_a_traffic_exchange()
    {
        var bursts = new List<(int[] Symbols, double Gap)>
        {
            (Ale3GEncoder.Bw1Burst(new Ale3GTm(2, 1201, 300, 0, 7)), 0.3),
            (Ale3GEncoder.Bw1Burst(new Ale3GTm(3, 300, 1201, 1, 7)), 0.3),
            (Ale3GEncoder.Bw3Burst(Packet(64, "FIRST PACKET OF TWO", 0x8000 | 1), 0), 0.3),
            (Ale3GEncoder.Bw4Burst(new Ale3GLdlAck(true, false)), 0.3),
            (Ale3GEncoder.Bw3Burst(Packet(64, "LAST", 0x10000 | 4), 1), 0.3),
            (Ale3GEncoder.Bw4Burst(new Ale3GLdlAck(true, true)), 0.3),
            (Ale3GEncoder.Bw1Burst(new Ale3GHdlAck(0xFFF000)), 0.3),
            (Ale3GEncoder.Bw1Burst(new Ale3GTm(3, 300, 1201, 2, 0)), 0.3),
            (Ale3GEncoder.Burst(new Ale3GScanningCall(1777)), 0.3),
        };
        var result = Decode(Channel(Ale3GEncoder.Transmit(bursts, 9600), HfChannelProfile.Awgn, 15, 30, 1), 9600);
        Assert.Equal(
            [
                "Traffic request to 1201 (member 37, group 17) from 300 (member 9, group 12): LDL, 64 bytes",
                "Traffic confirm to 300 (member 9, group 12) from 1201 (member 37, group 17): LDL, 64 bytes",
                "LDL data, 64 bytes (first of 2 packets): FIRST PACKET OF TWO.............................…",
                "LDL acknowledgement",
                "LDL data, 64 bytes (last packet): LAST",
                "LDL acknowledgement, datagram complete (or LDL end of message)",
                "HDL acknowledgement: 12 of 24 packets received (111111111111000000000000)",
                "Traffic terminate to 300 (member 9, group 12) from 1201 (member 37, group 17): abort",
                "Scanning call to 1777 (member 55, group 17)",
            ],
            result.Select(m => m.Summary));
        Assert.Equal("1 (odd forward transmission)", result[4].Fields.Single(f => f.Key == "Coded block").Value);
        Assert.Equal("BW4 (LDL acknowledgement)", result[3].Fields.Single(f => f.Key == "Burst").Value);
    }

    [Fact]
    public void Ldl_burst_with_unreadable_data_is_reported_undecoded()
    {
        var symbols = Ale3GEncoder.Bw3Burst(Packet(64, "GARBLED", 0x10000 | 7));
        var random = new Random(3);
        for (var i = Ale3G.Bw3Preamble.Count; i < symbols.Length; i++)
        {
            symbols[i] = random.Next(8);
        }

        var iq = Ale3GEncoder.Transmit([(symbols, 0.0)], 9600);
        var result = Assert.Single(Decode(Channel(iq, HfChannelProfile.Awgn, 15, -40, 3), 9600));
        Assert.Equal("LDL data burst, not decoded (packet over 64 bytes, or errors)", result.Summary);
        Assert.Null(result.Raw);
    }

    [Fact]
    public void Ldl_data_decodes_in_noise()
    {
        var sent = Enumerable.Range(0, 4).Select(i => (Ale3GEncoder.Bw3Burst(Packet(64, $"PACKET {i}", 0x10000 | 8), i % 2), 0.0)).ToList();
        var result = Decode(Channel(Ale3GEncoder.Transmit(sent, 9600), HfChannelProfile.Awgn, 3, 60, 7), 9600);
        Assert.Equal(Enumerable.Range(0, 4).Select(i => $"LDL data, 64 bytes (last packet): PACKET {i}"), result.Select(m => m.Summary));
    }

    [Theory]
    [InlineData(-3.0, 50.0, 4)]
    [InlineData(-5.0, -70.0, 5)]
    public void Acknowledgement_and_traffic_bursts_decode_in_noise(double snrDb, double offsetHz, int seed)
    {
        var pdus = new List<(int[] Symbols, double Gap)>();
        for (var i = 0; i < 4; i++)
        {
            pdus.Add((Ale3GEncoder.Bw1Burst(new Ale3GTm(i, 100 + i, 200 + i, 0, i)), 0.0));
            pdus.Add((Ale3GEncoder.Bw4Burst(new Ale3GLdlAck(i % 2 == 0, i > 1)), 0.0));
        }

        var result = Decode(Channel(Ale3GEncoder.Transmit(pdus, 9600), HfChannelProfile.Awgn, snrDb, offsetHz, seed), 9600);
        Assert.Equal(8, result.Count);
    }

    [Fact]
    public void Traffic_bursts_decode_through_moderate_fading()
    {
        var sent = new List<(int[] Symbols, double Gap)>();
        for (var i = 0; i < 10; i++)
        {
            sent.Add((Ale3GEncoder.Bw1Burst(new Ale3GTm(2, 500 + i, 900, 0, 4)), 0.3));
            sent.Add((Ale3GEncoder.Bw4Burst(new Ale3GLdlAck(true, false)), 0.3));
        }

        var result = Decode(Channel(Ale3GEncoder.Transmit(sent, 9600), HfChannelProfile.Moderate, 6, 15, 6), 9600);
        var tm = result.Count(m => m.Summary.StartsWith("Traffic request", StringComparison.Ordinal));
        var acks = result.Count(m => m.Summary == "LDL acknowledgement");
        Assert.True(tm >= 8 && acks >= 8, $"{tm} of 10 BW1, {acks} of 10 BW4 decoded");
        Assert.Equal(tm + acks, result.Count);
    }

    private static Ale3GLdlData Packet(int n, string text, int sequence)
    {
        var payload = new byte[n];
        System.Text.Encoding.ASCII.GetBytes(text).CopyTo(payload, 0);
        return new Ale3GLdlData(payload, sequence, 0);
    }

    private static float[] Channel(float[] iq, HfChannelProfile profile, double snrDb, double offsetHz, int seed, double rate = 9600) =>
        HfChannelSimulator.Apply(iq, rate, profile, HfChannelSimulator.MeanPower(iq), snrDb, offsetHz, (int)(0.37 * rate), (int)(0.5 * rate), new Random(seed));

    private static List<DecodedMessage> Decode(float[] iq, double rate)
    {
        var events = new List<DecodeEvent>();
        using var decoder = new Ale3GDecoderMode().CreateDecoder(new ChannelContext(7_000_000, rate, "test", events.Add));
        var block = 2 * (int)(rate / 10);
        for (var i = 0; i < iq.Length; i += block)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block, iq.Length - i)), DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(i / 2 / rate));
        }

        decoder.Flush();
        return [.. events.OfType<DecodedMessage>()];
    }
}
