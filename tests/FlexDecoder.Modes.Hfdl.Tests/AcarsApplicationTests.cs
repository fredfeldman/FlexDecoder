using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Hfdl.Tests;

public class AcarsApplicationTests
{
    private const string AdsC = "/XYTGL7X.ADS.F-GXLI0725BFC82D8D46BC46CC1D0D25B0182C2CC745807725965029EF880A40B791";

    private static AcarsMessage Downlink(string label, string text) =>
        new('2', ".F-GXLI", '!', label, '3', "F67A", "AF1234", text, true, true);

    [Fact]
    public void Adsc_report_gives_a_position_in_the_current_hour()
    {
        var p = HfdlAircraftIdentities.ApplicationPosition(Downlink("B6", AdsC), new DateTimeOffset(2026, 12, 8, 10, 20, 0, TimeSpan.Zero));
        Assert.NotNull(p);
        Assert.Equal(53.085, p.Latitude, 0.01);
        Assert.Equal(8.007, p.Longitude, 0.01);
        Assert.Equal(new TimeSpan(10, 7, 15), p.UtcTime);
    }

    [Fact]
    public void Adsc_report_time_from_the_previous_hour()
    {
        // 07:15 past the hour, received at 10:01 → 09:07:15.
        var p = HfdlAircraftIdentities.ApplicationPosition(Downlink("B6", AdsC), new DateTimeOffset(2026, 12, 8, 10, 1, 0, TimeSpan.Zero));
        Assert.Equal(new TimeSpan(9, 7, 15), p!.UtcTime);
    }

    [Fact]
    public void Cpdlc_position_report_gives_a_position()
    {
        var p = HfdlAircraftIdentities.ApplicationPosition(
            Downlink("BA", "/BNECAYA.AT1.VH-OYXA10C6A8C3D9F039A55F9918031B14224C9F063411AA68F320A4F491F0545A10DD1F4A0772440B0E1"),
            DateTimeOffset.UtcNow);
        Assert.Equal(-26.572, p!.Latitude, 0.001);
        Assert.Equal(new TimeSpan(3, 6, 0), p.UtcTime);
    }

    [Fact]
    public void Summary_shows_decoded_adsc()
    {
        var text = HfdlPduFormatter.Summary(Downlink("B6", AdsC));
        Assert.Contains("ADS-C XYTGL7X: 53.085°N 8.007°E", text);
    }

    [Fact]
    public void Plain_text_is_left_alone()
    {
        Assert.Null(HfdlAircraftIdentities.ApplicationPosition(Downlink("H1", "just text"), DateTimeOffset.UtcNow));
        Assert.Contains("just text", HfdlPduFormatter.Summary(Downlink("H1", "just text")));
    }
}
