namespace FlexDecoder.Modes.Beacon406.Tests;

public class MessageTests
{
    private static string? Field(BeaconMessage m, string name) =>
        m.Fields.Where(f => f.Key == name).Select(f => f.Value).FirstOrDefault();

    private static UInt128 Word(BeaconBits m, int from, int to)
    {
        var w = UInt128.Zero;
        for (var i = from; i <= to; i++)
        {
            w = (w << 1) | (m[i] ? UInt128.One : UInt128.Zero);
        }

        return w;
    }

    private static void Near(double latitude, double longitude, BeaconMessage m, double within = 0.0006)
    {
        Assert.NotNull(m.Position);
        Assert.InRange(m.Position.Value.Latitude, latitude - within, latitude + within);
        Assert.InRange(m.Position.Value.Longitude, longitude - within, longitude + within);
    }

    [Fact]
    public void Codes_match_the_worked_examples_of_the_specification()
    {
        // C/S T.001 Annex B: figures B1 and B2.
        var m = BeaconBits.FromHex("56E68 04002 20200 96552 50");
        Assert.Equal((UInt128)0b001011001010101001001, BchCode.First.Encode(Word(m, 25, 85)) & 0x1FFFFF);
        Assert.Equal((UInt128)0b000101010001, BchCode.Second.Encode(0b10010101110000000000010111) & 0xFFF);
    }

    [Fact]
    public void Reads_the_short_message_of_the_specification()
    {
        var r = BeaconParser.Parse(BeaconBits.FromHex("56E68 04002 20200 96552 50"));
        Assert.Equal("ADCD00800440401", r.HexId);
        Assert.Equal((366, "USA"), (r.CountryCode, r.Country));
        Assert.Equal(("EPIRB", "Serial user, float-free"), (r.Kind, r.Protocol));
        Assert.Equal("121.5 MHz", Field(r, "Homing"));
        Assert.Equal("automatic or manual", Field(r, "Activation"));
        Assert.True(r.IsAlert);
        Assert.Null(r.Position);
    }

    /// <summary>Messages published by the dec406 project (MIT licence): one of its examples, and two it received off the air.</summary>
    [Fact]
    public void Reads_messages_made_by_others()
    {
        var elt = BeaconBits.FromHex("8E3301E2402B002BBA863609670908");
        Assert.Equal(0, BchCode.First.Correct(Word(elt, 25, 106))!.Value.Errors);
        Assert.Equal(0, BchCode.Second.Correct(Word(elt, 107, 144))!.Value.Errors);
        var r = BeaconParser.Parse(elt);
        Assert.Equal(("ELT", "France", "aircraft 01E240"), (r.Kind, r.Country, r.Identity));
        Near(42.9611, 1.3667, r);

        var tracking = BeaconBits.FromHex("8E39048D158AC01E3AA482856824CE");
        Assert.Equal(0, BchCode.First.Correct(Word(tracking, 25, 106))!.Value.Errors);
        Assert.Equal(0, BchCode.Second.Correct(Word(tracking, 107, 144))!.Value.Errors);
        r = BeaconParser.Parse(tracking);
        Assert.Equal(("ELT(DT)", "France", "aircraft 123456"), (r.Kind, r.Country, r.Identity));
        Near(42.9544, 1.3644, r);

        r = BeaconParser.Parse(BeaconBits.FromHex("CE3000000000000DBD0E4035213563"), secondFieldValid: false);
        Assert.Equal(("System beacon", "9C6000000000001"), (r.Kind, r.HexId));
        Assert.False(r.IsAlert);
        Assert.Null(Field(r, "Note"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Corrects_up_to_three_errors_in_the_first_field(int errors)
    {
        var random = new Random(errors);
        var word = Word(BeaconBits.FromHex("8E3301E2402B002BBA863609670908"), 25, 106);
        for (var t = 0; t < 200; t++)
        {
            var bad = word;
            foreach (var i in Enumerable.Range(0, 82).OrderBy(_ => random.Next()).Take(errors))
            {
                bad ^= UInt128.One << i;
            }

            Assert.Equal((word, errors), BchCode.First.Correct(bad));
        }
    }

    [Fact]
    public void Corrects_two_errors_in_the_second_field()
    {
        var word = Word(BeaconBits.FromHex("8E3301E2402B002BBA863609670908"), 107, 144);
        for (var i = 0; i < 38; i++)
        {
            for (var j = i + 1; j < 38; j++)
            {
                Assert.Equal((word, 2), BchCode.Second.Correct(word ^ (UInt128.One << i) ^ (UInt128.One << j)));
            }
        }
    }

    [Fact]
    public void Reads_maritime_user_with_nature_of_distress()
    {
        var m = BeaconBits.Create(false).Set(26, 26, 1).Set(27, 36, 227).Set(37, 39, 0b010).SetText(40, "123456").SetText(76, "0")
            .Set(84, 85, 1).Set(107, 108, 0b11).Set(109, 112, 0b0110).Seal();
        var r = BeaconParser.Parse(m);
        Assert.Equal(("EPIRB", "MMSI 227123456"), (r.Kind, r.Identity));
        Assert.Equal("sinking", Field(r, "Nature of distress"));

        var call = BeaconParser.Parse(BeaconBits.Create(false).Set(26, 26, 1).Set(27, 36, 232).Set(37, 39, 0b110).SetText(40, "MABC")
            .Set(64, 75, 0x12A).SetText(76, "1").Seal());
        Assert.Equal("call sign MABC12", call.Identity);
    }

    [Fact]
    public void Reads_aviation_user_with_position_to_four_minutes()
    {
        // The position is the one of the specification's Annex B2: 43°32′ N, 1°28′ E, from an internal receiver.
        var m = BeaconBits.Create(true).Set(26, 26, 1).Set(27, 36, 226).Set(37, 39, 0b001).SetText(40, " F-GABC")
            .Set(107, 132, 0b10010101110000000000010111).Seal();
        var r = BeaconParser.Parse(m);
        Assert.Equal(("ELT", "Aviation user-location", "aircraft F-GABC"), (r.Kind, r.Protocol, r.Identity));
        Near(43.5333, 1.4667, r);
        Assert.Equal("the beacon's own receiver", Field(r, "Position from"));
    }

    [Fact]
    public void Offsets_are_applied_to_the_magnitude_south_and_west()
    {
        // 33°45′ S less 2′04″, 151°15′ W plus 0′20″ (C/S T.001 A3.3.1).
        var m = BeaconBits.Create(true).Set(27, 36, 503).Set(37, 40, 0b0111).Set(41, 50, 200).Set(51, 64, 1234)
            .Set(65, 65, 1).Set(66, 74, 135).Set(75, 75, 1).Set(76, 85, 605)
            .Set(107, 112, 0b110111).Set(113, 122, 0b0_00010_0001).Set(123, 132, 0b1_00000_0101).Seal();
        var r = BeaconParser.Parse(m);
        Assert.Equal(("PLB", "Australia", "serial 1234"), (r.Kind, r.Country, r.Identity));
        Near(-(33.75 - (124 / 3600.0)), -(151.25 + (20 / 3600.0)), r, 1e-9);

        // Without the second field only the quarter degree is known.
        var coarse = BeaconParser.Parse(m, secondFieldValid: false);
        Near(-33.75, -151.25, coarse, 1e-9);
        Assert.True(coarse.ResolutionM > 10_000);
        Assert.NotNull(Field(coarse, "Note"));
        Assert.Equal(r.HexId, coarse.HexId);
    }

    [Fact]
    public void National_location_and_defaults()
    {
        var m = BeaconBits.Create(true).Set(27, 36, 316).Set(37, 40, 0b1010).Set(41, 58, 4321)
            .Set(60, 66, 48).Set(67, 71, 13).Set(72, 72, 1).Set(73, 80, 123).Set(81, 85, 11)
            .Set(107, 112, 0b110111).Set(113, 119, 0b1_01_0000).Set(120, 126, 0b0_00_1000).Seal();
        var r = BeaconParser.Parse(m);
        Near(48 + (27 / 60.0), -(123 + (22 / 60.0) - (32 / 3600.0)), r, 1e-9);

        var none = BeaconBits.Create(true).Set(27, 36, 316).Set(37, 40, 0b1010).Set(41, 58, 4321)
            .Set(59, 85, 0b0_1111111_00000_0_11111111_00000).Set(107, 112, 0b110111).Set(113, 119, 0b1_00_1111).Set(120, 126, 0b1_00_1111).Seal();
        var unknown = BeaconParser.Parse(none);
        Assert.Null(unknown.Position);
        Assert.Equal(r.HexId, unknown.HexId); // the identification does not move with the beacon
        Assert.Equal(none.U(26, 85).ToString("X15"), unknown.HexId);
        Assert.True(BeaconParser.IsPlausible(none));
    }

    [Fact]
    public void Return_link_service()
    {
        var m = BeaconBits.Create(true).Set(27, 36, 227).Set(37, 40, 0b1101).Set(41, 42, 0b01).Set(43, 52, 42).Set(53, 66, 99)
            .Set(68, 75, 87).Set(77, 85, 3).Set(107, 114, 0b11_10_10_01).Set(115, 123, 0b1_0010_0000).Set(124, 132, 0b0_0001_0000).Seal();
        var r = BeaconParser.Parse(m);
        Assert.Equal(("EPIRB", "1042"), (r.Kind, Field(r, "Type approval"))); // the specification's own example, TAC 1042
        Near(43.5 + (2 / 60.0), 1.5 - (1 / 60.0), r, 1e-9);
        Assert.Equal(("Galileo", "automatic"), (Field(r, "Return link provider"), Field(r, "Reply received")));
    }

    [Fact]
    public void Distress_tracking_cancellation_operator_and_test()
    {
        BeaconBits Elt() => BeaconBits.Create(true).Set(27, 36, 226).Set(37, 40, 0b1001).Set(43, 66, 0x3C6444);
        var cancel = BeaconParser.Parse(Elt().Set(67, 85, 0b1_11111010_1_111111010).Set(107, 114, 0b00111100)
            .Set(115, 123, 0b0_1111_0000).Set(124, 132, 0b0_1111_0000).Seal());
        Assert.True(cancel.IsCancellation);
        Assert.False(cancel.IsAlert);
        Assert.Null(cancel.Position);

        // The rotating field: no operator designator is sent as ZLR.
        var op = BeaconParser.Parse(Elt().Set(68, 75, 100).Set(77, 85, 20).Set(107, 114, 0b01_1110_00).Set(115, 132, 0b000_10001_01001_01010).Seal());
        Assert.Equal(("none (ZLR)", "above 10000 m"), (Field(op, "Aircraft operator"), Field(op, "Altitude")));
        Near(50, 10, op, 1e-9);
        Assert.Equal(cancel.HexId, op.HexId);

        Assert.False(BeaconParser.Parse(Elt().Set(43, 66, 0).Seal()).IsAlert);
    }

    [Fact]
    public void Tests_are_not_alerts()
    {
        Assert.Equal("self-test", BeaconParser.Parse(BeaconBits.FromHex("8E3301E2402B002BBA863609670908", selfTest: true)).Status);
        Assert.False(BeaconParser.Parse(BeaconBits.Create(false).Set(26, 26, 1).Set(27, 36, 227).Set(37, 39, 0b111).Seal()).IsAlert);
        Assert.False(BeaconParser.Parse(BeaconBits.Create(true).Set(27, 36, 227).Set(37, 40, 0b1110).Seal()).IsAlert);
        Assert.False(BeaconParser.Parse(BeaconBits.Create(true).Set(27, 36, 227).Set(37, 40, 0b1111).Seal()).IsAlert);
    }

    /// <summary>Whatever the bits, reading them must not throw: positions off the globe, unknown codes.</summary>
    [Fact]
    public void Reads_any_bits_without_failing()
    {
        var random = new Random(1);
        for (var t = 0; t < 20_000; t++)
        {
            var bits = Enumerable.Range(0, t % 2 == 0 ? 144 : 112).Select(_ => random.Next(2) == 1).ToArray();
            bits[24] = bits.Length == 144;
            var r = BeaconParser.Parse(new BeaconBits(bits), t % 3 != 0);
            Assert.Equal(15, r.HexId.Length);
            Assert.NotEmpty(r.Summary);
        }
    }
}
