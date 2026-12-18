using System.Text;
using FlexDecoder.Modes.Acars;
using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Hfdl.Tests;

public class MiamWiringTests
{
    private static AcarsMessage Down(string label, string text, string number = "M01A") =>
        new('2', ".HL8079", '!', label, '3', number, "KE0123", text, true, true);

    [Fact]
    public void Ma_message_summary_shows_miam()
    {
        var text = HfdlPduFormatter.Summary(Down("MA", "T.0&HDeF/kAYq0K2\"hz7ck?4|"));
        Assert.Contains("MIAM Single Transfer: v1 Ack of msg 83: ack", text);
    }

    [Fact]
    public void Plain_h1_text_is_not_miam()
    {
        Assert.Null(Down("H1", "#DFBTEXT REPORT").DecodeMiam());
        Assert.Null(Down("H1", "TEXT").DecodeMiam());
    }

    [Fact]
    public void File_transfer_is_joined_by_the_reassembler()
    {
        // A version 2 data PDU, uncompressed, CRC-16 over the message, split into two segments.
        var message = "FILE TRANSFER CONTENT";
        var data = Encoding.ASCII.GetBytes(message);
        var crc = Crc16(data);
        byte[] header = [0x02, 0x02, 0x00, 0x00, (byte)'M', (byte)'A', (byte)(crc >> 8), (byte)crc];
        var core = $"{Pad(data)}{Pad(header)}{B85(header)}|{B85(data)}";
        var t0 = DateTimeOffset.UtcNow;
        var r = new AcarsReassembler();

        Assert.Null(r.AddMiamFile(Down("MA", $"F007{core.Length:000000}301231235959", "M02A"), t0).MiamFile);
        Assert.Null(r.AddMiamFile(Down("MA", $"S007001{core[..15]}", "M03A"), t0).MiamFile);
        var last = r.AddMiamFile(Down("MA", $"S007002{core[15..]}", "M04A"), t0);

        Assert.Equal(core, last.MiamFile);
        var miam = last.DecodeMiam()!;
        Assert.True(miam.FileComplete);
        Assert.Equal(message, miam.Core!.BodyText);
        Assert.Empty(miam.Core.BodyErrors);
        Assert.Contains("FILE TRANSFER CONTENT", HfdlPduFormatter.Summary(last));
    }

    /// <summary>CRC-16/IBM-3740: MSB first, polynomial 0x1021, initial 0xFFFF.</summary>
    private static int Crc16(byte[] data)
    {
        var crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b << 8;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF;
            }
        }

        return crc;
    }

    private static int Pad(byte[] b) => (4 - b.Length % 4) % 4;

    private static string B85(byte[] data)
    {
        var padded = data.Concat(new byte[Pad(data)]).ToArray();
        var sb = new StringBuilder();
        for (var i = 0; i < padded.Length; i += 4)
        {
            var v = (uint)((padded[i] << 24) | (padded[i + 1] << 16) | (padded[i + 2] << 8) | padded[i + 3]);
            var g = new char[5];
            for (var k = 4; k >= 0; k--)
            {
                g[k] = (char)('!' + v % 85);
                v /= 85;
            }

            sb.Append(g);
        }

        return sb.ToString();
    }
}
