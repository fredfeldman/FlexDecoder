using System.Net;
using System.Text;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>Stage 4: ROUTE packets, delivery objects, SLS packages and fragments, the LMT and the SLS receiver.</summary>
public sealed class SlsTests
{
    [Fact]
    public void Lct_packets_round_trip_with_both_transfer_length_headers()
    {
        var payload = Encoding.ASCII.GetBytes("hello route");
        foreach (long length in new long[] { 11, 1L << 30 })
        {
            Assert.True(LctPacket.TryParse(LctPacket.Build(3, 0, 0x80070003, 1234, payload, length, closeObject: true), out var p));
            Assert.Equal(3, p.Codepoint);
            Assert.Equal(0, p.Tsi);
            Assert.Equal(0x80070003, p.Toi);
            Assert.Equal(length, p.TransferLength);
            Assert.Equal(1234, p.StartOffset);
            Assert.True(p.CloseObject);
            Assert.Equal(payload, p.Payload);
        }
    }

    [Fact]
    public void Lct_header_follows_the_rfc_5651_layout()
    {
        var bytes = LctPacket.Build(1, 7, 9, 0, [1, 2, 3], 3, closeObject: false);
        Assert.Equal(0x12, bytes[0]);   // V = 1, C = 0, PSI = 10 (source packet)
        Assert.Equal(0xA0, bytes[1]);   // S = 1, O = 01, H = 0, A = B = 0
        Assert.Equal(5, bytes[2]);      // 20 header bytes
        Assert.Equal(LctPacket.ExtTol24, bytes[16]);

        // An EXT_FTI (HET 64) carrying the transfer length, with C = 1 (64-bit CCI) and a 16-bit half-word TSI/TOI.
        var fti = new byte[]
        {
            0x14, 0x90, 9, 1,                     // C = 1, S = 1, O = 0, H = 1, 36 header bytes
            0, 0, 0, 0, 0, 0, 0, 0,               // 64-bit CCI
            0, 0, 0, 0, 0, 7,                     // 48-bit TSI
            0, 9,                                 // 16-bit TOI
            64, 4, 0, 0, 0, 0, 0, 42, 0, 0, 0, 0, 0, 0, 0, 0, // EXT_FTI: transfer length 42
            0, 0, 0, 0,                           // start_offset
            0xAA,
        };
        Assert.True(LctPacket.TryParse(fti, out var p));
        Assert.Equal(7, p.Tsi);
        Assert.Equal(9, p.Toi);
        Assert.Equal(42, p.TransferLength);
        Assert.Equal([0xAA], p.Payload);
    }

    [Fact]
    public void Objects_come_together_out_of_order_and_repeats_are_harmless()
    {
        var obj = new byte[5000];
        new Random(1).NextBytes(obj);
        var packets = LctPacket.Split(3, 0, 0x10001, obj, 700).Select(b => { LctPacket.TryParse(b, out var p); return p; }).ToList();
        var assembler = new RouteObjectAssembler();
        byte[]? done = null;
        foreach (int i in new[] { 3, 0, 7, 5, 1, 1, 6, 4, 2 })
            done ??= assembler.Push("s", packets[i]);
        Assert.Equal(obj, done);
        Assert.Null(assembler.Push("s", packets[0])); // starts over
    }

    [Fact]
    public void An_object_with_a_hole_is_not_given_out()
    {
        var packets = LctPacket.Split(3, 0, 5, new byte[3000], 1000).Select(b => { LctPacket.TryParse(b, out var p); return p; }).ToList();
        var assembler = new RouteObjectAssembler();
        Assert.Null(assembler.Push("s", packets[0]));
        Assert.Null(assembler.Push("s", packets[2]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Packages_open_with_their_envelope_and_fragments(bool gzip)
    {
        long toi = SlsPackage.ToiFor(gzip, usbd: true, stsid: true, mpd: true, held: true, version: 3);
        if (gzip)
            Assert.Equal(0x80470003, toi); // A/331 Annex C's example
        var package = SlsPackage.Parse(toi, SlsPackage.Build(SlsSamples.Fragments(), 3, gzip));
        Assert.Null(package.Error);
        Assert.Equal("USBD, S-TSID, MPD, HELD", package.Contents);
        Assert.Equal(3, package.Version);
        Assert.Equal(4, package.Envelope.Count);
        Assert.Equal(["usbd.xml", "stsid.xml", "mpd.xml", "held.xml"], package.Fragments.Select(f => f.Location));
        Assert.Equal("application/route-s-tsid+xml", package.Fragments[1].ContentType);
    }

    [Fact]
    public void A_package_with_no_outer_headers_and_a_signed_one_both_open()
    {
        var text = Encoding.UTF8.GetString(SlsPackage.Build(SlsSamples.Fragments(), 1, gzip: false));
        var bare = text[(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        Assert.Equal(4, SlsPackage.Parse(0x70001, Encoding.UTF8.GetBytes(bare)).Fragments.Count);

        var signed = "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; boundary=\"outer\"\r\n\r\n"
            + "--outer\r\n" + text + "\r\n--outer\r\nContent-Type: application/pkcs7-signature\r\n\r\nAAAA\r\n--outer--\r\n";
        var package = SlsPackage.Parse(0x70001, Encoding.UTF8.GetBytes(signed));
        Assert.True(package.Signed);
        Assert.Equal(4, package.Fragments.Count);
    }

    [Fact]
    public void Fragments_say_what_the_service_carries()
    {
        var sig = ServiceSignaling.Read(SlsPackage.Parse(0x470001, SlsPackage.Build(SlsSamples.Fragments(), 1, gzip: false)));
        Assert.Empty(sig.Errors);
        Assert.Equal(5001, sig.Usbd!.ServiceId);
        Assert.Equal(("en", "KTST Test Channel"), sig.Usbd.Names[0]);
        Assert.Equal(3, sig.Sessions![0].Channels.Count);
        Assert.Equal("video", sig.Sessions[0].Channels[0].ContentType);
        Assert.True(sig.Sessions[0].Channels[0].RealTime);
        Assert.Equal(3, sig.Mpd!.Components.Count);
        var video = sig.Mpd.Components[0];
        Assert.Equal("video", video.Kind);
        Assert.Equal(1920, video.Representations[0].Width);
        Assert.False(video.Protected);
        Assert.True(sig.Mpd.Components[2].Protected);
        Assert.True(sig.Protected);
        Assert.Equal("tag:ktst.example,2026:app", sig.Apps![0].AppContextId);
    }

    [Fact]
    public void Link_mapping_table_round_trips()
    {
        var lmt = new LinkMappingTable([
            new(1, IPAddress.Parse("172.16.200.1"), IPAddress.Parse("239.255.10.1"), 49152, 5000, null, null),
            new(1, IPAddress.Parse("172.16.200.1"), IPAddress.Parse("239.255.10.2"), 49152, 5002, 3, null),
            new(2, IPAddress.Parse("172.16.200.1"), IPAddress.Parse("239.255.10.3"), 49152, 5004, null, 7),
        ]);
        Assert.True(LinkMappingTable.TryParse(lmt.ToBytes(), out var back));
        Assert.Equal(lmt.Mappings, back.Mappings);
    }

    [Fact]
    public void Receiver_reads_the_sls_of_route_services_and_reports_protection()
    {
        var receiver = new SlsReceiver();
        receiver.Services(SlsSamples.Slt());
        Assert.Single(receiver.MmtpServices);
        var received = new List<SlsReception>();
        foreach (var datagram in SlsSamples.Datagrams(version: 1))
            received.AddRange(receiver.Push(datagram));
        var r = Assert.Single(received);
        Assert.True(r.Changed);
        Assert.Equal(5001, r.Service.ServiceId);

        var message = SlsReceiver.ToMessage(r, DateTimeOffset.UnixEpoch, 557e6, "test");
        Assert.StartsWith("ATSC 3.0 SLS, 7.1 KTST Test Channel: video HEVC 1920x1080; audio AC-4 eng; audio AC-4 spa; 1 app (protected)", message.Summary);
        var fields = message.Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.Contains("never decrypted", fields["Protection"]);
        Assert.Contains("PROTECTED (urn:uuid:", fields["Component 3"]);

        // The same package again is not a change; a new version is.
        Assert.False(SlsSamples.Datagrams(version: 1).SelectMany(receiver.Push).Single().Changed);
        Assert.True(SlsSamples.Datagrams(version: 2).SelectMany(receiver.Push).Single().Changed);
    }

    [Fact]
    public void Sls_comes_through_its_own_plp_found_from_the_lmt()
    {
        var run = PlpFrames.Run(PlpFrames.Services(), 2, seed: 61);
        Assert.Equal(0, run.FailedBlocks);
        Assert.Contains(run.Tables, t => t.Slt is not null);
        Assert.Contains(run.Sls, r => r.Service.ServiceId == 5001 && r.Signaling.Mpd?.Components.Count == 3);
        Assert.Contains(run.Mmt, r => r.Service.ServiceId == 5002 && r.State.Mpt?.Assets.Count == 4 && r.State.Signaling.Usbd is not null);
    }

    [Theory]
    [InlineData(6_912_000)]
    [InlineData(8_000_000)]
    public void Channel_decoder_reports_sls_of_route_and_mmtp_services(double rate)
    {
        var signal = PlpFrames.Signal(PlpFrames.Services(), 5, seed: 62);
        var iq = new float[2 * (signal.Length + 200_000)];
        for (int i = 0; i < signal.Length; i++)
        {
            iq[2 * (i + 100_000)] = (float)signal[i].Real;
            iq[(2 * (i + 100_000)) + 1] = (float)signal[i].Imaginary;
        }
        iq = TestSignal.AddNoise(TestSignal.Resample(TestSignal.Shift(iq, 2_100, 6_912_000), 6_912_000, rate), 25, 63);

        // No real-time limit: on a slow or busy machine it would skip the FEC Blocks this test needs.
        var mode = new Atsc3DecoderMode { PlpDecodeShare = 0 };
        var sls = new List<Atsc3SlsReception>();
        mode.SlsDecoded += (_, r) => sls.Add(r);
        var mmt = new List<Atsc3MmtSlsReception>();
        mode.MmtSlsDecoded += (_, r) => mmt.Add(r);
        var events = new List<FlexDecoder.Core.Decoding.DecodeEvent>();
        using (var decoder = mode.CreateDecoder(new FlexDecoder.Core.Decoding.ChannelContext(557e6, rate, "test", events.Add)))
        {
            for (int i = 0; i < iq.Length; i += 200_000)
                decoder.Process(iq.AsSpan(i, Math.Min(200_000, iq.Length - i)), DateTimeOffset.UnixEpoch);
        }

        Assert.Contains(sls, r => r.PlpId == 1 && r.Sls.Service.ServiceId == 5001);
        var messages = events.OfType<FlexDecoder.Core.Decoding.DecodedMessage>().ToList();
        var message = Assert.Single(messages, m => m.Summary.StartsWith("ATSC 3.0 SLS, "));
        Assert.EndsWith("(protected)", message.Summary);

        // The MMTP Service in the same PLP: reported once each time its signalling changed.
        Assert.Contains(mmt, r => r.PlpId == 1 && r.Sls.Service.ServiceId == 5002);
        var mmtMessages = messages.Where(m => m.Summary.StartsWith("ATSC 3.0 SLS (MMTP)")).ToList();
        Assert.InRange(mmtMessages.Count, 1, 4);
        Assert.StartsWith("ATSC 3.0 SLS (MMTP), 7.2 KTST Two: video HEVC 1280x720", mmtMessages[^1].Summary);
        Assert.EndsWith("(protected)", mmtMessages[^1].Summary);
        Assert.DoesNotContain(events.OfType<FlexDecoder.Core.Decoding.DecoderStatus>(), e => e.Text.Contains("MMTP"));
    }

    [Fact]
    public void Receiver_ignores_other_sessions_and_the_fdt()
    {
        var receiver = new SlsReceiver();
        receiver.Services(SlsSamples.Slt());
        var fdt = new UdpDatagram(SlsSamples.Source, SlsSamples.SlsAddress, 49152, SlsSamples.SlsPort,
            LctPacket.Build(1, 0, 0, 0, Encoding.ASCII.GetBytes("<FDT-Instance/>"), 15, true));
        var elsewhere = SlsSamples.Datagrams(1).Select(d => d with { DestinationPort = 6000 });
        Assert.Empty(receiver.Push(fdt));
        Assert.Empty(elsewhere.SelectMany(receiver.Push));
    }
}

/// <summary>A Service's SLS as a ROUTE broadcaster would send it.</summary>
internal static class SlsSamples
{
    public static readonly IPAddress Source = IPAddress.Parse("172.16.200.1");
    public static readonly IPAddress SlsAddress = IPAddress.Parse("239.255.10.1");
    public const int SlsPort = 5000;

    public static ServiceListTable Slt() => new([0x1234],
    [
        new SltService(5001, 0, 1)
        {
            MajorChannelNo = 7, MinorChannelNo = 1, ShortServiceName = "KTST",
            Signaling = new SlsBootstrap(1, 1, 0, SlsAddress.ToString(), SlsPort, Source.ToString()),
        },
        new SltService(5002, 0, 1)
        {
            MajorChannelNo = 7, MinorChannelNo = 2, ShortServiceName = "KTST2",
            Signaling = new SlsBootstrap(2, 1, 0, "239.255.10.2", 5000, null),
        },
    ]);

    public static List<SlsFragment> Fragments() =>
    [
        new("application/route-usd+xml", "usbd.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <BundleDescriptionROUTE xmlns="tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/ROUTEUSD/1.0/">
              <UserServiceDescription serviceId="5001">
                <Name lang="en">KTST Test Channel</Name>
                <DeliveryMethod><BroadcastAppService><BasePattern>video-</BasePattern><BasePattern>audio-</BasePattern></BroadcastAppService></DeliveryMethod>
              </UserServiceDescription>
            </BundleDescriptionROUTE>
            """),
        new("application/route-s-tsid+xml", "stsid.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <S-TSID xmlns="tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/S-TSID/1.0/">
              <RS>
                <LS tsi="10" bw="8000"><SrcFlow rt="true"><ContentInfo><MediaInfo repId="v1" contentType="video"/></ContentInfo><Payload codePoint="128" formatId="1"/></SrcFlow></LS>
                <LS tsi="20"><SrcFlow rt="true"><ContentInfo><MediaInfo repId="a1" contentType="audio" lang="eng"/></ContentInfo><Payload codePoint="128" formatId="1"/></SrcFlow></LS>
                <LS tsi="30"><SrcFlow rt="true"><ContentInfo><MediaInfo repId="a2" contentType="audio" lang="spa"/></ContentInfo><Payload codePoint="128" formatId="1"/></SrcFlow></LS>
              </RS>
            </S-TSID>
            """),
        new("application/dash+xml", "mpd.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="dynamic" availabilityStartTime="2026-12-16T12:00:00Z" profiles="urn:mpeg:dash:profile:isoff-live:2011">
              <Period id="P0" start="PT0S">
                <AdaptationSet contentType="video" mimeType="video/mp4" segmentAlignment="true">
                  <Representation id="v1" codecs="hev1.2.4.L123.90" bandwidth="6000000" width="1920" height="1080" frameRate="60000/1001"/>
                </AdaptationSet>
                <AdaptationSet contentType="audio" mimeType="audio/mp4" lang="eng">
                  <Role schemeIdUri="urn:mpeg:dash:role:2011" value="main"/>
                  <Representation id="a1" codecs="ac-4.02.01.00" bandwidth="96000" audioSamplingRate="48000"/>
                </AdaptationSet>
                <AdaptationSet contentType="audio" mimeType="audio/mp4" lang="spa">
                  <ContentProtection schemeIdUri="urn:uuid:9a04f079-9840-4286-ab92-e65be0885f95"/>
                  <Representation id="a2" codecs="ac-4.02.01.00" bandwidth="96000" audioSamplingRate="48000"/>
                </AdaptationSet>
              </Period>
            </MPD>
            """),
        new("application/atsc-held+xml", "held.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <HELD xmlns="tag:atsc.org,2016:XMLSchemas/ATSC3/AppSignaling/HELD/1.0/">
              <HTMLEntryPackage appContextId="tag:ktst.example,2026:app" bcastEntryPackageUrl="app/package.mpk" bcastEntryPageUrl="app/index.html"/>
            </HELD>
            """),
    ];

    /// <summary>The package's ROUTE packets to the SLS session, as IPv4/UDP datagrams.</summary>
    public static List<UdpDatagram> Datagrams(int version, bool gzip = true)
    {
        long toi = SlsPackage.ToiFor(gzip, true, true, true, true, version);
        var obj = SlsPackage.Build(Fragments(), version, gzip);
        return LctPacket.Split(LctPacket.UnsignedPackage, 0, toi, obj, 600)
            .Select(p => new UdpDatagram(Source, SlsAddress, 49152, SlsPort, p)).ToList();
    }
}
