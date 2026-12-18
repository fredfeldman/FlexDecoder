using System.IO.Compression;
using System.Text;
using FlexDecoder.Modes.Acars;

namespace FlexDecoder.Modes.Acars.Tests;

/// <summary>MIAM: real A350 frames (airframes.io acars-message-documentation, label MA), and PDUs built here.</summary>
public class MiamTests
{
    // Three version 1 acks from HL8079.
    [Theory]
    [InlineData("T.0&HDeF/kAYq0K2\"hz7ck?4|", 83)]
    [InlineData("T.0&HDeF/kAYq0K2#kz#qb!E|", 127)]
    [InlineData("T.0&HDeF/kAYq0K2\"VzflE(B|", 74)]
    public void Version_1_ack(string text, int ackNumber)
    {
        var m = Miam.Parse(text)!;
        Assert.Equal(MiamFrameType.SingleTransfer, m.Frame);
        var c = m.Core!;
        Assert.Equal(1, c.Version);
        Assert.Equal(MiamPduType.Ack, c.Type);
        Assert.Null(c.HeaderError);
        Assert.Equal(".HL8079", c.AircraftId);
        Assert.Equal(ackNumber, c.AckMessageNumber);
        Assert.Equal("ack", c.TransferResultText);
    }

    // The first ACARS block of a deflated A350 report from D-AIXQ: the header is whole, the body is not.
    private const string FirstBlockOnly =
        "T12!<<0Q/jq9W8Q\\j?!'s.16q4/M?pXhn|D,X)n'/9p.9(pZZP5H&r3ZeV9]E*aUmXGkLlu\\Tpac\"Sa=-]Se]V_Etpp;B&n#qA(cgp]*>r@POB`;sJPP^h[m,QXOjk]08rI\"Pe8Q;d2h[?2Zae1Ip/pM_,]Y*[XVpdRbID'/E]:HTLl34F:Y-oC4Al&Uka_nShp5b_EH.#q/.[!pI1";

    [Fact]
    public void Version_1_data_received_in_part()
    {
        var c = Miam.Parse(FirstBlockOnly)!.Core!;
        Assert.Equal(1, c.Version);
        Assert.Equal(MiamPduType.Data, c.Type);
        Assert.Equal(".D-AIXQ", c.AircraftId);
        Assert.Equal(106, c.MessageNumber);
        Assert.True(c.AckRequired);
        Assert.Equal("deflate", c.CompressionText);
        Assert.Equal("H1", c.AcarsLabel);
        Assert.Equal("DF", c.AcarsSublabel);
        Assert.Contains("Message truncated", c.BodyErrors);
        Assert.StartsWith("A350,000077,1,1,TB000000/REP004", c.BodyText);
        Assert.Contains("KBOS EDDM,DLH425", c.BodyText);
    }

    [Fact]
    public void Not_miam()
    {
        Assert.Null(Miam.Parse(""));
        Assert.Null(Miam.Parse("Q0 some text"));
        Assert.Null(Miam.Parse("T32!<q`Z\\`&(Ilj#d:GdN")); // no header / body delimiter
        Assert.Null(Miam.Parse("T9x&HDeF|"));
    }

    [Fact]
    public void Version_2_deflated_data_with_crc()
    {
        const string message = "POSITION REPORT 52N 004W FL350\r\nAND SOME MORE TEXT TO COMPRESS COMPRESS COMPRESS";
        var text = "T" + V2Data(message, deflate: true, number: 5, ack: true, appType: 2, appId: "H1DFPA");
        var c = Miam.Parse(text)!.Core!;
        Assert.Equal(2, c.Version);
        Assert.Equal(MiamPduType.Data, c.Type);
        Assert.Empty(c.BodyErrors);
        Assert.Equal(5, c.MessageNumber);
        Assert.True(c.AckRequired);
        Assert.Equal("H1", c.AcarsLabel);
        Assert.Equal("DF", c.AcarsSublabel);
        Assert.Equal("PA", c.AcarsMfi);
        Assert.Equal(message, c.BodyText);
    }

    [Fact]
    public void Version_2_crc_mismatch_is_reported()
    {
        var text = "T" + V2Data("HELLO WORLD", deflate: false, number: 1, ack: false, appType: 0, appId: "H1", badCrc: true);
        var c = Miam.Parse(text)!.Core!;
        Assert.Equal("HELLO WORLD", c.BodyText);
        Assert.Contains("CRC check failed", c.BodyErrors);
    }

    [Fact]
    public void Crc32_matches_the_check_value()
    {
        // ARINC 665 CRC-32, inverted, is CRC-32/BZIP2: 0xFC891918 for "123456789".
        Assert.Equal(0xFC891918u, ~Miam.Crc32Arinc665("123456789"u8));
    }

    [Theory]
    [InlineData("F123000450261208153000", MiamFrameType.FileTransferRequest)]
    [InlineData("K1234010030", MiamFrameType.FileTransferAccept)]
    [InlineData("A1232", MiamFrameType.FileTransferAbort)]
    [InlineData("YFFF", MiamFrameType.Pause)]
    [InlineData("X123010030", MiamFrameType.Resume)]
    public void File_transfer_frames(string text, MiamFrameType frame)
    {
        var m = Miam.Parse(text);
        Assert.NotNull(m);
        Assert.Equal(frame, m.Frame);
    }

    [Fact]
    public void File_transfer_fields()
    {
        var f = Miam.Parse("F123000450261208153000")!;
        Assert.Equal(123, f.FileId);
        Assert.Equal(450, f.FileSize);
        Assert.Equal(new DateTime(2026, 12, 8, 15, 30, 0, DateTimeKind.Utc), f.CompleteUntil);

        var k = Miam.Parse("K123A010030")!;
        Assert.Equal(10, k.SegmentSize);
        Assert.Equal(10, k.OnGroundTempoSeconds);
        Assert.Equal(30, k.InFlightTempoSeconds);

        Assert.Equal("File transfer stopped by sender", Miam.Parse("A1232")!.AbortReasonText);
        Assert.True(Miam.Parse("YFFF")!.AllFiles);
    }

    [Fact]
    public void File_segments_join_into_a_core_pdu()
    {
        const string message = "A LONGER REPORT SENT AS A FILE IN THREE SEGMENTS, EACH IN ITS OWN ACARS MESSAGE.";
        var core = V2Data(message, deflate: true, number: 9, ack: false, appType: 1, appId: "H1DF");
        var parts = new[] { core[..20], core[20..40], core[40..] };
        var t0 = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var files = new MiamFileReassembler();

        var request = $"F042{core.Length:000000}261208235959";
        Assert.Null(files.Add(".D-AIXQ", Miam.Parse(request)!, request, t0));

        string? whole = null;
        foreach (var (i, part) in new[] { (1, parts[0]), (3, parts[2]), (2, parts[1]) })
        {
            var segment = $"S042{i:000}{part}";
            var frame = Miam.Parse(segment)!;
            Assert.Equal(MiamFrameType.FileSegment, frame.Frame);
            Assert.Null(frame.Core);
            whole ??= files.Add(".D-AIXQ", frame, segment, t0);
        }

        Assert.Equal(core, whole);
        var done = Miam.Parse("S042002" + parts[1], whole)!;
        Assert.True(done.FileComplete);
        Assert.Equal(message, done.Core!.BodyText);
    }

    [Fact]
    public void Segments_without_a_request_are_not_joined()
    {
        var files = new MiamFileReassembler();
        var s = "S001001abc";
        Assert.Null(files.Add(".N1", Miam.Parse(s)!, s, DateTimeOffset.UtcNow));
    }

    /// <summary>Builds a version 2 data PDU: padding counts, base85 header, '|', base85 body.</summary>
    private static string V2Data(string message, bool deflate, int number, bool ack, int appType, string appId, bool badCrc = false)
    {
        var data = Encoding.ASCII.GetBytes(message);
        var crc = Arinc622.Crc16Arinc(data) ^ (badCrc ? 1 : 0);
        var body = data;
        if (deflate)
        {
            var ms = new MemoryStream();
            using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                d.Write(data);
            }

            body = ms.ToArray();
        }

        var compression = deflate ? 1 : 0;
        var header = new List<byte>
        {
            0x02, // data, version 2
            (byte)((number << 1) | (ack ? 1 : 0)),
            (byte)(compression >> 2),
            (byte)(((compression & 3) << 6) | appType),
        };
        header.AddRange(Encoding.ASCII.GetBytes(appId));
        header.Add((byte)(crc >> 8));
        header.Add((byte)crc);
        var (h, hpad) = Base85([.. header]);
        var (b, bpad) = Base85(body);
        return $"{bpad}{hpad}{h}|{b}";
    }

    private static (string Text, int Padding) Base85(byte[] data)
    {
        var padding = (4 - data.Length % 4) % 4;
        var padded = data.Concat(new byte[padding]).ToArray();
        var sb = new StringBuilder();
        for (var i = 0; i < padded.Length; i += 4)
        {
            var v = (uint)((padded[i] << 24) | (padded[i + 1] << 16) | (padded[i + 2] << 8) | padded[i + 3]);
            var group = new char[5];
            for (var k = 4; k >= 0; k--)
            {
                group[k] = (char)('!' + v % 85);
                v /= 85;
            }

            sb.Append(group);
        }

        return (sb.ToString(), padding);
    }
}
