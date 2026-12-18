using FlexDecoder.Modes.Acars;
using FlexDecoder.Modes.Acars.Fans;

namespace FlexDecoder.Modes.Acars.Tests;

/// <summary>ARINC 622 envelope, ADS-C and FANS-1/A CPDLC, checked on messages received off air.</summary>
public class Arinc622Tests
{
    private static Arinc622Message Decode(string label, string text, bool downlink) =>
        AcarsApplications.Decode(label, text, downlink) ?? throw new Xunit.Sdk.XunitException("not an ARINC 622 message");

    [Theory]
    [InlineData("/XYTGL7X.ADS.F-GXLI0725BFC82D8D46BC46CC1D0D25B0182C2CC745807725965029EF880A40B791")]
    [InlineData("/BNECAYA.AT1.9V-SHQA114A5CC3D9F3B9A8879859C52B1D624C835E74E29C257830E5CF622711B1D8BC2159CE6A243834A9CC28989954074477244DD7F")]
    [InlineData("/ANCATYA.AT1.N514DN220012E8294A952882D8")]
    public void Crc_checks_out_on_received_messages(string text)
    {
        Assert.True(Decode("BA", text, true).CrcOk);
    }

    [Fact]
    public void Crc_fails_on_a_damaged_message()
    {
        var m = Decode("AA", "/RECOEYA.AT1.D2-TES2881D7E8E9C2833C5D99", false);
        Assert.False(m.CrcOk);
    }

    [Fact]
    public void Crc_matches_the_check_value()
    {
        // CRC-16/IBM-3740 (init 0xFFFF, poly 0x1021, MSB first) of "123456789" is 0x29B1.
        Assert.Equal(0x29B1, Arinc622.Crc16Arinc("123456789"u8));
    }

    [Theory]
    [InlineData("SA", "/XYTGL7X.ADS.F-GXLI0725BFC82D8D46BC46CC1D0D25")]
    [InlineData("AA", "just some free text")]
    [InlineData("AA", "/TESTAYA.AT1.N12345AB")]
    public void Not_arinc_622(string label, string text)
    {
        Assert.Null(AcarsApplications.Decode(label, text, false));
    }

    [Fact]
    public void Envelope_fields()
    {
        var m = Decode("AA", "/RECOEYA.AT1.TC-LGZA10CB7DED23678538506780E273B30F88EA70A9450C45CA90FA7161CF9D120D2B2818B26CB9AB57B4D", false);
        Assert.Equal(Arinc622Imi.At1, m.Imi);
        Assert.Equal("RECOEYA", m.GroundAddress);
        Assert.Equal("TC-LGZ", m.Tail);
    }

    [Fact]
    public void H1_sublabel_and_mfi_are_stripped()
    {
        Assert.Equal("/QUKAXBA.ADS.G-ZBKO", Arinc622.StripSublabelAndMfi("H1", "- #M1/FB /QUKAXBA.ADS.G-ZBKO", false));
        Assert.Equal("/QUKAXBA.ADS.G-ZBKO", Arinc622.StripSublabelAndMfi("H1", "#M1B/FB /QUKAXBA.ADS.G-ZBKO", true));
        Assert.Equal("text", Arinc622.StripSublabelAndMfi("AA", "text", false));
    }

    [Theory]
    [InlineData("/XYTGL7X.ADS.F-GXLI0725BFC82D8D46BC46CC1D0D25B0182C2CC745807725965029EF880A40B791", 53.085, 8.007, 27588)]
    [InlineData("/QUKAXBA.ADS.G-ZBKO072495A7EE7786F6A4D21F7A5D", 51.447, -3.082, 28520)]
    [InlineData("/XYTGL7X.ADS.F-GXLO0725A2E02967884D24581D0D25665826E6484D0110254F0025F2884D00815F", 52.926, 7.278, 34000)]
    [InlineData("/FUKJJYA.ADS.N760GT0724F34BA86989C3C98D1D17231AE3868D09C408AB0D24B2D3A348C9C4013F23B1DB9071C9C4000E54A0E140040F54F1A0C004D45D", 51.96, 164.60, 39996)]
    public void Adsc_basic_report(string text, double lat, double lon, int altitude)
    {
        var m = Decode("B6", text, true);
        Assert.True(m.CrcOk);
        var p = m.Adsc?.Position ?? throw new Xunit.Sdk.XunitException("no basic report");
        Assert.Equal(lat, p.Latitude, 0.01);
        Assert.Equal(lon, p.Longitude, 0.01);
        Assert.Equal(altitude, p.AltitudeFt);
        Assert.Null(m.Adsc!.Error);
    }

    [Fact]
    public void Adsc_predicted_route_and_time()
    {
        var m = Decode("B6", "/XYTGL7X.ADS.F-GXLO0725A2E02967884D24581D0D25665826E6484D0110254F0025F2884D00815F", true);
        Assert.Equal(2326, m.Adsc!.Position!.SecondsPastHour);
        var route = Assert.Single(m.Adsc.Tags.OfType<AdscPredictedRoute>());
        Assert.Equal(52.593, route.NextLatitude, 0.01);
        Assert.Equal(6.838, route.NextLongitude, 0.01);
        Assert.Equal(272, route.NextEtaSeconds);
    }

    [Fact]
    public void Cpdlc_uplink_with_four_elements()
    {
        var m = Decode("AA", "/RECOEYA.AT1.TC-LGZA10CB7DED23678538506780E273B30F88EA70A9450C45CA90FA7161CF9D120D2B2818B26CB9AB57B4D", false);
        var c = m.Cpdlc!;
        Assert.Null(c.Error);
        Assert.Equal(2, c.MessageId);
        Assert.Equal(new TimeSpan(3, 11, 31), c.Timestamp);
        Assert.Equal(
            ["SQUAWK 2215", "MONITOR SBAO CENTER 10096 kHz", "AT 15°S 035°W CONTACT SBRE CENTER 134.500 MHz", "SECONDARY 126.55"],
            c.Elements.Select(e => CpdlcFormatter.ElementText(e)));
    }

    [Theory]
    [InlineData("/CCUCAYA.AT1.VH-OQJ428B3E205D4E", "ERROR UNRECOGNIZED MSG REFERENCE NUMBER")]
    [InlineData("/YEGE2YA.AT1.JA798A21CE7DD3DA10F10080139192ED77", "CLEARED TO 66°N 120°W VIA 57°N 100°W")]
    [InlineData("/MELCAYA.AT1.A7-BEL2404A894D8ACC8008104A7267419A124D09B3E901A12000DC8", "AT 21°S 100°E CLEARED SINAM IPMOR PH")]
    [InlineData("/ACCFAYA.AT1.N3895501BAC6249834385DECA52D", "CONTACT DIAP CONTROL 8861 kHz")]
    [InlineData("/RECOEYA.AT1.D2-TES2881D7E8E9C2833C5D98", "SBAO LABEL A")]
    [InlineData("/PIKCPYA.AT1.F-GSQC214823E24092E7", "CONFIRM ASSIGNED ROUTE")]
    [InlineData("/USADCXA.AT1.N7857B618691D300B734", "UNABLE")]
    [InlineData("/ANCATYA.AT1.N514DN220012E8294A952882D8", "NEXT DATA AUTHORITY RJJJ")]
    [InlineData("/ANCXFXA.AT1.B-2075813DF440F0A106D4109B8A0023FA", "SQUAWK 7210 / MONITOR PAZA CENTER 124.050 MHz")]
    public void Cpdlc_uplink_text(string text, string expected)
    {
        var m = Decode("AA", text, false);
        Assert.True(m.CrcOk);
        Assert.Equal(expected, CpdlcFormatter.Summary(m.Cpdlc!));
    }

    [Fact]
    public void Cpdlc_downlink_position_report()
    {
        var m = Decode("BA", "/BNECAYA.AT1.VH-OYXA10C6A8C3D9F039A55F9918031B14224C9F063411AA68F320A4F491F0545A10DD1F4A0772440B0E1", true);
        var c = m.Cpdlc!;
        Assert.Equal("dM48PositionReport", c.Elements[0].Id);
        Assert.Equal("POSITION REPORT 26°34.3'S 153°09.6'E at 03:06 FL191, next LOAFA 03:21", CpdlcFormatter.ElementText(c.Elements[0]));
        Assert.Equal("CLIMBING TO FL320", CpdlcFormatter.ElementText(c.Elements[1]));

        var details = CpdlcFormatter.Details(c);
        Assert.Contains("ETA at destination: 09:15", details);
        Assert.Contains("Temperature: -7 °C", details);
        Assert.Contains("Vertical rate: 1300 ft/min", details);
        Assert.Contains("True heading: 331°", details);
    }

    [Fact]
    public void Cpdlc_downlink_three_elements()
    {
        var m = Decode("BA", "/BNECAYA.AT1.9V-SHQA114A5CC3D9F3B9A8879859C52B1D624C835E74E29C257830E5CF622711B1D8BC2159CE6A243834A9CC28989954074477244DD7F", true);
        Assert.Equal(
            ["POSITION REPORT 26°54.5'S 152°35.9'E at 05:10 FL265, next LAWNN 05:14", "DEVIATING 30 nm RIGHT OF ROUTE", "CLIMBING TO FL320"],
            m.Cpdlc!.Elements.Select(e => CpdlcFormatter.ElementText(e)));
    }

    [Fact]
    public void Cpdlc_position_from_a_position_report()
    {
        var m = Decode("BA", "/BNECAYA.AT1.VH-OYXA10C6A8C3D9F039A55F9918031B14224C9F063411AA68F320A4F491F0545A10DD1F4A0772440B0E1", true);
        var p = m.Cpdlc!.Position ?? throw new Xunit.Sdk.XunitException("no position");
        Assert.Equal(-(26 + 34.3 / 60), p.Latitude, 0.001);
        Assert.Equal(153 + 9.6 / 60, p.Longitude, 0.001);
        Assert.Equal(19100, p.AltitudeFt);
    }

    [Fact]
    public void Cpdlc_rejects_nonzero_trailing_octets()
    {
        // UNABLE, then a stray octet.
        var c = Cpdlc.Decode(Convert.FromHexString("618691D3005A"), false);
        Assert.NotNull(c.Error);
        Assert.Empty(c.Elements);
    }

    [Fact]
    public void Cpdlc_reports_an_impossible_encoding()
    {
        var m = Decode("AA", "/SOUCAYA.AT1.HL8251243F880C3D903BB412903604FE326C2479F4A64F7F62528B1A9CF8382738186AC28B16668E013DF464D8A7F0", false);
        Assert.NotNull(m.Cpdlc!.Error);
        Assert.StartsWith("CPDLC cannot decode", Arinc622Formatter.Summary(m).Replace("CPDLC SOUCAYA: ", "", StringComparison.Ordinal));
    }

    [Fact]
    public void Schema_covers_every_element()
    {
        var s = FansSchema.Default;
        Assert.Equal(183, s["FANSATCUplinkMsgElementId"].Members.Count);
        Assert.Equal(129, s["FANSATCDownlinkMsgElementId"].Members.Count);
        foreach (var e in s["FANSATCUplinkMsgElementId"].Members.Concat(s["FANSATCDownlinkMsgElementId"].Members))
        {
            Assert.True(s.Templates.ContainsKey(e.Name), e.Name);
            _ = s[e.Type];
        }
    }

    [Theory]
    [InlineData("iCAOUnitName", "ICAO Unit Name")]
    [InlineData("unrecognizedMsgReferenceNumber", "Unrecognized Msg Reference Number")]
    [InlineData("right", "Right")]
    public void Humanize(string name, string expected)
    {
        Assert.Equal(expected, CpdlcFormatter.Humanize(name));
    }

    private static AsnValue FlightLevel(int fl)
    {
        var schema = FansSchema.Default;
        return new AsnValue(schema["FANSAltitude"], "", Children: [new AsnValue(schema["FANSAltitudeFlightLevel"], "altitudeFlightLevel", Integer: fl)]);
    }

    [Fact]
    public void Cpdlc_two_values_fill_both_placeholders()
    {
        var schema = FansSchema.Default;
        var block = new AsnValue(schema["FANSAltitudeAltitude"], "uM30AltitudeAltitude", Children: [FlightLevel(300), FlightLevel(340)]);
        var e = new CpdlcElement("uM30AltitudeAltitude", schema.Templates["uM30AltitudeAltitude"], block);
        Assert.Equal("MAINTAIN BLOCK FL300 TO FL340", CpdlcFormatter.ElementText(e));
    }

    [Theory]
    [InlineData("07010B0F", 16)]
    [InlineData("07010B4F", 128)]
    [InlineData("07010B8F", 1024)]
    [InlineData("07010BC0", 512)]
    public void Adsc_reporting_interval(string hex, int seconds)
    {
        var m = Adsc.Parse(Convert.FromHexString(hex), downlink: false);
        Assert.Null(m.Error);
        var request = Assert.IsType<AdscContractRequest>(Assert.Single(m.Tags));
        Assert.Equal($"Reporting interval {seconds} s", Assert.Single(request.Groups).Text);
    }
}
