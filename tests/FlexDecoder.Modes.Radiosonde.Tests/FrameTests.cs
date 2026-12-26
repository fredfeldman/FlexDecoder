namespace FlexDecoder.Modes.Radiosonde.Tests;

public class FrameTests
{
    /// <summary>
    /// Two frames received off the air, as published in the notes of the rs1729/RS project
    /// (rs41/rs41.txt), whitening off. The second is as received, with two bytes wrong.
    /// </summary>
    internal const string Standard =
        "8635f44093df1a602c87e0fa0521e8943d9cef4c7a67393f6d39fb546461f2111b6447ab79a746c80350cda5344157f8c0c12234f46902220f792816174b313933303239331a00000300000a00002f0007322ce53e31991abf12dada3eb68468c16755d51c7a2a15310216060245f302000d08a31607821e08bb210219060243f302000000000000000000000000000000220d7c1e0807d03cdc071fd81ddb19d70a8d0eb602b60cb518d40692ff00ff00ff001c277d59b8d83301ff0f881f0f38f4fe18b283038735ff000000003eb8ff4947201e6e3aff55415f13fc6e005440440cf100009e9f7406f85800832b631719d70010bebc172a8b00000000000000000000000000000000000000000000a48b7b15366181193ef05d07e1245b1be0f721f801f60804107b0b76110000000000000000000000000000000000ecc7";

    internal const string Extended =
        "8635f44093df1a608f9b1025bf8ec9e28ad68413c31788307e9881c5cb2f37f754fa09b711c5c39977ed8fbf22377b3e5e1cee59fc644b19f0792896134b343032303234341c00000100000c00007a0007320f00000000008920bac20000000000000092697a2ae9030226fd015de502363208522a075f330874040228fd015de502000000000000000000000000000000e7917c1e4d0750f1921703fb01f8068d1fd811f70bd604d50afa17f913d90c8b20f9a16a7d5921103501ff440000006c1f00cd977e059ab7009566fd191d1affd82fbf143fb8ff5277180991faff9ca1d10d441b01927bf211dd190190999f0553a1ff9120b10c3847ff06eeee0e571301a2c0891c000000cddd1a0882d10011167b153c154217941930005fc50b1eb9fde107d2050902115a537ea6ed343030313030303120313037393020202033312e37203036373520303334392030373030203132383636203630303520313339333120363031342031343038322035383830203738313420383032372031303039203930392039353631353632203935303839323220343238383339313633382032393335383636203539343238203335323439203636393920333738332034363837203637303120363930312037393939049a762d000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000f35a";

    [Fact]
    public void Reads_a_frame_off_the_air()
    {
        var blocks = Rs41Frame.Decode(Convert.FromHexString(Standard), [], out var corrected);
        Assert.NotNull(blocks);
        Assert.Equal(0, corrected);
        Assert.Equal([0x79, 0x7A, 0x7C, 0x7D, 0x7B, 0x76], blocks.Select(b => b.Type));

        var t = Rs41Telemetry.Parse(blocks)!;
        Assert.Equal(("K1930293", 5910, 2.6), (t.Serial, t.FrameNumber, t.BatteryVolts));
        Assert.Equal(8, t.Satellites);

        // The same notes give frame 5808 as 46.04934 N 16.13034 E, 32347 m at 12:36:12 GPS time
        // (16 s ahead of UTC), 102 frames and so 102 s before this one, on the way down.
        Assert.Equal(new DateTimeOffset(2014, 7, 7, 12, 36, 12, TimeSpan.Zero).AddSeconds(102 - 16), t.Time);
        Assert.InRange(t.Position!.Value.Latitude, 46.03, 46.07);
        Assert.InRange(t.Position.Value.Longitude, 16.10, 16.13);
        Assert.InRange((t.AltitudeM - 32347) / 102, t.ClimbMs * 1.2, t.ClimbMs * 0.9);
    }

    [Fact]
    public void Corrects_an_extended_frame_off_the_air()
    {
        var frame = Convert.FromHexString(Extended);
        Assert.Equal(518, frame.Length);
        Assert.True(Rs41Frame.IsExtended(frame));
        var blocks = Rs41Frame.Decode(frame, [], out var corrected);
        Assert.Equal(2, corrected);
        var t = Rs41Telemetry.Parse(blocks!)!;
        Assert.Equal(("K4020244", 5014), (t.Serial, t.FrameNumber));
        Assert.Equal(new DateTimeOffset(2015, 11, 5, 13, 51, 29, TimeSpan.Zero), t.Time);
        Assert.InRange(t.AltitudeM, 10_000, 10_050);
        Assert.StartsWith("40010001 10790", t.ExtraData);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Encoding_gives_back_the_same_frame(bool extended)
    {
        var frame = Convert.FromHexString(extended ? Extended : Standard);
        var blocks = Rs41Frame.Decode(frame, [], out _)!; // corrects it in place
        var made = Rs41Frame.Encode(blocks.Where(b => b.Type != 0x76), extended);
        Assert.Equal(Rs41Frame.Header.ToArray(), made[..8]);
        Rs41Frame.Whiten(made);
        Assert.Equal(frame, made);
    }

    [Fact]
    public void Corrects_twelve_bytes_in_each_codeword_and_more_when_told_where()
    {
        var random = new Random(1);
        var good = Convert.FromHexString(Standard);
        for (var t = 0; t < 40; t++)
        {
            // Twelve wrong in each: the most without help. Nine more in the first, known to be uncertain.
            var more = t % 2 == 0 ? 0 : 5;
            var bad = good.ToArray();
            var confidence = Enumerable.Range(0, bad.Length).Select(_ => 1 + random.NextSingle()).ToArray();
            for (var c = 0; c < 2; c++)
            {
                var places = Enumerable.Range(0, 24).Select(i => 8 + (24 * c) + i).Concat(Enumerable.Range(0, 132).Select(i => 56 + c + (2 * i)));
                foreach (var p in places.OrderBy(_ => random.Next()).Take(12 + more))
                {
                    bad[p] ^= (byte)random.Next(1, 256);
                    confidence[p] = more > 0 ? random.NextSingle() : confidence[p];
                }
            }

            Assert.NotNull(Rs41Frame.Decode(bad, confidence, out var corrected));
            Assert.Equal(good[8..], bad[8..]);
            Assert.Equal(24 + (2 * more), corrected);
        }
    }

    [Fact]
    public void Random_bytes_are_never_a_frame()
    {
        var random = new Random(2);
        for (var t = 0; t < 300; t++)
        {
            var bytes = new byte[320];
            random.NextBytes(bytes);
            Assert.Null(Rs41Frame.Decode(bytes, bytes.Select(b => (float)b).ToArray(), out _));
        }
    }
}
