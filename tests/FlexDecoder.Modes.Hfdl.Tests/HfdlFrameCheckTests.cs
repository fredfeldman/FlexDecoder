namespace FlexDecoder.Modes.Hfdl.Tests;

public sealed class HfdlFrameCheckTests
{
    // Ground stations in the built-in directory (1–11, 13–17).
    private static bool Known(int id) => id is >= 1 and <= 17 and not 12;

    // Frames decoded from real 13.276 MHz recordings (December 2026), as the decoder returns them.
    public static TheoryData<string> RealFrames => new()
    {
        "070420000300313BF40DFFD1544E4F373039D61FF13CB32A650225840300000000A61D000000000355000000035F000100000006000000062751F70000000000000031",
        "07042800020031C7F40DFFD154414935363964DB1086C2F8650287840309001B009A1B000000000251000000065E000200000104000001043782AA0000000000000035",
        "0704440003002090791DFFFF0132AECEB6B634C1D61551B0B902D33837C154C1B0B3B638834D007F5BEF00000000000000000000000000000000000000000000000034",
        "07046D0001002B0E431DFFFF0132AECEB93432C1D615D3C13402D3B5B0C1C1D6B031B6B9B045C831343431B3B0D6C883D9C97F65690000000000000000000000000000",
        "0704F60004003191BC0DFFD14156413235362B990082C5CD6702CC840300001400187600000000078B000000059E00010000000B00000009274EC60000000000000032",
        "0704FF0004003834704FB0B0ECFFD5564F49333235236A61C2AD2B65841400F00700820008F0FF00830000F00700900000F007008F0000F00F00880000F00F0063F500",
        "10845F5600000000000000000000001F000000005012400100020100005012000000000000002010FE283FFEF100FEFEFEFEFEFE00344001008F060000990100430800",
        "1084605640010002010000501200000000000000201053F1130000000080123F0100000000001015FE3F3FFE00FEFEFEFEFEFEFE003440010091030010380000858C00",
        "9184251515021615EDE60DFFFF0132AE4543AD4FCEC4B5DF7F5883D8E67FC98F0DFFFF0132AEC7ADD6544FCDB0DF7F5883DAA07FC98F00000000000000000000000000",
        "9184F01515021615A9B70DFFFF0132AECE3432B6C1D634DF7F4683C2427FC98F0DFFFF0132AEC7ADD6544FCDB9DF7F578376727FC98F00000000000000000000000000",
        "A184FF130653131551131566643F05716206DAF60DFFFF0132AECEB9B932C1D632DF7FDA83E52E7FC98F0DFFFF0132AECEB5B637C1D637DF7FCB83045C7FC98F000000",
    };

    [Theory]
    [MemberData(nameof(RealFrames))]
    public void Real_frames_pass(string hex)
    {
        var frame = HfdlFrame.From(Convert.FromHexString(hex));
        Assert.True(frame.CrcOk);
        Assert.Null(HfdlFrameCheck.Problem(frame, Known));
    }

    [Fact]
    public void Test_frames_from_the_encoder_pass_in_every_mode()
    {
        foreach (var mode in HfdlPhy.ModeByShift.Values)
        {
            var frame = HfdlFrame.From(HfdlBurstEncoder.TestFrame(mode, new Random(1)));
            Assert.Null(HfdlFrameCheck.Problem(frame));
        }
    }

    /// <summary>Noise that passes the frame CRC by chance: random octets with the CRC made to match.</summary>
    internal static HfdlFrame ChanceCrcPass(HfdlMode mode, Random random)
    {
        while (true)
        {
            var octets = new byte[mode.EncoderBits / 8];
            random.NextBytes(octets);
            var probe = HfdlFrame.From(octets);
            var length = probe.Kind == HfdlFrameKind.Spdu ? HfdlFrame.SpduLength : probe.CheckedLength;
            if (length < 1 || length + 2 > octets.Length)
            {
                continue;
            }

            var crc = HfdlCoding.Crc16(octets.AsSpan(0, length));
            octets[length] = (byte)crc;
            octets[length + 1] = (byte)(crc >> 8);
            var frame = HfdlFrame.From(octets);
            if (frame.CrcOk)
            {
                return frame;
            }
        }
    }

    [Fact]
    public void Chance_crc_passes_are_almost_all_rejected()
    {
        var random = new Random(3);
        foreach (var mode in HfdlPhy.ModeByShift.Values)
        {
            var accepted = 0;
            const int tries = 20_000;
            for (var i = 0; i < tries; i++)
            {
                if (HfdlFrameCheck.Problem(ChanceCrcPass(mode, random), Known) is null)
                {
                    accepted++;
                }
            }

            // Mostly squitters at 300 bps, 1.8 s (no fill to check): about 1 in 900 lists only known stations.
            Assert.True(accepted < tries / 200, $"{mode}: {accepted} of {tries} accepted");
        }
    }
}
