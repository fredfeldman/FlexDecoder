using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Hfdl.Tests;

/// <summary>PDU parsing, on frames decoded from FLEX-8400 recordings of 13.276 MHz (December 2026).</summary>
public sealed class HfdlPduTests
{
    private const string Squitter =
        "10845F5600000000000000000000001F000000005012400100020100005012000000000000002010FE283FFEF100FEFEFEFEFEFE00344001008F060000990100430800";

    private const string UplinkTwoAircraft =
        "9184F01515021615A9B70DFFFF0132AECE3432B6C1D634DF7F4683C2427FC98F0DFFFF0132AEC7ADD6544FCDB9DF7F578376727FC98F00000000000000000000000000";

    private const string UplinkWithLogoff =
        "A184FF130653131551131566643F05716206DAF60DFFFF0132AECEB9B932C1D632DF7FDA83E52E7FC98F0DFFFF0132AECEB5B637C1D637DF7FCB83045C7FC98F000000";

    private const string DownlinkPerformance =
        "0704F60004003191BC0DFFD14156413235362B990082C5CD6702CC840300001400187600000000078B000000059E00010000000B00000009274EC60000000000000032";

    private const string Downlink1800Bps =
        "9B04610003003131313131318D4C0DFFD1564F49313836FA70B1EAAC7534022F85031E002A0060140000000007FF0000011413010C000001140000011022E1BE0DFFD1564F49313836367251D3AC8835022F820B1E002A006014000000000107000000020900010000000200000002226FDA0DFFD1564F493332353C7241D5ACD6620230840300000000000000000000000C000000000A00020000000300000002227FDC0DFFD1564F49333235397281D5AC09630230820C0000000000000000000000020000000000000200000001000000012258A80DFFD1564F493332351C72F1C7AC76630230840300000000000000000000000200000000020001000000020000000122DCEF0DFFD1564F49333235C75541CAAFC9670230840300000000000000000000032300000000290000010000020000000227AFDD0000000000";

    private static HfdlPdu Parse(string hex)
    {
        var frame = HfdlFrame.From(Convert.FromHexString(hex));
        Assert.True(frame.CrcOk);
        return Assert.IsAssignableFrom<HfdlPdu>(HfdlPduParser.Parse(frame));
    }

    [Fact]
    public void Squitter_fields()
    {
        var s = Assert.IsType<HfdlSquitter>(Parse(Squitter));

        Assert.Equal(4, s.GroundStationId);
        Assert.Equal(1631, s.FrameIndex);
        Assert.Equal(5, s.FrameOffset);
        Assert.Equal(52, s.SystemTableVersion);
        Assert.Equal(HfdlChangeNote.None, s.ChangeNote);
        Assert.Equal([4, 15, 16], s.Stations.Select(g => g.Id));
        Assert.All(s.Stations, g => Assert.True(g.UtcSync));

        // Riverhead's table: 21931, 17919, 13276, 11387, 8912, 6661, 5652 → 13276 and 8912 in use.
        Assert.Equal([2, 4], s.Stations[0].FrequencyIndexes);
    }

    [Fact]
    public void Uplink_to_two_aircraft_carries_acars_acks()
    {
        var m = Assert.IsType<HfdlMpdu>(Parse(UplinkTwoAircraft));

        Assert.False(m.Downlink);
        Assert.Equal(4, m.GroundStationId);
        Assert.True(m.UtcSync);
        Assert.Equal([240, 2], m.AircraftIds);
        Assert.False(m.Truncated);
        Assert.Equal(2, m.Lpdus.Count);

        var first = m.Lpdus[0];
        Assert.True(first.CrcOk);
        Assert.Equal(240, first.AircraftId);
        Assert.Equal(HfdlLpduType.UnnumberedData, first.Type);
        var acars = Assert.IsType<HfnEnvelopedData>(first.Network).Acars!;
        Assert.True(acars.CrcOk);
        Assert.Equal('2', acars.Mode);
        Assert.Equal("N426AV", acars.Tail);
        Assert.Equal("_d", acars.Label);
        Assert.Equal('F', acars.BlockId);
        Assert.True(acars.FinalBlock);
        Assert.Equal("", acars.Text);

        var second = Assert.IsType<HfnEnvelopedData>(m.Lpdus[1].Network).Acars!;
        Assert.Equal("G-VTOM", second.Tail);
        Assert.Equal(2, m.Lpdus[1].AircraftId);
    }

    [Fact]
    public void Logoff_request_carries_icao_address()
    {
        var m = Assert.IsType<HfdlMpdu>(Parse(UplinkWithLogoff));

        Assert.Equal([255, 83, 81], m.AircraftIds);
        var logoff = m.Lpdus[0];
        Assert.Equal(HfdlLpduType.LogoffRequest, logoff.Type);
        Assert.Equal(0xA08E46u, logoff.IcaoAddress);
        Assert.Equal(6, logoff.ReasonCode);
        Assert.Equal("Other", logoff.ReasonText);
        Assert.Equal(["N992AV", "N567AV"], m.Lpdus.Skip(1).Select(l => ((HfnEnvelopedData)l.Network!).Acars!.Tail));
    }

    [Fact]
    public void Performance_data_position_and_counts()
    {
        var m = Assert.IsType<HfdlMpdu>(Parse(DownlinkPerformance));

        Assert.True(m.Downlink);
        Assert.Equal(4, m.GroundStationId);
        Assert.Equal([246], m.AircraftIds);
        var p = Assert.IsType<HfnPerformanceData>(Assert.Single(m.Lpdus).Network);
        Assert.Equal("AVA256", p.FlightId);
        Assert.Equal(13.462, p.Position.Latitude, 3);
        Assert.Equal(-82.255, p.Position.Longitude, 3);
        Assert.Equal(new TimeSpan(14, 45, 46), p.Position.UtcTime);
        Assert.Equal(4, p.GroundStationId);
        Assert.Equal(3, p.FrequencyIndex); // Riverhead 11387
        Assert.Equal(7, p.FrequencyChangeCode);
        Assert.Equal(146, p.MpdusReceived.Total);
        Assert.Equal(158, p.SpdusReceived);
    }

    [Fact]
    public void Downlink_at_1800_bps_holds_six_reports()
    {
        var m = Assert.IsType<HfdlMpdu>(Parse(Downlink1800Bps));

        Assert.Equal(6, m.Lpdus.Count);
        Assert.All(m.Lpdus, l => Assert.True(l.CrcOk));
        var reports = m.Lpdus.Select(l => Assert.IsType<HfnPerformanceData>(l.Network)).ToList();
        Assert.Equal(["VOI186", "VOI186", "VOI325", "VOI325", "VOI325", "VOI325"], reports.Select(r => r.FlightId));
        Assert.Equal(32.430, reports[0].Position.Latitude, 3);
        Assert.Equal(-116.836, reports[0].Position.Longitude, 3);
    }

    [Fact]
    public void Corrupt_lpdu_is_flagged_not_thrown()
    {
        var octets = Convert.FromHexString(DownlinkPerformance);
        octets[12] ^= 0x10; // inside the LPDU, after the header CRC
        var m = Assert.IsType<HfdlMpdu>(HfdlPduParser.Parse(HfdlFrame.From(octets)));

        var lpdu = Assert.Single(m.Lpdus);
        Assert.False(lpdu.CrcOk);
        Assert.Null(lpdu.Network);
    }

    [Fact]
    public void Formatter_names_stations_and_frequencies()
    {
        string? Name(int id) => id == 4 ? "Riverhead" : null;
        double? Freq(int id, int i) => id == 4 ? new[] { 21931, 17919, 13276, 11387, 8912, 6661, 5652.0 }[i] : null;
        var f = new HfdlPduFormatter(Name, Freq);

        Assert.StartsWith("Squitter from Riverhead (4), frame 1631", f.Summary(Parse(Squitter)));
        Assert.Contains("in use 13276, 8912", f.Details(Parse(Squitter)));
        Assert.Contains("Performance AVA256 13.462°N 82.255°W", f.Summary(Parse(DownlinkPerformance)));
        Assert.Contains("on 11387", f.Details(Parse(DownlinkPerformance)));
        Assert.Contains("ACARS N426AV label _d", f.Summary(Parse(UplinkTwoAircraft)));
    }

    [Fact]
    public void Acars_downlink_text_fields()
    {
        // Built by hand: mode 2, .N12345, NAK, label H1, block 3, STX, msg M01A, flight XX0123, text, ETX, BCS, DEL.
        var chars = "2.N12345\u0015H13\u0002M01AXX0123HELLO\u0003";
        var body = chars.Select(c => (byte)c).ToList();
        var crc = Kermit(body);
        body.Add((byte)(crc & 0xFF));
        body.Add((byte)(crc >> 8));
        body.Add(0x7F);

        var a = HfdlPduParser.ParseAcars([.. body], downlink: true)!;
        Assert.True(a.CrcOk);
        Assert.Equal('!', a.Ack);
        Assert.Equal("H1", a.Label);
        Assert.True(a.IsDownlink);
        Assert.Equal("M01A", a.MessageNumber);
        Assert.Equal("XX0123", a.FlightId);
        Assert.Equal("HELLO", a.Text);

        body[^5] ^= 1; // a text character
        Assert.False(HfdlPduParser.ParseAcars([.. body], downlink: true)!.CrcOk);
    }

    private static ushort Kermit(IEnumerable<byte> data)
    {
        var crc = 0;
        foreach (var x in data)
        {
            crc ^= x;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
        }

        return (ushort)crc;
    }
}

public sealed class HfdlAircraftIdentitiesTests
{
    private static HfdlMpdu Mpdu(string hex) =>
        (HfdlMpdu)HfdlPduParser.Parse(HfdlFrame.From(Convert.FromHexString(hex)))!;

    private static HfdlLpdu Lpdu(int type, int aircraft, byte[] body)
    {
        var octets = new byte[body.Length + 3];
        octets[0] = (byte)type;
        body.CopyTo(octets, 1);
        var crc = HfdlCoding.Crc16(octets.AsSpan(0, body.Length + 1));
        octets[^2] = (byte)crc;
        octets[^1] = (byte)(crc >> 8);
        return HfdlPduParser.ParseLpdu(octets, aircraft, downlink: false);
    }

    [Fact]
    public void Performance_data_gives_flight_and_position()
    {
        var ids = new HfdlAircraftIdentities();
        var update = Assert.Single(ids.Learn(13276, Mpdu(
            "0704F60004003191BC0DFFD14156413235362B990082C5CD6702CC840300001400187600000000078B000000059E00010000000B00000009274EC60000000000000032")));

        Assert.Equal("AVA256", update.Key);
        Assert.Equal("AVA256", update.Flight);
        Assert.Equal(13.462, update.Position!.Latitude, 3);
        Assert.Equal(4, update.GroundStationId);
    }

    [Fact]
    public void Logon_confirm_ties_later_pdus_to_the_icao_address()
    {
        var ids = new HfdlAircraftIdentities();
        // Logon confirm for ICAO A08E46 (sent bit-reversed: 05 71 62), assigned ID 37.
        var confirm = Lpdu(HfdlLpduType.LogonConfirm, 255, [0x05, 0x71, 0x62, 37, 0, 0, 0]);
        Assert.Equal(0xA08E46u, confirm.IcaoAddress);
        var mpdu = new HfdlMpdu(false, 4, true, [255], [confirm], false);
        Assert.Equal("A08E46", Assert.Single(ids.Learn(13276, mpdu)).Key);

        // An ACARS ack to aircraft 37 on the same frequency and station is now that aircraft.
        var ack = Mpdu("9184251515021615EDE60DFFFF0132AE4543AD4FCEC4B5DF7F5883D8E67FC98F0DFFFF0132AEC7ADD6544FCDB0DF7F5883DAA07FC98F00000000000000000000000000");
        var updates = ids.Learn(13276, ack);
        var first = updates.First(u => u.Icao is not null);
        Assert.Equal("A08E46", first.Key);
        Assert.NotNull(first.Registration);

        // Same ID on another frequency is someone else.
        Assert.DoesNotContain(ids.Learn(13312, ack), u => u.Key == "A08E46");
    }

    private const string PerformanceAva256 =
        "0704F60004003191BC0DFFD14156413235362B990082C5CD6702CC840300001400187600000000078B000000059E00010000000B00000009274EC60000000000000032";

    /// <summary>Performance data from aircraft <paramref name="id"/> on ground station 4, with the given flight.</summary>
    private static HfdlMpdu Performance(int id, string flight)
    {
        var lpdu = Mpdu(PerformanceAva256).Lpdus.Single(l => l.Network is HfnPerformanceData);
        var data = (HfnPerformanceData)lpdu.Network!;
        return new HfdlMpdu(true, 4, true, [id], [lpdu with { AircraftId = id, Network = data with { FlightId = flight } }], false);
    }

    private static HfdlMpdu Logon(uint icao, int id, int type = HfdlLpduType.LogonConfirm)
    {
        var lpdu = Lpdu(HfdlLpduType.LogonConfirm, 255, [0x05, 0x71, 0x62, (byte)id, 0, 0, 0]) with
        {
            Type = type,
            IcaoAddress = icao,
            AssignedAircraftId = type == HfdlLpduType.LogonConfirm ? id : null,
        };
        return new HfdlMpdu(false, 4, true, [255], [lpdu], false);
    }

    [Fact]
    public void Learning_the_address_reports_the_old_key()
    {
        var ids = new HfdlAircraftIdentities();
        Assert.Equal("AVA256", Assert.Single(ids.Learn(13276, Performance(37, "AVA256"))).Key);

        var logon = Assert.Single(ids.Learn(13276, Logon(0xA08E46, 37)));

        Assert.Equal("A08E46", logon.Key);
        Assert.Equal("AVA256", logon.PreviousKey);
        Assert.Equal("AVA256", logon.Flight);
        Assert.Null(Assert.Single(ids.Learn(13276, Performance(37, "AVA256"))).PreviousKey);
    }

    [Fact]
    public void Another_flight_on_the_id_is_another_aircraft()
    {
        var ids = new HfdlAircraftIdentities();
        ids.Learn(13276, Logon(0xA08E46, 37));
        ids.Learn(13276, Performance(37, "AVA256"));

        var next = Assert.Single(ids.Learn(13276, Performance(37, "UAL901")));

        Assert.Equal("UAL901", next.Key);
        Assert.Null(next.Icao);
        Assert.Null(next.PreviousKey);
    }

    [Fact]
    public void Another_address_on_the_id_is_another_aircraft()
    {
        var ids = new HfdlAircraftIdentities();
        ids.Learn(13276, Logon(0xA08E46, 37));
        ids.Learn(13276, Performance(37, "AVA256"));

        var next = Assert.Single(ids.Learn(13276, Logon(0xABCDEF, 37)));

        Assert.Equal("ABCDEF", next.Key);
        Assert.Null(next.Flight);
    }

    [Fact]
    public void A_logoff_to_the_broadcast_id_forgets_the_aircraft()
    {
        var ids = new HfdlAircraftIdentities();
        ids.Learn(13276, Logon(0xA08E46, 37));

        Assert.Empty(ids.Learn(13276, Logon(0xA08E46, 255, HfdlLpduType.LogoffRequest)));

        Assert.Equal("AVA256", Assert.Single(ids.Learn(13276, Performance(37, "AVA256"))).Key);
    }
}
