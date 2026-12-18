namespace FlexDecoder.Modes.Aprs.Tests;

/// <summary>
/// Examples and their decodings as published in "APRS Protocol Reference 1.2" (draft C,
/// November 2024; chapter and example cited per test) and in "Understanding APRS Packets"
/// (WB2OSZ, October 2024, updated September 2026), which quotes packets heard on the air.
/// </summary>
public sealed class AprsParserTests
{
    private static AprsPacket Parse(string monitor) => AprsParser.Parse(Ax25Frame.ParseMonitor(monitor));

    private static AprsPacket Parse(string destination, string info) =>
        AprsParser.Parse(Ax25Frame.Ui("N0CALL", destination, [], info));

    private static string Field(AprsPacket p, string key) =>
        Assert.Single(p.Fields, f => f.Key == key).Value;

    private static void At(AprsPacket p, int latDeg, double latMin, int lonDeg, double lonMin)
    {
        var pos = Assert.IsType<FlexDecoder.Core.Model.GeoPosition>(p.Position);
        Assert.Equal(latDeg + (Math.Abs(latMin) / 60) * Math.Sign(latDeg == 0 ? latMin : latDeg), pos.Latitude, 5);
        Assert.Equal(lonDeg + (Math.Abs(lonMin) / 60) * Math.Sign(lonDeg == 0 ? lonMin : lonDeg), pos.Longitude, 5);
    }

    // ---- Uncompressed positions (chapters 6 and 8) ----

    [Fact]
    public void Position_without_timestamp()
    {
        // "4903.50N is 49 degrees 3 minutes 30 seconds north", "07201.75W is 72 degrees 1 minute 45 seconds west", "/-" a house.
        var p = Parse("APRS", "!4903.50N/07201.75W-Test 001234");
        Assert.Equal("Position", p.Type);
        At(p, 49, 3.5, -72, 1.75);
        Assert.Equal("/- (House)", Field(p, "Symbol"));
        Assert.Equal("Test 001234", Field(p, "Comment"));
        Assert.Equal("no", Field(p, "Messaging"));
        Assert.Equal("N0CALL: position 49°03.50'N 072°01.75'W, house, Test 001234", p.Summary);
    }

    [Fact]
    public void Altitude_in_the_comment()
    {
        var p = Parse("APRS", "!4903.50N/07201.75W-Test /A=001234");
        Assert.Equal("1234 ft (376 m)", Field(p, "Altitude"));
        Assert.Equal("Test", Field(p, "Comment"));
    }

    [Fact]
    public void Position_ambiguity_to_the_nearest_degree()
    {
        var p = Parse("APRS", "!49  .  N/072  .  W-");
        At(p, 49, 0, -72, 0);
        Assert.Equal("nearest degree", Field(p, "Ambiguity"));

        // "4903.  N/07201.75W-" is the position to the nearest minute; the longitude follows the latitude.
        var m = Parse("APRS", "!4903.  N/07201.75W-");
        At(m, 49, 3, -72, 1);
        Assert.Equal("nearest minute", Field(m, "Ambiguity"));
    }

    [Fact]
    public void Timestamps_dhm_zulu_local_and_hms()
    {
        Assert.Equal("day 09, 23:45 UTC", Field(Parse("APRS", "/092345z4903.50N/07201.75W>Test1234"), "Time"));
        Assert.Equal("day 09, 23:45 local", Field(Parse("APRS", "@092345/4903.50N/07201.75W>Test1234"), "Time"));
        Assert.Equal("23:45:17 UTC", Field(Parse("APRS", "@234517h4903.50N/07201.75W>PHG5132"), "Time"));
        Assert.Equal("/> (Car)", Field(Parse("APRS", "/092345z4903.50N/07201.75W>Test1234"), "Symbol"));
    }

    [Fact]
    public void Course_and_speed_extension()
    {
        // "088/036 represents a course 88 degrees, traveling at 36 knots."
        var p = Parse("APRS", "@092345/4903.50N/07201.75W>088/036");
        Assert.Equal("88°", Field(p, "Course"));
        Assert.Equal("36 kn (67 km/h)", Field(p, "Speed"));
    }

    [Fact]
    public void Phg_rng_and_df_extensions()
    {
        // "PHG5132 means a power of 25 watts, an antenna height of 20 feet ..., 3 dBi, and maximum gain due east."
        Assert.Equal("25 W, 20 ft HAAT, 3 dBi, 90°", Field(Parse("APRS", "=4903.50N/07201.75W#PHG5132"), "PHG"));

        // "RNG0050 indicates a radio range of 50 miles."
        Assert.Equal("50 miles", Field(Parse("APRS", "@092345z4903.50N/07201.75W>RNG0050"), "Radio range"));

        // "course = 88 degrees, speed = 36 knots, bearing = 270 degrees, N = 7, R = 2, Q = 9"
        var df = Parse("APRS", "=4903.50N/07201.75W\\088/036/270/729");
        Assert.Equal("88°", Field(df, "Course"));
        Assert.Equal("270°", Field(df, "Bearing"));
        Assert.Equal("729", Field(df, "NRQ"));
    }

    [Fact]
    public void Dao_adds_a_digit()
    {
        // "!W23! ... DDMM.mm2N and DDDMM.mm3W"
        var p = Parse("APRS", "!4903.50N/07201.75W-Test!W23!");
        At(p, 49, 3.502, -72, 1.753);
        Assert.Equal("Test", Field(p, "Comment"));
    }

    // ---- Compressed positions (chapter 9) ----

    [Fact]
    public void Compressed_position_with_course_and_speed()
    {
        // "/5L!!<*e7>7P[": 49°30'00"N, 72°45'00"W, course 88°, 36.2 knots, a car.
        var p = Parse("APRS", "=/5L!!<*e7>7P[");
        At(p, 49, 30, -72, 45);
        Assert.Equal("88°", Field(p, "Course"));
        Assert.Equal("36.2 kn (67 km/h)", Field(p, "Speed"));
        Assert.Equal("/> (Car)", Field(p, "Symbol"));
    }

    [Fact]
    public void Compressed_range_altitude_and_nothing()
    {
        // "{?" is about 20 miles; "S]" with a GGA T byte is 10004 feet; a space after the symbol means no data.
        Assert.Equal("20 miles", Field(Parse("APRS", "=/5L!!<*e7>{?!"), "Radio range"));
        Assert.Equal("10004 ft (3049 m)", Field(Parse("APRS", "=/5L!!<*e7OS]S"), "Altitude"));
        var none = Parse("APRS", "=/5L!!<*e7> sTComment");
        Assert.DoesNotContain(none.Fields, f => f.Key is "Course" or "Speed" or "Altitude");
        Assert.Equal("Comment", Field(none, "Comment"));
        At(none, 49, 30, -72, 45);
    }

    [Fact]
    public void Compressed_timestamped()
    {
        var p = Parse("APRS", "@092345z/5L!!<*e7>{?!");
        Assert.Equal("day 09, 23:45 UTC", Field(p, "Time"));
        At(p, 49, 30, -72, 45);
    }

    // ---- Mic-E (chapter 10) ----

    [Fact]
    public void Mic_e_destination_example()
    {
        // "33 degrees 25.64 minutes north, in the western hemisphere, with longitude offset +0
        // degrees, and ... standard position comment identifier bits 1/0/0" is "S32U6T": M3 Returning.
        var p = Parse("S32U6T", "`(_fn\"Oj/");
        Assert.Equal("Mic-E position", p.Type);
        Assert.Equal(33 + (25.64 / 60), p.Position!.Value.Latitude, 6);
        Assert.Equal("M3: Returning", Field(p, "Mic-E status"));
        Assert.Equal(-(12 + (7.74 / 60)), p.Position!.Value.Longitude, 6); // offset +0: 12°
    }

    [Fact]
    public void Mic_e_information_example()
    {
        // "`(_fn"Oj/" with a destination for the western hemisphere and +100 degrees: 112°7.74' W,
        // 20 knots, 251°, the jeep symbol. "S32UVT" is S32U6T with the +100 offset.
        var p = Parse("S32UVT", "`(_fn\"Oj/");
        Assert.Equal(-(112 + (7.74 / 60)), p.Position!.Value.Longitude, 6);
        Assert.Equal(33 + (25.64 / 60), p.Position!.Value.Latitude, 6);
        Assert.Equal("20 kn (37 km/h)", Field(p, "Speed"));
        Assert.Equal("251°", Field(p, "Course"));
        Assert.Equal("/j (Jeep)", Field(p, "Symbol"));
    }

    [Fact]
    public void Mic_e_ambiguity()
    {
        // "if the destination address is T4SQZZ, the last two digits of the latitude are ambiguous
        // ... the longitude will be 112 degrees 7 minutes."
        var p = Parse("T4SQZZ", "`(_fn\"Oj/");
        Assert.Equal(-(112 + (7.0 / 60)), p.Position!.Value.Longitude, 6);
        Assert.Equal("nearest minute", Field(p, "Ambiguity"));
    }

    [Fact]
    public void Mic_e_altitude_in_status_text()
    {
        // ""4T}" is 200 feet = 61 metres.
        var p = Parse("S32UVT", "`(_fn\"Oj/\"4T}");
        Assert.Equal("200 ft (61 m)", Field(p, "Altitude"));
    }

    [Fact]
    public void Mic_e_emergency()
    {
        // All three message bits 0: Emergency. "234" has none set.
        var p = Parse("234U6T", "`(_fn\"Oj/");
        Assert.Equal("Emergency", Field(p, "Mic-E status"));
        Assert.Contains("EMERGENCY", p.Summary);
    }

    [Fact]
    public void Mic_e_heard_on_the_air()
    {
        // Understanding APRS Packets §2.2: a car, message capable, altitude at the start of the
        // comment, Yaesu FTM-400DR (suffix _%), and a stray carriage return.
        var p = Parse("N1JCM-9>TRQP7T,WA1PLE-4*:`c'wl|+>/`\"4-}_%\r");
        Assert.Equal("Mic-E position", p.Type);
        Assert.Equal("/> (Car)", Field(p, "Symbol"));
        Assert.Equal("Yaesu FTM-400DR", Field(p, "Device"));
        Assert.Equal("yes", Field(p, "Messaging"));
        Assert.Contains(p.Fields, f => f.Key == "Altitude");
        Assert.DoesNotContain(p.Fields, f => f.Key == "Comment");
        Assert.Equal("WA1PLE-4*", Field(p, "Path"));
        Assert.NotNull(p.Position);

        // The KC1DDH packet: no altitude, comment text, same device.
        var q = Parse("KC1DDH-9>TRQS7U,W1MRA*:`c;(l}Dj/`144.390 PL100_%\r");
        Assert.Equal("144.390 PL100", Field(q, "Comment"));
        Assert.Equal("Yaesu FTM-400DR", Field(q, "Device"));
    }

    // ---- Packets heard on the air, Understanding APRS Packets ----

    [Fact]
    public void Digipeated_position_report()
    {
        // §2.1: W1KU-2 at 42°20.00'N 071°38.00'W, a house, retransmitted by W1MRA then N3LLO-3 (heard).
        var p = Parse("W1KU-2>APDW16,W1MRA,N3LLO-3*:!4220.00N/07138.00W-PHG2020Northborough MA");
        At(p, 42, 20, -71, 38);
        Assert.Equal("W1KU-2", Field(p, "From"));
        Assert.Equal("APDW16", Field(p, "To"));
        Assert.Equal("W1MRA,N3LLO-3*", Field(p, "Path"));
        Assert.Equal("/- (House)", Field(p, "Symbol"));
        Assert.Equal("Northborough MA", Field(p, "Comment"));
    }

    [Fact]
    public void Object_report_heard()
    {
        // §2.3: object ELYME, live, 19th day 01:16 UTC, at 4122.06N/07212.98W, a digipeater symbol.
        var p = Parse("W1OEM-5>APWW11,EKONCT,WA1PLE-4*:;ELYME    *190116z4122.06N/07212.98W#145.03");
        Assert.Equal("Object", p.Type);
        Assert.Equal("ELYME", Field(p, "Object"));
        Assert.Equal("live", Field(p, "State"));
        Assert.Equal("day 19, 01:16 UTC", Field(p, "Time"));
        At(p, 41, 22.06, -72, 12.98);
        Assert.Equal("/# (Digipeater)", Field(p, "Symbol"));
        Assert.Equal("145.03", Field(p, "Comment"));
    }

    [Fact]
    public void Weather_report_heard()
    {
        // §2.7.1: 9th day 18:42 UTC, wind 310° at 4 knots; the rest by the field definitions of chapter 12.
        var p = Parse("W1TG2>APU25N,UNCAN*:@091842z4256.20N/07049.42W_310/004g015t081r000p033P002h54b10001");
        Assert.Equal("Weather", p.Type);
        Assert.Equal("310° 4 kn", Field(p, "Wind"));
        Assert.Equal("15 mph (24 km/h)", Field(p, "Gust"));
        Assert.Equal("81 °F (27.2 °C)", Field(p, "Temperature"));
        Assert.Equal("0.33 in", Field(p, "Rain (24 h)"));
        Assert.Equal("0.02 in", Field(p, "Rain (since midnight)"));
        Assert.Equal("54 %", Field(p, "Humidity"));
        Assert.Equal("1000.1 hPa", Field(p, "Pressure"));
        At(p, 42, 56.20, -70, 49.42);
    }

    // ---- Objects and items (chapter 11) ----

    [Fact]
    public void Object_live_killed_and_compressed()
    {
        var live = Parse("APRS", ";LEADER   *092345z4903.50N/07201.75W>088/036");
        Assert.Equal("LEADER", Field(live, "Object"));
        Assert.Equal("88°", Field(live, "Course"));
        Assert.Equal("killed", Field(Parse("APRS", ";LEADER   _092345z4903.50N/07201.75W>088/036"), "State"));

        var c = Parse("APRS", ";LEADER   *092345z/5L!!<*e7>7P[");
        At(c, 49, 30, -72, 45);
        Assert.Equal("36.2 kn (67 km/h)", Field(c, "Speed"));
    }

    [Fact]
    public void Items()
    {
        // "First Aid Station #2 is at 49°3'30"N/72°1'45"W. (/A is the symbol for Aid Station)."
        var p = Parse("APRS", ")AID#2!4903.50N/07201.75WA");
        Assert.Equal("Item", p.Type);
        Assert.Equal("AID#2", Field(p, "Item"));
        Assert.Equal("/A (Aid station)", Field(p, "Symbol"));
        Assert.Equal("killed", Field(Parse("APRS", ")AID#2_4903.50N/07201.75WA"), "State"));

        // "Mobil Gas Station is at 49°30'00"N/72°45'00"W. (\9 is the symbol for Gas Station)."
        var g = Parse("APRS", ")MOBIL!\\5L!!<*e79 sT");
        At(g, 49, 30, -72, 45);
        Assert.Equal("\\9 (Gas station)", Field(g, "Symbol"));
    }

    // ---- Weather (chapter 12) ----

    [Fact]
    public void Positionless_weather()
    {
        var p = Parse("APRS", "_10090556c220s004g005t077r000p000P000h50b09900wRSW");
        Assert.Equal("Weather", p.Type);
        Assert.Equal("10-09 05:56 UTC", Field(p, "Time"));
        Assert.Equal("220° 4 mph", Field(p, "Wind"));
        Assert.Equal("77 °F (25.0 °C)", Field(p, "Temperature"));
        Assert.Equal("50 %", Field(p, "Humidity"));
        Assert.Equal("990.0 hPa", Field(p, "Pressure"));
        Assert.Equal("wRSW", Field(p, "Station"));
        Assert.Null(p.Position);
    }

    [Fact]
    public void Complete_weather_below_zero_and_compressed()
    {
        Assert.Equal("-7 °F (-21.7 °C)", Field(Parse("APRS", "@092345z4903.50N/07201.75W_220/004g005t-07r000p000P000h50b09900wRSW"), "Temperature"));

        var c = Parse("APRS", "@092345z/5L!!<*e7_7P[g005t077r000p000P000h50b09900wRSW");
        Assert.Equal("Weather", c.Type);
        Assert.Equal("88° 36 kn", Field(c, "Wind"));
        Assert.Equal("77 °F (25.0 °C)", Field(c, "Temperature"));
    }

    // ---- Messages (chapter 14) ----

    [Fact]
    public void Messages_acks_and_rejects()
    {
        var m = Parse("APRS", ":WU2Z     :Testing{003");
        Assert.Equal("Message", m.Type);
        Assert.Equal("WU2Z", Field(m, "Addressee"));
        Assert.Equal("Testing", Field(m, "Text"));
        Assert.Equal("003", Field(m, "Message number"));
        Assert.Equal("N0CALL: message to WU2Z: Testing", m.Summary);

        Assert.DoesNotContain(Parse("APRS", ":WU2Z     :Testing").Fields, f => f.Key == "Message number");

        var ack = Parse("APRS", ":KB2ICI-14:ack003");
        Assert.Equal("Message ack", ack.Type);
        Assert.Equal("003", Field(ack, "Message number"));
        Assert.Equal("Message reject", Parse("APRS", ":KB2ICI-14:rej003").Type);

        // Reply-ack form "{MM}AA" (December 1999).
        Assert.Equal("12}AB", Field(Parse("APRS", ":WU2Z     :Hello{12}AB"), "Message number"));
    }

    [Fact]
    public void Bulletins_and_announcements()
    {
        var b = Parse("APRS", ":BLN3     :Snow expected in Tampa RSN");
        Assert.Equal("Bulletin", b.Type);
        Assert.Equal("3", Field(b, "Bulletin"));
        Assert.Equal("Announcement", Parse("APRS", ":BLNQ     :Mt St Helen digi will be QRT this weekend").Type);
        Assert.Equal("4WX", Field(Parse("APRS", ":BLN4WX   :Stand by your snowplows"), "Bulletin"));
    }

    // ---- Status (chapter 16), telemetry (13), third party (17) ----

    [Fact]
    public void Status_reports()
    {
        Assert.Equal("Net Control Center", Field(Parse("APRS", ">Net Control Center"), "Status"));
        var t = Parse("APRS", ">092345zNet Control Center");
        Assert.Equal("day 09, 23:45 UTC", Field(t, "Time"));
        Assert.Equal("Net Control Center", Field(t, "Status"));

        var g = Parse("APRS", ">IO91SX/- My house");
        Assert.Equal("IO91SX", Field(g, "Locator"));
        Assert.Equal("/- (House)", Field(g, "Symbol"));
        Assert.Equal("My house", Field(g, "Status"));
        Assert.Equal("IO91", Field(Parse("APRS", ">IO91/G"), "Locator"));
    }

    [Fact]
    public void Telemetry_report()
    {
        var p = Parse("APRS", "T#005,199,000,255,073,123,01101001");
        Assert.Equal("Telemetry", p.Type);
        Assert.Equal("005", Field(p, "Sequence"));
        Assert.Equal("199", Field(p, "A1"));
        Assert.Equal("123", Field(p, "A5"));
        Assert.Equal("01101001", Field(p, "Bits"));
    }

    [Fact]
    public void Third_party_traffic_is_unwrapped()
    {
        // Chapter 17 header example "WB4APR-14>APxxxx,TCPIP,G9RXG*:", and a source longer than AX.25 allows.
        var p = Parse("IGATE>APRS:}WB4APR-14>APRS,TCPIP,G9RXG*:!4903.50N/07201.75W-Test");
        Assert.Equal("Third-party: Position", p.Type);
        Assert.Equal("WB4APR-14", Field(p, "Relayed for"));
        At(p, 49, 3.5, -72, 1.75);
        Assert.StartsWith("WB4APR-14: position 49°03.50'N", p.Summary);
        Assert.EndsWith("(relayed by IGATE)", p.Summary);

        var longName = Parse("IGATE>APRS:}T2SPAIN-10>APRS,TCPIP*:>On the internet");
        Assert.Equal("T2SPAIN-10", Field(longName, "Relayed for"));
    }

    [Fact]
    public void Other_frames_are_described()
    {
        Assert.Equal("Beacon", Parse("W1IMD>BEACON:W1IMD HIRAM, ME\r").Type);
        Assert.Equal("NMEA", Parse("APRS", "$GPRMC,063909,A,3349.4302,N,11700.3721,W,43.022,89.3,291099,13.6,E*52").Type);
        Assert.Equal("Raw weather", Parse("APRS", "!!006B005803500000----03E9--------002105140000005D").Type);

        // An I frame on a packet BBS link is not APRS.
        var i = new Ax25Frame(Ax25Address.Parse("NJ7P"), Ax25Address.Parse("N7LEM"), [], 0x3E, 0xF0, "hello"u8.ToArray());
        Assert.Equal("AX.25 frame", AprsParser.Parse(i).Type);
    }
}
