using System.Net;
using System.Text;
using FlexDecoder.Modes.Atsc3;
using Xunit;

namespace FlexDecoder.Modes.Atsc3.Tests;

public class MmtpTests
{
    [Fact]
    public void Packet_header_follows_b60_table_6_4()
    {
        byte[] d =
        [
            0b00_1_01_0_1_1, // version 0, packet_counter_flag, FEC_type 1, reserved, extension_flag, RAP_flag
            0b00_000010,     // reserved, payload_type 2
            0x12, 0x34,      // packet_id
            0xDE, 0xAD, 0xBE, 0xEF, // timestamp
            0x00, 0x00, 0x01, 0x02, // packet_sequence_number
            0x00, 0x00, 0x00, 0x07, // packet_counter
            0x00, 0x00, 0x00, 0x03, 0xAA, 0xBB, 0xCC, // extension_type 0, extension_length 3, 3 bytes
            0x00, 0x00, 0x99,       // payload
        ];
        Assert.True(MmtpPacket.TryParse(d, out var p, out int version));
        Assert.Equal(0, version);
        Assert.Equal(1, p.FecType);
        Assert.True(p.RandomAccess);
        Assert.Equal(MmtpPacket.SignalingPayload, p.PayloadType);
        Assert.Equal(0x1234, p.PacketId);
        Assert.Equal(0xDEADBEEFu, p.Timestamp);
        Assert.Equal(0x102u, p.SequenceNumber);
        Assert.Equal(7u, p.PacketCounter);
        Assert.Equal(new byte[] { 0, 0, 0x99 }, p.Payload);

        var again = new MmtpPacket(2, false, 0, 0x100, 5, 6, null, [1, 2, 3]);
        Assert.True(MmtpPacket.TryParse(again.ToBytes(), out var back, out _));
        Assert.Equal(again with { Payload = back.Payload }, back);
        Assert.Equal(again.Payload, back.Payload);

        d[0] |= 0x40; // version 1
        Assert.False(MmtpPacket.TryParse(d, out _, out version));
        Assert.Equal(1, version);
    }

    [Fact]
    public void Signaling_payload_follows_b60_table_6_1()
    {
        // fragmentation_indicator 01, reserved, length_extension_flag 0, aggregation_flag 0, fragment_counter 2
        Assert.True(MmtpSignalingPayload.TryParse([0b01_0000_0_0, 2, 0xAB], out var p));
        Assert.Equal(MmtpSignalingPayload.First, p.Fragmentation);
        Assert.Equal(2, p.FragmentCounter);
        Assert.Equal(new byte[] { 0xAB }, Assert.Single(p.Messages));

        // Two aggregated messages with 16-bit lengths, then with 32-bit ones.
        Assert.True(MmtpSignalingPayload.TryParse([0b00_0000_0_1, 0, 0, 1, 0x11, 0, 2, 0x22, 0x33], out p));
        Assert.Equal(new byte[][] { [0x11], [0x22, 0x33] }, p.Messages);
        var aggregate = MmtpSignalingPayload.Aggregate([[1, 2, 3], [4]], longLengths: true);
        Assert.Equal(new byte[] { 0b00_0000_1_1, 0, 0, 0, 0, 3, 1, 2, 3, 0, 0, 0, 1, 4 }, aggregate);
        Assert.True(MmtpSignalingPayload.TryParse(aggregate, out p));
        Assert.True(p.LongLengths);
        Assert.Equal(new byte[][] { [1, 2, 3], [4] }, p.Messages);

        Assert.False(MmtpSignalingPayload.TryParse([0b00_0000_0_1, 0, 0, 5, 1], out _)); // length past the end
    }

    [Fact]
    public void Fragmented_messages_are_put_back_together_in_order_only()
    {
        var message = new byte[3000];
        new Random(4).NextBytes(message);
        var payloads = MmtpSignalingPayload.Split(message, 1000);
        Assert.Equal(3, payloads.Count);
        Assert.Equal(new byte[] { 0x40, 2 }, payloads[0][..2]);
        Assert.Equal(new byte[] { 0x80, 1 }, payloads[1][..2]);
        Assert.Equal(new byte[] { 0xC0, 0 }, payloads[2][..2]);

        var assembler = new MmtpMessageAssembler();
        List<byte[]> Feed(IEnumerable<(byte[] Payload, uint Seq)> parts) => parts.SelectMany(x =>
        {
            Assert.True(MmtpSignalingPayload.TryParse(x.Payload, out var sp));
            return assembler.Push("s", new MmtpPacket(0, false, 2, 0, 0, x.Seq, null, x.Payload), sp);
        }).ToList();

        Assert.Equal(message, Assert.Single(Feed(payloads.Select((p, i) => (p, (uint)(uint.MaxValue - 1 + i))))));
        Assert.Empty(Feed([(payloads[0], 10), (payloads[2], 12)])); // middle one lost
        Assert.Empty(Feed([(payloads[0], 20), (payloads[1], 21), (payloads[1], 22)])); // repeated
        Assert.Equal(2, assembler.Dropped);
        Assert.Equal(message, Assert.Single(Feed(payloads.Select((p, i) => (p, (uint)(30 + i))))));
    }

    [Fact]
    public void Message_lengths_are_16_or_32_bits_by_message_id()
    {
        var pa = MmtMessage.Pa(3, [0x80, 1, 0, 0]);
        Assert.Equal(new byte[] { 0, 0, 3, 0, 0, 0, 9, 1, 0x80, 1, 0, 4, 0x80, 1, 0, 0 }, pa.ToBytes());
        var mpt = new MmtMessage(0x0011, 2, [9]);
        Assert.Equal(new byte[] { 0, 0x11, 2, 0, 1, 9 }, mpt.ToBytes());
        var ma3 = new MmtMessage(MmtMessage.Ma3Message, 2, [9]);
        Assert.Equal(new byte[] { 0x81, 0, 2, 0, 0, 0, 1, 9 }, ma3.ToBytes());

        Assert.True(MmtMessage.TryParse([.. mpt.ToBytes(), 0xFF], out var back, out int used));
        Assert.Equal(6, used);
        Assert.Equal(mpt.Payload, back.Payload);
        Assert.False(MmtMessage.TryParse(mpt.ToBytes()[..5], out _, out _));

        var signed = MmtMessage.Sign(ma3, 7, new byte[40]);
        Assert.Equal(MmtMessage.SignedMessage, signed.MessageId);
        var (instance, signature) = signed.Unsign();
        Assert.Equal(40, signature);
        Assert.Equal(ma3.Payload, instance.Payload);
        Assert.Equal(MmtMessage.Ma3Message, instance.MessageId);

        var (id, version, table) = Assert.Single(pa.PaTables());
        Assert.Equal((0x80, 1), (id, version));
        Assert.Equal(new byte[] { 0x80, 1, 0, 0 }, table);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mp_table_round_trips_with_either_asset_id_length(bool shortIds)
    {
        var mpt = MmtpSamples.Mpt(4);
        var bytes = mpt.ToBytes(shortIds);
        var back = MmtPackageTable.Parse(bytes);
        Assert.Equal(shortIds, back.ShortAssetIds);
        Assert.Equal(MmtPackageTable.CompleteTable, back.TableId);
        Assert.Equal(4, back.Version);
        Assert.Equal("ktst2-pkg", back.PackageId);
        Assert.Equal(mpt.Assets.Select(a => (a.AssetType, a.AssetId, a.PacketId)), back.Assets.Select(a => (a.AssetType, a.AssetId, a.PacketId)));
        Assert.Equal(mpt.Assets[2].Locations, back.Assets[2].Locations);
        Assert.Equal("URL https://ktst.example/a-spa", back.Assets[3].Locations[0].ToString());
    }

    [Fact]
    public void Mp_table_bytes_follow_b60_table_7_6()
    {
        byte[] d =
        [
            0x20, 1, 0, 27,          // table_id, version, length
            0b111111_00,             // reserved, MPT_mode 0
            2, (byte)'p', (byte)'k', // MMT_package_id
            0, 0,                    // MPT_descriptors_length
            1,                       // number_of_assets
            0,                       // identifier_type
            0, 0, 0, 0,              // asset_id_scheme
            1, (byte)'v',            // asset_id_length (8-bit, as B60 has it), asset_id
            (byte)'h', (byte)'e', (byte)'v', (byte)'1', // asset_type
            0b1111111_0,             // reserved, asset_clock_relation_flag
            1, 0x00, 0x01, 0x00,     // location_count, location_type 0, packet_id 0x0100
            0, 2, 0xAA, 0xBB,        // asset_descriptors_length, bytes
        ];
        var t = MmtPackageTable.Parse(d);
        Assert.True(t.ShortAssetIds);
        Assert.Equal("pk", t.PackageId);
        var a = Assert.Single(t.Assets);
        Assert.Equal(("v", "hev1", 0x100, 2), (a.AssetId, a.AssetType, a.PacketId!.Value, a.DescriptorBytes));

        d[^9] = 1; // asset_clock_relation_flag: B60 does not give the fields after it
        Assert.Throws<FormatException>(() => MmtPackageTable.Parse(d));
    }

    [Fact]
    public void Ma3_message_bytes_follow_a331_table_7_9()
    {
        byte[] payload =
        [
            0x13, 0x8A, // service_id 5002
            0x00, 0x01, // atsc3_message_content_type: USBD
            5,          // atsc3_message_content_version
            0x01,       // atsc3_message_content_compression: none
            3, (byte)'u', (byte)'r', (byte)'i',
            0, 0, 0, 2, (byte)'<', (byte)'>',
            0xFF,       // reserved
        ];
        var m = Ma3Content.Parse(payload);
        Assert.Equal((5002, Ma3Content.Usbd, 5, "uri", "<>"), (m.ServiceId, m.ContentType, m.ContentVersion, m.Uri, m.Text()));
        Assert.Equal("USBD", m.Name);

        var gz = Ma3Content.FromText(5002, Ma3Content.Mpd, 1, "<MPD/>", "mpd", gzip: true);
        var back = Ma3Content.Parse(gz.ToMessage(0).Payload);
        Assert.Equal(Ma3Content.Gzip, back.Compression);
        Assert.Equal("<MPD/>", back.Text());
        Assert.Throws<FormatException>(() => (back with { Compression = 3 }).Text());
    }

    [Fact]
    public void Receiver_reads_an_mmtp_services_signalling()
    {
        var receiver = new MmtSlsReceiver();
        receiver.Services(SlsSamples.Slt());
        Assert.Equal(new[] { (MmtpSamples.Address.ToString(), MmtpSamples.Port) }, receiver.Sessions);

        var updates = MmtpSamples.Datagrams(1).SelectMany(receiver.Push).ToList();
        Assert.All(updates, u => Assert.Equal(5002, u.Service.ServiceId));
        Assert.Equal(4, updates.Count(u => u.Changed)); // MPT, USBD, MPD, HELD
        Assert.True(receiver.MediaPackets > 0);
        Assert.Equal(0, receiver.BadMessages);

        var state = updates[^1].State;
        Assert.True(state.Signed);
        Assert.Equal("ktst2-pkg", state.Signaling.Usbd!.MmtPackageId);
        Assert.Equal(3, state.Signaling.Usbd.Components!.Count);
        Assert.Equal("ktst2-pkg", state.Mpt!.PackageId);
        Assert.Equal(4, state.Mpt.Assets.Count);
        Assert.Equal(2, state.Signaling.Mpd!.Components.Count);
        Assert.Single(state.Signaling.Apps!);
        Assert.True(state.Protected);

        // The carousel again: nothing new.
        Assert.DoesNotContain(MmtpSamples.Datagrams(1).SelectMany(receiver.Push), u => u.Changed);
        // A new MPD version is a change.
        Assert.Contains(MmtpSamples.Datagrams(2).SelectMany(receiver.Push), u => u.Changed && u.Trigger.StartsWith("MPD"));

        var message = MmtSlsReceiver.ToMessage(updates[^1], DateTimeOffset.UnixEpoch, 557e6, "test");
        Assert.StartsWith("ATSC 3.0 SLS (MMTP), 7.2 KTST Two: video HEVC 1280x720", message.Summary);
        Assert.EndsWith("(protected)", message.Summary);
        Assert.Contains(message.Fields, f => f.Key == "Asset 1" && f.Value.Contains("packet_id 0x0100") && f.Value.Contains("HEVC"));
        Assert.Contains(message.Fields, f => f.Key == "Asset 3" && f.Value.Contains("PROTECTED"));
        Assert.Contains(message.Fields, f => f.Key == "MMT component 3" && f.Value.Contains("dialog") && f.Value.Contains("PROTECTED"));
        Assert.Contains(message.Fields, f => f.Key == "SLS messages" && f.Value.Contains("signed (signature not checked)"));
    }

    [Fact]
    public void Receiver_reads_mpts_in_pa_messages_and_skips_other_services_and_versions()
    {
        var receiver = new MmtSlsReceiver();
        receiver.Services(SlsSamples.Slt());
        var pa = MmtMessage.Pa(0, MmtpSamples.Mpt(1).ToBytes(shortIds: true));
        var other = Ma3Content.FromText(4242, Ma3Content.Usbd, 0, "<x/>").ToMessage(0);
        uint seq = 0;
        UdpDatagram Packet(MmtMessage m) => MmtpSamples.Datagram(new MmtpPacket(0, false, 2, 0, 0, seq++, null, [0, 0, .. m.ToBytes()]).ToBytes());

        var update = Assert.Single(receiver.Push(Packet(pa)));
        Assert.True(update.Changed);
        Assert.True(update.State.Mpt!.ShortAssetIds);
        Assert.Empty(receiver.Push(Packet(other)));

        var v1 = new MmtpPacket(0, false, 2, 0, 0, seq++, null, [0, 0, .. pa.ToBytes()]).ToBytes();
        v1[0] |= 0x40;
        Assert.Empty(receiver.Push(MmtpSamples.Datagram(v1)));
        Assert.Equal(1, receiver.OtherVersionPackets);
        Assert.Empty(receiver.Push(MmtpSamples.Datagram(new MmtpPacket(0, false, 2, 0, 0, seq++, null, [0, 0, .. pa.ToBytes()]).ToBytes()) with { DestinationPort = 6000 }));
    }
}

/// <summary>An MMTP Service's signalling as a broadcaster would send it (Service 5002 of <see cref="SlsSamples.Slt"/>).</summary>
internal static class MmtpSamples
{
    public static readonly IPAddress Source = IPAddress.Parse("172.16.200.2");
    public static readonly IPAddress Address = IPAddress.Parse("239.255.10.2");
    public const int Port = 5000;

    public static MmtPackageTable Mpt(int version) => new(MmtPackageTable.CompleteTable, version, 0, "ktst2-pkg",
    [
        new MmtAsset(0, 0, "urn:ktst:v1", "hev1", [new MmtLocation(0x00, PacketId: 0x100)], 0),
        new MmtAsset(0, 0, "urn:ktst:a-eng", "ac-4", [new MmtLocation(0x00, PacketId: 0x200)], 0),
        new MmtAsset(0, 0, "urn:ktst:a-spa", "ac-4", [new MmtLocation(0x01, 0x201, "172.16.200.2", "239.255.10.3", 5004)], 0),
        new MmtAsset(0, 0, "urn:ktst:a-spa-bb", "ac-4", [new MmtLocation(0x05, Url: "https://ktst.example/a-spa")], 0),
    ], false);

    public const string Usbd = """
        <?xml version="1.0" encoding="UTF-8"?>
        <BundleDescriptionMMT xmlns="tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/MMTUSD/1.0/">
          <UserServiceDescription serviceId="5002">
            <Name lang="en">KTST Two</Name>
            <Channel serviceIcon="https://ktst.example/icon.png"/>
            <MPUComponent mmtPackageId="ktst2-pkg"/>
            <ComponentInfo componentType="1" componentRole="0" componentId="urn:ktst:v1"/>
            <ComponentInfo componentType="0" componentRole="0" componentId="urn:ktst:a-eng" componentName="English"/>
            <ComponentInfo componentType="0" componentRole="2" componentProtectedFlag="true" componentId="urn:ktst:a-spa" componentName="Spanish"/>
          </UserServiceDescription>
        </BundleDescriptionMMT>
        """;

    public static string Mpd(int version) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="dynamic" profiles="urn:mpeg:dash:profile:isoff-live:2011" id="v{version}">
          <Period id="P0">
            <AdaptationSet contentType="video" mimeType="video/mp4">
              <Representation id="urn:ktst:v1" codecs="hev1.2.4.L120.90" bandwidth="4000000" width="1280" height="720" frameRate="60"/>
            </AdaptationSet>
            <AdaptationSet contentType="audio" mimeType="audio/mp4" lang="eng">
              <Representation id="urn:ktst:a-eng" codecs="ac-4.02.01.00" bandwidth="96000" audioSamplingRate="48000"/>
            </AdaptationSet>
          </Period>
          <!-- {new string('x', 200)} -->
        </MPD>
        """;

    public const string Held = """
        <?xml version="1.0" encoding="UTF-8"?>
        <HELD xmlns="tag:atsc.org,2016:XMLSchemas/ATSC3/AppSignaling/HELD/1.0/">
          <HTMLEntryPackage appContextId="tag:ktst.example,2026:two" bcastEntryPageUrl="app/index.html"/>
        </HELD>
        """;

    public static UdpDatagram Datagram(byte[] payload) => new(Source, Address, 49152, Port, payload);

    /// <summary>
    /// One carousel of the Service's signalling: an MPT message, the USBD signed, the MPD (gzip'd and
    /// split over packets, unless it fits), the HELD, and media packets in between.
    /// </summary>
    public static List<UdpDatagram> Datagrams(int mpdVersion)
    {
        var messages = new List<MmtMessage>
        {
            new(0x0011, 1, Mpt(1).ToBytes()),
            MmtMessage.Sign(Ma3Content.FromText(5002, Ma3Content.Usbd, 1, Usbd).ToMessage(1), 1, new byte[64]),
            Ma3Content.FromText(5002, Ma3Content.Mpd, mpdVersion, Mpd(mpdVersion), "mpd.xml", gzip: false).ToMessage(mpdVersion),
            Ma3Content.FromText(5002, Ma3Content.Held, 1, Held, gzip: true).ToMessage(1),
        };
        var output = new List<UdpDatagram>();
        uint seq = 1000, mediaSeq = 0;
        var media = new byte[300];
        new Random(mpdVersion).NextBytes(media);
        foreach (var m in messages)
        {
            foreach (var payload in MmtpSignalingPayload.Split(m.ToBytes(), 600))
                output.Add(Datagram(new MmtpPacket(0, false, MmtpPacket.SignalingPayload, 0, 0, seq++, null, payload).ToBytes()));
            // Media of the video asset, which the receiver must never open.
            output.Add(Datagram(new MmtpPacket(0, true, MmtpPacket.MpuPayload, 0x100, 0, mediaSeq++, null, media).ToBytes()));
        }
        return output;
    }
}
