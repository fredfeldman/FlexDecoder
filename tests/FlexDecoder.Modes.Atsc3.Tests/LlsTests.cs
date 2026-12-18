using System.Net;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>LLS tables (A/331 §6) through the whole chain from Baseband Packets.</summary>
public sealed class LlsTests
{
    private static readonly ServiceListTable Slt = new([0x0A51], [
        new SltService(5001, 0, 1)
        {
            GlobalServiceId = "https://doi.org/10.5239/1111-2222",
            MajorChannelNo = 7, MinorChannelNo = 1, ShortServiceName = "KTST-HD",
            Signaling = new SlsBootstrap(1, 1, 0, "239.255.7.1", 5000, "172.16.200.1"),
        },
        new SltService(5002, 3, 1)
        {
            MajorChannelNo = 7, MinorChannelNo = 2, ShortServiceName = "KTST-PR", Protected = true,
            DrmSystemId = "urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed",
            Signaling = new SlsBootstrap(2, 1, 0, "239.255.7.2", 5002, null),
        },
        new SltService(5003, 0, 4) { Hidden = true, HideInGuide = true, Signaling = new SlsBootstrap(1, 1, 0, "239.255.7.3", 5003, null) },
    ]);

    private static readonly SystemTimeFragment Time = new(37)
    {
        UtcLocalOffset = TimeSpan.FromHours(-8), DsStatus = true, DsDayOfMonth = 1, DsHour = 2,
    };

    private static readonly AdvancedEmergencyAlertTable Aeat = new("T1", [
        new AeaMessage("KTST-2026-0042", "KTST", "public", "alert")
        {
            Priority = 4, Category = "WEATHER", Wakeup = true,
            Effective = new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero),
            Expires = new DateTimeOffset(2026, 12, 16, 20, 0, 0, TimeSpan.Zero),
            EventCode = new TaggedText("SAME", "TOR"),
            EventDescriptions = [new TaggedText("en-US", "Tornado Warning"), new TaggedText("es-US", "Aviso de tornado")],
            Locations = [new TaggedText("FIPS", "006037")],
            Texts = [new TaggedText("en-US", "Take shelter now.")],
            LiveMediaBsids = [0x0A51], LiveMediaServiceId = 5001,
        },
        new AeaMessage("KTST-2026-0043", "KTST", "public", "cancel") { RefAeaIds = ["KTST-2026-0040"] },
    ]);

    private static byte[] LlsIp(byte[] table, int id = 1) =>
        new UdpDatagram(IPAddress.Parse("172.16.200.1"), UdpDatagram.LlsAddress, 49152, UdpDatagram.LlsPort, table).ToIpv4(identification: id);

    private static List<byte[]> Stream(int packetLength, bool counter)
    {
        var alp = new List<byte[]>
        {
            // Other traffic first: a media datagram, a TS run and a link mapping table.
            Alp.Single(AlpPacketType.Ipv4, new UdpDatagram(IPAddress.Parse("172.16.200.1"), IPAddress.Parse("239.255.7.1"), 49152, 5000, LinkLayerTests.Bytes(1400, 1)).ToIpv4()),
            Alp.Single(AlpPacketType.LinkLayerSignaling, LinkLayerTests.Bytes(12, 2), signalingType: 1),
            Alp.Single(AlpPacketType.Ipv4, LlsIp(LlsTable.Build(LlsTable.SltId, 1, 1, 3, Slt.ToXml()))),
            Alp.Single(AlpPacketType.Ipv4, LlsIp(LlsTable.Build(LlsTable.SystemTimeId, 1, 1, 0, Time.ToXml()))),
        };
        // The AEAT is large enough to be segmented.
        var aeat = LlsIp(LlsTable.Build(LlsTable.AeatId, 1, 1, 9, Aeat.ToXml()));
        alp.AddRange(Alp.Segment(AlpPacketType.Ipv4, aeat, 200));
        // The SLT again, unchanged, concatenated with another datagram.
        alp.Add(Alp.Concatenate(AlpPacketType.Ipv4, [
            LlsIp(LlsTable.Build(LlsTable.SltId, 1, 1, 3, Slt.ToXml()), 2),
            new UdpDatagram(IPAddress.Parse("172.16.200.1"), IPAddress.Parse("239.255.7.2"), 49152, 5002, LinkLayerTests.Bytes(500, 3)).ToIpv4(),
        ]));
        return Alp.ToBasebandPackets(alp, packetLength, counter);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(789, true)]
    [InlineData(4209, false)]
    // Baseband Packet sizes: one small enough to split every ALP packet, and two larger ones.
    public void Slt_system_time_and_aeat_come_out_of_baseband_packets(int packetLength, bool counter)
    {
        var receiver = new LlsReceiver();
        var tables = Stream(packetLength, counter).SelectMany(b => receiver.Push(b)).ToList();

        Assert.Equal(4, tables.Count);
        Assert.Equal([LlsTable.SltId, LlsTable.SystemTimeId, LlsTable.AeatId, LlsTable.SltId], tables.Select(t => t.Table.TableId));
        Assert.Equal([true, true, true, false], tables.Select(t => t.Changed));
        Assert.All(tables, t => Assert.Null(t.Table.Error));
        Assert.Equal(0, receiver.DroppedAlpPackets);
        Assert.Equal(1, receiver.SignalingPackets);

        var slt = tables[0].Table.Slt!;
        Assert.Equal([0x0A51], slt.Bsids);
        Assert.Equal(Slt.Services, slt.Services);
        Assert.Equal(3, tables[0].Table.Version);
        Assert.Equal(1, tables[0].Table.GroupCount);

        Assert.Equal(Time, tables[1].Table.SystemTime);

        var aeat = tables[2].Table.Aeat!;
        Assert.Equal("T1", aeat.AeaTableId);
        Assert.Equal(2, aeat.Messages.Count);
        var alert = aeat.Messages[0];
        Assert.Equal(Aeat.Messages[0].EventDescriptions, alert.EventDescriptions);
        Assert.Equal(Aeat.Messages[0].Texts, alert.Texts);
        Assert.Equal(Aeat.Messages[0].Locations, alert.Locations);
        Assert.Equal(Aeat.Messages[0].EventCode, alert.EventCode);
        Assert.Equal(Aeat.Messages[0].Effective, alert.Effective);
        Assert.Equal(4, alert.Priority);
        Assert.True(alert.Wakeup);
        Assert.Equal(5001, alert.LiveMediaServiceId);
        Assert.Equal(["KTST-2026-0040"], aeat.Messages[1].RefAeaIds);
    }

    [Fact]
    public void A_namespaced_slt_written_by_hand_is_read()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <slt:SLT xmlns:slt="tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/SLT/1.0/" bsid="50 51">
              <slt:Service serviceId="1" globalServiceID="tag:example.com,2026:globalServiceID1" sltSvcSeqNum="12"
                  protected="false" majorChannelNo="50" minorChannelNo="1" serviceCategory="1" shortServiceName="WXYZ">
                <slt:SimulcastTSID>2049</slt:SimulcastTSID>
                <slt:BroadcastSvcSignaling slsProtocol="1" slsDestinationIpAddress="239.255.50.1" slsDestinationUdpPort="8000"/>
              </slt:Service>
              <slt:Service serviceId="2" sltSvcSeqNum="0" protected="1" majorChannelNo="50" minorChannelNo="2" serviceCategory="3" shortServiceName="APP"/>
            </slt:SLT>
            """;
        Assert.True(LlsTable.TryParse(LlsTable.Build(1, 0, 1, 0, xml), out var table));
        Assert.Null(table.Error);
        var slt = table.Slt!;
        Assert.Equal([50, 51], slt.Bsids);
        var s = slt.Services[0];
        Assert.Equal("50.1", s.ChannelNumber);
        Assert.Equal("WXYZ", s.ShortServiceName);
        Assert.Equal(2049, s.SimulcastTsid);
        Assert.Equal(12, s.SltSvcSeqNum);
        Assert.False(s.Protected);
        Assert.Equal("ROUTE 1.0 239.255.50.1:8000", s.Signaling!.ToString());
        Assert.True(slt.Services[1].Protected);
        Assert.Equal("App-based", slt.Services[1].CategoryName);
    }

    [Fact]
    public void Slt_message_lists_channels_and_says_protected_services_are_not_decoded()
    {
        Assert.True(LlsTable.TryParse(LlsTable.Build(1, 1, 1, 3, Slt.ToXml()), out var table));
        var message = LlsReceiver.ToMessage(table, DateTimeOffset.UnixEpoch, 177e6, "test");

        Assert.Equal("ATSC 3.0 SLT, BSID 2641: 7.1 KTST-HD, 7.2 KTST-PR (protected)", message.Summary);
        var fields = message.Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("3", fields["Services"]);
        Assert.Contains("ROUTE 1.0 172.16.200.1 → 239.255.7.1:5000", fields["Service 7.1"]);
        Assert.Contains("protected: one or more components are encrypted and are not decoded", fields["Service 7.2"]);
        Assert.Contains("MMTP", fields["Service 7.2"]);
        Assert.StartsWith("ESG, service id 5003", fields["Service id 5003"]);
        Assert.Contains("hidden", fields["Service id 5003"]);
        Assert.Equal(Slt.ToXml(), message.Raw);
    }

    [Fact]
    public void Aeat_and_system_time_messages()
    {
        Assert.True(LlsTable.TryParse(LlsTable.Build(4, 1, 1, 9, Aeat.ToXml()), out var aeat));
        var message = LlsReceiver.ToMessage(aeat, DateTimeOffset.UnixEpoch, 177e6, "test");
        Assert.Equal("ATSC 3.0 EMERGENCY ALERT: Tornado Warning from KTST (+1 more)", message.Summary);
        var fields = message.Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("4 maximum", fields["AEA 1 priority"]);
        Assert.Equal("SAME TOR", fields["AEA 1 event code"]);
        Assert.Equal("Take shelter now.", fields["AEA 1 text (en-US)"]);
        Assert.Equal("yes", fields["AEA 1 wake-up"]);
        Assert.Equal("cancel of KTST-2026-0040", fields["AEA 2 type"]);

        Assert.True(LlsTable.TryParse(LlsTable.Build(3, 1, 1, 0, Time.ToXml()), out var time));
        message = LlsReceiver.ToMessage(time, DateTimeOffset.UnixEpoch, 177e6, "test");
        Assert.Equal("ATSC 3.0 system time: TAI−UTC 37 s, station UTC−8:00, daylight saving on, change on day 1 at 02:00", message.Summary);
        Assert.Contains("-PT8H", time.Xml);
    }

    [Fact]
    public void Signed_multi_table_is_opened_and_its_signature_left_unchecked()
    {
        var bytes = LlsTable.BuildSignedMulti(2, 2, 5, [
            (LlsTable.SltId, 3, LlsTable.GzipBody(Slt.ToXml())),
            (LlsTable.SystemTimeId, 1, LlsTable.GzipBody(Time.ToXml())),
        ], signatureLength: 300);

        Assert.True(LlsTable.TryParse(bytes, out var table));
        Assert.Equal(LlsTable.SignedMultiTableId, table.TableId);
        Assert.Equal(2, table.GroupCount);
        Assert.Equal(300, table.SignatureLength);
        Assert.Equal(Slt.Services, table.Inner[0].Slt!.Services);
        Assert.Equal(3, table.Inner[0].Version);
        Assert.Equal(Time, table.Inner[1].SystemTime);

        var message = LlsReceiver.ToMessage(table, DateTimeOffset.UnixEpoch, 177e6, "test");
        Assert.StartsWith("ATSC 3.0 signed LLS: ATSC 3.0 SLT", message.Summary);
        Assert.Contains("not checked", message.Fields.Single(f => f.Key == "Signature").Value);
    }

    [Fact]
    public void Bad_bodies_are_reported_not_thrown()
    {
        Assert.True(LlsTable.TryParse([1, 0, 0, 0, 1, 2, 3, 4], out var notGzip));
        Assert.StartsWith("gzip", notGzip.Error);

        Assert.True(LlsTable.TryParse(LlsTable.Build(1, 0, 1, 0, "<SLT bsid='x'"), out var badXml));
        Assert.StartsWith("XML", badXml.Error);

        Assert.True(LlsTable.TryParse(LlsTable.Build(1, 0, 1, 0, "<!DOCTYPE x [<!ENTITY e 'boom'>]><SLT bsid='1'>&e;</SLT>"), out var dtd));
        Assert.StartsWith("XML", dtd.Error);

        Assert.True(LlsTable.TryParse(LlsTable.Build(1, 0, 1, 0, "<SLT bsid='1'>" + new string(' ', LlsTable.MaxXmlBytes) + "</SLT>"), out var bomb));
        Assert.Contains("inflates past", bomb.Error);

        Assert.True(LlsTable.TryParse(LlsTable.Build(3, 0, 1, 0, "<SLT bsid='1'/>"), out var wrongRoot));
        Assert.Contains("not SystemTime", wrongRoot.Error);

        Assert.False(LlsTable.TryParse([1, 0, 0], out _));
        Assert.True(LlsTable.TryParse([0x42, 0, 0, 0], out var unknown));
        Assert.Equal("table 0x42", unknown.TableName);

        // A message is still made for a table that failed.
        var message = LlsReceiver.ToMessage(badXml, DateTimeOffset.UnixEpoch, 0, "test");
        Assert.Contains(message.Fields, f => f.Key == "Error");
    }

    [Fact]
    public void Non_lls_datagrams_are_ignored()
    {
        var other = new UdpDatagram(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("239.255.7.1"), 1, UdpDatagram.LlsPort,
            LlsTable.Build(1, 0, 1, 0, Slt.ToXml())).ToIpv4();
        var receiver = new LlsReceiver();
        Assert.Empty(receiver.PushAlp(Alp.Single(AlpPacketType.Ipv4, other)));
        Assert.Equal(1, receiver.Ipv4Packets);
        Assert.Equal(0, receiver.LlsTables);
    }
}
