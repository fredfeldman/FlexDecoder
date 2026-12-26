using System.Buffers.Binary;

namespace FlexDecoder.Modes.Radiosonde.Tests;

public class TelemetryTests
{
    private static Rs41Telemetry Read(byte[] sent)
    {
        Rs41Frame.Whiten(sent);
        return Rs41Telemetry.Parse(Rs41Frame.Decode(sent, [], out _)!)!;
    }

    [Fact]
    public void Position_and_velocity()
    {
        var t = Read(Sonde.Frame("S1234567", 77, 12_345, 5.5));
        Assert.Equal(("S1234567", 77, 2.7), (t.Serial, t.FrameNumber, t.BatteryVolts));
        Assert.Equal(-33.5, t.Position!.Value.Latitude, 6);
        Assert.Equal(-70.25, t.Position.Value.Longitude, 6);
        Assert.Equal(12_345, t.AltitudeM, 1);
        Assert.Equal(5.5, t.ClimbMs, 1);
        Assert.Equal(5, t.SpeedMs, 1);
        Assert.InRange(t.CourseDeg, 126, 128); // 3 south, 4 east
    }

    [Fact]
    public void Position_of_the_published_example()
    {
        // ECEF from the bazjo/RS41_Decoding notes, cm.
        var (lat, lon, alt) = Rs41Telemetry.FromEarthCentred(3977323.60, 661710.30, 4937067.42);
        Assert.InRange(lat, 50.9, 51);
        Assert.InRange(lon, 9.4, 9.5);
        Assert.InRange(alt, 0, 35_000);
        var back = Rs41Telemetry.ToEarthCentred(lat, lon, alt);
        Assert.Equal(3977323.60, back.X, 2);
        Assert.Equal(4937067.42, back.Z, 2);
    }

    [Fact]
    public void Without_a_fix_there_is_no_position()
    {
        var t = Rs41Telemetry.Parse([Sonde.Status("S1234567", 1, Sonde.Table()), new Rs41Block(0x7B, new byte[21]), new Rs41Block(0x7C, new byte[30])])!;
        Assert.Null(t.Position);
        Assert.Null(t.Time);
    }

    [Fact]
    public void Newer_firmware_sends_position_and_utc_in_one_block()
    {
        var d = new byte[38];
        Sonde.Position(52, 13, 20_000, 0, 10, -8).AsSpan(0, 18).CopyTo(d);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(18), 2026);
        new byte[] { 12, 25, 11, 59, 58, 50 }.CopyTo(d, 20);
        var t = Rs41Telemetry.Parse([Sonde.Status("X1234567", 1, Sonde.Table()), new Rs41Block(0x82, d)])!;
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 11, 59, 58, 500, TimeSpan.Zero), t.Time);
        Assert.Equal(20_000, t.AltitudeM, 1);
        Assert.Equal(-8, t.ClimbMs, 1);
        Assert.Equal(90, t.CourseDeg, 0);
    }

    [Fact]
    public void Encrypted_sondes_give_their_serial_number_only()
    {
        var t = Rs41Telemetry.Parse([Sonde.Status("N5140102", 6366, Sonde.Table()), new Rs41Block(0x80, new byte[167])])!;
        var r = new SondeLog().Add(DateTimeOffset.UnixEpoch, 402e6, t, 0, 10)!;
        Assert.Equal("RS41-SGM N5140102: position encrypted", r.Summary);
    }

    [Fact]
    public void Gps_time_is_ahead_by_the_leap_seconds()
    {
        Assert.Equal(new DateTimeOffset(2017, 1, 1, 0, 0, 0, TimeSpan.Zero), Rs41Telemetry.GpsTime(1930, 18_000));
        Assert.Equal(new DateTimeOffset(2016, 12, 31, 23, 59, 59, TimeSpan.Zero), Rs41Telemetry.GpsTime(1930, 16_000));
        Assert.Null(Rs41Telemetry.GpsTime(0, 0));
    }

    [Fact]
    public void Temperature_needs_its_calibration_and_is_right_for_stratospheric_counts()
    {
        // Counts of the frame received off the air at 28 km, with another sonde's calibration:
        // 813.4 ohm, times that sonde's correction 1.279928, gives −39.7 °C.
        int[] counts = [143637, 132630, 193349, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var c = new Rs41Calibration();
        var table = Sonde.Table("RS41-SGP");
        for (var i = 0; i < 51; i++)
        {
            Assert.Equal(i > 6, c.Weather(counts, 0, 28_000).TemperatureC is not null);
            c.Add(i, table.AsSpan(16 * i, 16));
        }

        Assert.True(c.IsComplete);
        Assert.Equal("RS41-SGP", c.Model);
        Assert.Equal(405.30e6, c.FrequencyHz);
        Assert.Equal(-39.8, c.Weather(counts, 0, 28_000).TemperatureC!.Value, 0.3);
    }

    [Fact]
    public void Standard_atmosphere_and_vapour_pressure()
    {
        Assert.Equal(1013.25, Rs41Calibration.StandardPressure(0), 2);
        Assert.Equal(264.4, Rs41Calibration.StandardPressure(10_000), 0.5);
        Assert.Equal(54.75, Rs41Calibration.StandardPressure(20_000), 0.05);
        Assert.Equal(11.72, Rs41Calibration.StandardPressure(30_000), 0.02);
        Assert.Equal(2339, Rs41Calibration.VapourPressure(20), 3.0);
        Assert.Equal(611.2, Rs41Calibration.VapourPressure(0), 1.0);
    }

    [Fact]
    public void A_burst_is_told_once_and_only_after_a_rise()
    {
        static List<SondeReport> Fly(IEnumerable<(double Alt, double Up)> flight)
        {
            var log = new SondeLog();
            return [.. flight.Select((f, i) => log.Add(DateTimeOffset.UnixEpoch.AddSeconds(i), 402e6, Read(Sonde.Frame("S1234567", i, f.Alt, f.Up)), 0, 10)!)];
        }

        var flight = Enumerable.Range(0, 30).Select(i => (30_000 + (5.0 * i), 5.0)).ToList();
        var fall = Enumerable.Range(0, 30).Select(i => (30_100 - (40.0 * i), -40.0)).ToList();
        var told = Assert.Single(Fly([.. flight, .. fall]), r => r.FirstFalling);
        Assert.Contains("balloon burst at about 30145 m", told.Summary);
        Assert.True(told.IsNews);
        Assert.DoesNotContain(Fly(fall), r => r.FirstFalling);
        Assert.Equal(4, Fly(flight).Count(r => r.IsNews) + 1); // every tenth frame
    }
}
