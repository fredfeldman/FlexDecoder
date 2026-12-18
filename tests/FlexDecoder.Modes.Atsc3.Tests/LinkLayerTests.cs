using System.Net;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>Baseband Packet headers (A/322 §5.2.2), ALP (A/330 §5) and IPv4/UDP.</summary>
public sealed class LinkLayerTests
{
    [Fact]
    public void Baseband_header_matches_the_a322_pointer_130_example()
    {
        // A/322 §5.2.2.1: pointer 130, OFI 0 → 10000010 00000100.
        var header = BasebandHeader.Build(130, 998, 1000);
        Assert.Equal([0b1000_0010, 0b0000_0100], header);
        Assert.True(BasebandHeader.TryParse([.. header, .. new byte[998]], out var h));
        Assert.Equal(new BasebandHeader(130, 2, null), h);
    }

    [Fact]
    public void Baseband_header_uses_one_byte_for_a_short_pointer_and_pads_with_extensions()
    {
        Assert.Equal([0x05], BasebandHeader.Build(5, 999, 1000));

        foreach (int room in new[] { 2, 3, 4, 20, 34, 35, 300 })
        {
            var header = BasebandHeader.Build(5, 1000 - room, 1000);
            Assert.Equal(room, header.Length);
            Assert.True(BasebandHeader.TryParse([.. header, .. new byte[1000 - room]], out var h));
            Assert.Equal(5, h.Pointer);
            Assert.Equal(room, h.HeaderLength);
            Assert.Null(h.Counter);
        }

        var counted = BasebandHeader.Build(BasebandHeader.NoPacketStarts, 990, 1000, counter: 0xBEEF);
        Assert.True(BasebandHeader.TryParse([.. counted, .. new byte[990]], out var c));
        Assert.Equal(new BasebandHeader(BasebandHeader.NoPacketStarts, 10, 0xBEEF), c);
        Assert.False(c.HasPacketStart);
    }

    [Fact]
    public void Baseband_header_reads_the_mixed_extension_mode()
    {
        // OFI 11, two extensions: a counter (type 0, 2 bytes) and a reserved type 3 of 1 byte; three payload bytes follow.
        byte[] packet = [0x80, 0x03, (2 << 5) | 7, 0, (0 << 5) | 2, 0, (3 << 5) | 1, 0, 0x12, 0x34, 0xAA, 0, 0, 0x55];
        Assert.True(BasebandHeader.TryParse(packet, out var h));
        Assert.Equal(0, h.Pointer);
        Assert.Equal(11, h.HeaderLength);
        Assert.Equal(0x1234, h.Counter);
    }

    [Fact]
    public void Single_packets_round_trip_with_and_without_the_additional_header()
    {
        foreach (int length in new[] { 1, 100, 2047, 2048, 5000, 65535 })
        {
            var payload = Bytes(length, length);
            foreach (int? sid in new int?[] { null, 0x42 })
            {
                var alp = Alp.Single(AlpPacketType.Ipv4, payload, sid);
                Assert.Equal((length > 2047 || sid is not null ? 3 : 2) + (sid is null ? 0 : 1) + length, alp.Length);
                Assert.True(Alp.TryGetLength(alp, out int total));
                Assert.Equal(alp.Length, total);
                Assert.True(Alp.TryRead(alp, out var packets, out var segment));
                Assert.Null(segment);
                var p = Assert.Single(packets);
                Assert.Equal(AlpPacketType.Ipv4, p.Type);
                Assert.Equal(sid, p.SubStreamId);
                Assert.Equal(payload, p.Payload);
            }
        }
    }

    [Fact]
    public void Base_header_bits_follow_table_5_1()
    {
        var alp = Alp.Single(AlpPacketType.Ipv4, Bytes(0x123, 1));
        Assert.Equal(0b000_0_0_001, alp[0]); // IPv4, PC 0, HM 0, length bits 10..8
        Assert.Equal(0x23, alp[1]);

        var signalling = Alp.Single(AlpPacketType.LinkLayerSignaling, Bytes(10, 2), signalingType: 1, signalingVersion: 7, signalingFormat: 0);
        Assert.Equal(0b100_0_0_000, signalling[0]);
        Assert.Equal([0x01, 0xFF, 0xFF, 0x07, 0x0F], signalling[2..7]);
        Assert.True(Alp.TryRead(signalling, out var packets, out _));
        Assert.Equal(1, packets[0].SignalingType);
        Assert.Equal(7, packets[0].SignalingVersion);
        Assert.Equal(Bytes(10, 2), packets[0].Payload);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(9)]
    public void Concatenated_packets_split_again(int count)
    {
        var inputs = Enumerable.Range(0, count).Select(i => Bytes(20 + 37 * i, i)).ToList();
        var alp = Alp.Concatenate(AlpPacketType.Ipv4, inputs);
        // 3 bytes, then (count−1) 12-bit lengths padded to a byte (A/330 Table 5.3).
        int header = 3 + ((count - 1) * 12 + 7) / 8;
        Assert.Equal(header + inputs.Sum(p => p.Length), alp.Length);
        Assert.True(Alp.TryRead(alp, out var packets, out _));
        Assert.Equal(inputs, packets.Select(p => p.Payload));
    }

    [Fact]
    public void Segments_are_joined_across_baseband_packets()
    {
        var big = Bytes(9000, 3);
        var stream = new List<byte[]> { Alp.Single(AlpPacketType.Ipv4, Bytes(50, 4)) };
        stream.AddRange(Alp.Segment(AlpPacketType.Ipv4, big, 2000));
        stream.Add(Alp.Single(AlpPacketType.Ipv4, Bytes(60, 5)));

        var reader = new AlpReader();
        var output = Alp.ToBasebandPackets(stream, 1500).SelectMany(b => reader.Push(b)).ToList();

        Assert.Equal(3, output.Count);
        Assert.Equal(Bytes(50, 4), output[0].Payload);
        Assert.Equal(big, output[1].Payload);
        Assert.Equal(Bytes(60, 5), output[2].Payload);
        Assert.Equal(0, reader.Dropped);
    }

    [Fact]
    public void A_missing_segment_drops_only_that_packet()
    {
        var segments = Alp.Segment(AlpPacketType.Ipv4, Bytes(3000, 3), 1000);
        segments.RemoveAt(1);
        var stream = new List<byte[]>(segments) { Alp.Single(AlpPacketType.Ipv4, Bytes(70, 6)) };

        var reader = new AlpReader();
        var output = Alp.ToBasebandPackets(stream, 800).SelectMany(b => reader.Push(b)).ToList();

        Assert.Equal(Bytes(70, 6), Assert.Single(output).Payload);
        Assert.True(reader.Dropped > 0);
    }

    [Fact]
    public void A_lost_baseband_packet_breaks_only_the_packet_running_through_it()
    {
        var stream = Enumerable.Range(0, 30).Select(i => Alp.Single(AlpPacketType.Ipv4, Bytes(300 + i, i))).ToList();
        var bbps = Alp.ToBasebandPackets(stream, 1000, counter: true);
        bbps.RemoveAt(4);

        var reader = new AlpReader();
        var output = bbps.SelectMany(b => reader.Push(b)).ToList();

        // Every delivered packet is intact, and only those touching the lost one are missing.
        foreach (var p in output)
            Assert.Equal(Bytes(p.Payload.Length, p.Payload.Length - 300), p.Payload);
        Assert.InRange(output.Count, 24, 29);
    }

    [Fact]
    public void Ts_packets_get_their_sync_bytes_and_deleted_headers_back()
    {
        // Three TS packets on PID 0x0100, continuity counters 5, 6, 7, sent with header deletion.
        var ts = Enumerable.Range(0, 3).Select(i =>
        {
            var p = new byte[188];
            p[0] = 0x47; p[1] = 0x01; p[2] = 0x00; p[3] = (byte)(0x10 | (5 + i));
            Bytes(184, i).CopyTo(p, 4);
            return p;
        }).ToList();
        var body = new List<byte>();
        body.AddRange(ts[0][1..]);
        body.AddRange(ts[1][4..]);
        body.AddRange(ts[2][4..]);
        byte[] alp = [(7 << 5) | (3 << 1) | 1, 0x80 | 2, .. body]; // NUMTS 3, AHF, HDM, 2 nulls deleted

        Assert.True(Alp.TryGetLength(alp, out int length));
        Assert.Equal(alp.Length, length);
        Assert.True(Alp.TryRead(alp, out var packets, out _));
        var p = Assert.Single(packets);
        Assert.Equal(3, p.TsPacketCount);
        Assert.Equal(2, p.DeletedNullPackets);
        Assert.Equal(ts.SelectMany(x => x), p.Payload);
    }

    [Fact]
    public void Reserved_packet_types_and_damaged_streams_do_not_throw()
    {
        var random = new Random(9);
        var reader = new AlpReader();
        for (int i = 0; i < 2000; i++)
        {
            var junk = new byte[random.Next(1, 600)];
            random.NextBytes(junk);
            reader.Push(junk);
        }
        Assert.False(Alp.TryGetLength([0b001_00000, 4], out int length));
        Assert.Equal(-1, length);
    }

    [Fact]
    public void Udp_datagrams_round_trip_and_bad_checksums_are_refused()
    {
        var datagram = new UdpDatagram(IPAddress.Parse("10.1.2.3"), UdpDatagram.LlsAddress, 50000, UdpDatagram.LlsPort, Bytes(333, 8));
        var ip = datagram.ToIpv4();
        Assert.True(UdpDatagram.TryParse(ip, out var back));
        Assert.True(back.IsLls);
        Assert.Equal(datagram.Payload, back.Payload);
        Assert.Equal(datagram.Source, back.Source);

        foreach (int at in new[] { 5, 15, 25, 100 })
        {
            var bad = (byte[])ip.Clone();
            bad[at] ^= 0x10;
            Assert.False(UdpDatagram.TryParse(bad, out _));
        }

        var fragment = (byte[])ip.Clone();
        fragment[6] |= 0x20; // MF
        Assert.False(UdpDatagram.TryParse(fragment, out _));
    }

    internal static byte[] Bytes(int length, int seed)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }
}
