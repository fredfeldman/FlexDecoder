namespace FlexDecoder.Modes.Ais.Tests;

public sealed class ParserTests
{
    private static AisMessage FromNmea(params string[] sentences)
    {
        var (message, bits) = AisText.FromNmea(sentences);
        return AisParser.Parse(message, bits);
    }

    private static string Field(AisMessage m, string key) => m.Fields.Single(f => f.Key == key).Value;

    /// <summary>The class A position report in the gpsd "AIVDM/AIVDO protocol decoding" document's worked example.</summary>
    [Fact]
    public void Position_report_from_the_gpsd_example()
    {
        var m = FromNmea("!AIVDM,1,1,,A,15RTgt0PAso;90TKcjM8h6g208CQ,0*4A");

        Assert.Equal(1, m.Type);
        Assert.Equal(371_798_000u, m.Mmsi);
        Assert.Equal("Class A", m.StationKind);
        Assert.Equal(0, m.NavStatus);
        Assert.Equal(12.3, m.SpeedKn);
        Assert.Equal(224.0, m.CourseDeg);
        Assert.Equal(215, m.HeadingDeg);
        Assert.Equal(48.38163, m.Latitude!.Value, 5);
        Assert.Equal(-123.39538, m.Longitude!.Value, 5);
        Assert.Equal("33 s past the minute", Field(m, "Time stamp"));
        Assert.Equal("Panama", Field(m, "Flag"));
    }

    /// <summary>The two-part static and voyage data example in the same document.</summary>
    [Fact]
    public void Static_and_voyage_data_from_the_gpsd_example()
    {
        var m = FromNmea(
            "!AIVDM,2,1,1,A,55?MbV02;H;s<HtKR20EHE:0@T4@Dn2222222216L961O5Gf0NSQEp6ClRp8,0*1C",
            "!AIVDM,2,2,1,A,88888888880,2*25");

        Assert.Equal(5, m.Type);
        Assert.Equal(351_759_000u, m.Mmsi);
        Assert.Equal(9_134_270u, m.Imo);
        Assert.Equal("3FOF8", m.Callsign);
        Assert.Equal("EVER DIADEM", m.Name);
        Assert.Equal(70, m.ShipType);
        Assert.Equal(new AisDimensions(225, 70, 1, 31), m.Dimensions);
        Assert.Equal(12.2, m.DraughtM);
        Assert.Equal("NEW YORK", m.Destination);
        Assert.Equal("05-15 14:00 UTC", Field(m, "ETA"));
    }

    [Fact]
    public void Nmea_armouring_round_trips_with_fill_bits_and_checksum()
    {
        const string sentence = "!AIVDM,1,1,,A,15RTgt0PAso;90TKcjM8h6g208CQ,0*4A";
        var (message, bits) = AisText.FromNmea(sentence);
        Assert.Equal(168, bits);
        Assert.Equal(sentence, AisText.ToNmea(message, bits, "A"));

        // 424 bits: 71 characters, 2 fill bits, in two sentences.
        var (m5, b5) = AisText.FromNmea(
            "!AIVDM,2,1,1,A,55?MbV02;H;s<HtKR20EHE:0@T4@Dn2222222216L961O5Gf0NSQEp6ClRp8,0*1C",
            "!AIVDM,2,2,1,A,88888888880,2*25");
        Assert.Equal(424, b5);
        Assert.Equal(
            "!AIVDM,2,1,1,A,55?MbV02;H;s<HtKR20EHE:0@T4@Dn2222222216L961O5Gf0NSQEp6ClRp8,0*1C\n!AIVDM,2,2,1,A,88888888880,2*25",
            AisText.ToNmea(m5, b5, "A", 1));
    }

    [Fact]
    public void Class_b_position_report()
    {
        var bytes = new AisBitWriter()
            .U(18, 6).U(0, 2).U(338_123_456, 30).U(0, 8)
            .U(57, 10).B(true).S((long)Math.Round(-70.5 * 600_000), 28).S((long)Math.Round(41.25 * 600_000), 27)
            .U(1234, 12).U(511, 9).U(15, 6).U(0, 2).B(true).B(false).B(true).B(true).B(false).B(false).B(false).U(0, 20)
            .ToBytes();
        var m = AisParser.Parse(bytes, 168);

        Assert.Equal(18, m.Type);
        Assert.Equal("Class B", m.StationKind);
        Assert.Equal(5.7, m.SpeedKn);
        Assert.Equal(123.4, m.CourseDeg);
        Assert.Null(m.HeadingDeg);
        Assert.Equal(41.25, m.Latitude!.Value, 6);
        Assert.Equal(-70.5, m.Longitude!.Value, 6);
        Assert.Equal("Class B CS (carrier sense)", Field(m, "Unit"));
        Assert.Equal("USA", Field(m, "Flag"));
    }

    [Fact]
    public void Class_b_static_data_parts_a_and_b()
    {
        var a = new AisBitWriter().U(24, 6).U(0, 2).U(235_000_001, 30).U(0, 2).Text("SEA BREEZE", 20).ToBytes();
        var b = new AisBitWriter().U(24, 6).U(0, 2).U(235_000_001, 30).U(1, 2).U(37, 8).Text("ABC", 3).U(1, 4).U(42, 20)
            .Text("MXYZ1", 7).U(8, 9).U(4, 9).U(2, 6).U(1, 6).U(0, 6).ToBytes();

        var ma = AisParser.Parse(a, 160);
        Assert.Equal("SEA BREEZE", ma.Name);

        var mb = AisParser.Parse(b, 168);
        Assert.Equal(37, mb.ShipType);
        Assert.Equal("MXYZ1", mb.Callsign);
        Assert.Equal(new AisDimensions(8, 4, 2, 1), mb.Dimensions);
        Assert.Equal("ABC", Field(mb, "Vendor"));
        Assert.Contains("Pleasure craft", mb.Summary);
    }

    [Fact]
    public void Aid_to_navigation_with_name_extension()
    {
        var w = new AisBitWriter().U(21, 6).U(0, 2).U(992_351_234, 30).U(14, 5).Text("NORTH PIER LIGHT BEA", 20).B(true)
            .S(-3 * 600_000, 28).S(51 * 600_000, 27).U(0, 30).U(7, 4).U(30, 6).B(false).U(0, 8).B(false).B(true).B(false).B(false)
            .Text("CON", 3);
        var bytes = w.ToBytes();
        var m = AisParser.Parse(bytes, w.Length + 6);

        Assert.Equal("AtoN", m.StationKind);
        Assert.Equal("NORTH PIER LIGHT BEACON", m.Name);
        Assert.Equal("Beacon, starboard hand", Field(m, "Aid type"));
        Assert.Equal("yes (virtual AtoN)", Field(m, "Virtual"));
        Assert.Equal(51, m.Latitude!.Value, 6);
        Assert.Equal("United Kingdom", Field(m, "Flag"));
    }

    [Fact]
    public void Safety_broadcast_text()
    {
        var w = new AisBitWriter().U(14, 6).U(0, 2).U(970_012_345, 30).U(0, 2).Text("SART ACTIVE", 11);
        var m = AisParser.Parse(w.ToBytes(), w.Length);

        Assert.Equal("SART ACTIVE", m.Text);
        Assert.Equal("AIS-SART", m.StationKind);
        Assert.True(m.IsAlert);
    }

    [Fact]
    public void Long_range_report_and_sar_aircraft()
    {
        var lr = new AisBitWriter().U(27, 6).U(3, 2).U(477_000_001, 30).B(false).B(false).U(0, 4)
            .S((long)Math.Round(114.2 * 600), 18).S((long)Math.Round(22.3 * 600), 17).U(14, 6).U(270, 9).B(false).B(false).ToBytes();
        var m = AisParser.Parse(lr, 96);
        Assert.Equal(22.3, m.Latitude!.Value, 3);
        Assert.Equal(114.2, m.Longitude!.Value, 3);
        Assert.Equal(14, m.SpeedKn);
        Assert.Equal(270, m.CourseDeg);
        Assert.Equal("Hong Kong", Field(m, "Flag"));

        var sar = new AisBitWriter().U(9, 6).U(0, 2).U(111_232_001, 30).U(300, 12).U(140, 10).B(false)
            .S(-1 * 600_000, 28).S(52 * 600_000, 27).U(900, 12).U(10, 6).U(0, 8).B(false).U(0, 3).B(false).B(false).U(0, 20).ToBytes();
        var s = AisParser.Parse(sar, 168);
        Assert.Equal("SAR aircraft", s.StationKind);
        Assert.Equal(300, s.AltitudeM);
        Assert.Equal(140, s.SpeedKn);
    }

    [Fact]
    public void Position_not_available_is_left_out()
    {
        var bytes = new AisBitWriter()
            .U(1, 6).U(0, 2).U(244_000_000, 30).U(15, 4).S(-128, 8).U(1023, 10).B(false).S(181 * 600_000, 28).S(91 * 600_000, 27)
            .U(3600, 12).U(511, 9).U(60, 6).U(0, 2).U(0, 3).B(false).U(0, 19).ToBytes();
        var m = AisParser.Parse(bytes, 168);

        Assert.False(m.HasPosition);
        Assert.Null(m.SpeedKn);
        Assert.Null(m.CourseDeg);
        Assert.Equal($"244000000 Class A: Position report (class A)", m.Summary);
    }

    [Fact]
    public void Short_or_garbled_messages_do_not_throw()
    {
        var random = new Random(3);
        for (var i = 0; i < 2000; i++)
        {
            var bytes = new byte[random.Next(1, 130)];
            random.NextBytes(bytes);
            var m = AisParser.Parse(bytes, bytes.Length * 8);
            Assert.NotNull(m.Summary);
        }
    }
}
