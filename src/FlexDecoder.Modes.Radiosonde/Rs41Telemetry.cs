using System.Buffers.Binary;
using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Radiosonde;

/// <summary>What one frame of an RS41 says, before the measurements are worked out.</summary>
public sealed record Rs41Telemetry
{
    /// <summary>The serial number, e.g. P2740387: also printed on the sonde.</summary>
    public required string Serial { get; init; }

    public required int FrameNumber { get; init; }

    public double BatteryVolts { get; init; }

    /// <summary>Its position is encrypted (the military RS41-SGM).</summary>
    public bool Encrypted { get; init; }

    /// <summary>UTC, from the sonde's satellite receiver.</summary>
    public DateTimeOffset? Time { get; init; }

    public GeoPosition? Position { get; init; }

    /// <summary>Above the WGS-84 ellipsoid, m.</summary>
    public double AltitudeM { get; init; }

    public double ClimbMs { get; init; }

    /// <summary>Over the ground, m/s.</summary>
    public double SpeedMs { get; init; }

    /// <summary>The way it is drifting, degrees from north.</summary>
    public double CourseDeg { get; init; }

    public int? Satellites { get; init; }

    /// <summary>The twelve sensor counts (three each of temperature, humidity, humidity sensor's temperature, pressure).</summary>
    internal int[]? Sensors { get; init; }

    /// <summary>Of the pressure sensor, °C.</summary>
    internal double SensorTemperature { get; init; }

    internal int SubframeIndex { get; init; }

    internal byte[] Subframe { get; init; } = [];

    /// <summary>Data of an attached instrument (e.g. an ozone sonde), as text.</summary>
    public string? ExtraData { get; init; }

    private const int StatusBlock = 0x79, SensorBlock = 0x7A, PositionBlock = 0x7B, TimeBlock = 0x7C, ExtraBlock = 0x7E,
        EncryptedBlock = 0x80, PositionTimeBlock = 0x82;

    /// <summary>Reads a frame's blocks; null without a status block, which carries the serial number.</summary>
    public static Rs41Telemetry? Parse(IReadOnlyList<Rs41Block> blocks)
    {
        Rs41Telemetry? t = null;
        foreach (var b in blocks)
        {
            ReadOnlySpan<byte> d = b.Data;
            switch (b.Type)
            {
                case StatusBlock when d.Length >= 40:
                    var serial = d.Slice(2, 8);
                    if (serial.ContainsAnyExceptInRange((byte)'0', (byte)'Z'))
                    {
                        return null;
                    }

                    t = new Rs41Telemetry
                    {
                        FrameNumber = BinaryPrimitives.ReadUInt16LittleEndian(d),
                        Serial = System.Text.Encoding.ASCII.GetString(serial),
                        BatteryVolts = d[10] / 10.0,
                        SubframeIndex = d[23],
                        Subframe = d.Slice(24, 16).ToArray(),
                    };
                    break;

                case SensorBlock when d.Length >= 40 && t is not null:
                    var sensors = new int[12];
                    for (var i = 0; i < 12; i++)
                    {
                        sensors[i] = d[3 * i] | (d[(3 * i) + 1] << 8) | (d[(3 * i) + 2] << 16);
                    }

                    t = t with { Sensors = sensors, SensorTemperature = BinaryPrimitives.ReadInt16LittleEndian(d[38..]) / 100.0 };
                    break;

                case TimeBlock when d.Length >= 6 && t is not null:
                    t = t with { Time = GpsTime(BinaryPrimitives.ReadUInt16LittleEndian(d), BinaryPrimitives.ReadUInt32LittleEndian(d[2..])) };
                    break;

                case PositionBlock when d.Length >= 21 && t is not null:
                    t = Place(t, d) with { Satellites = d[18] };
                    break;

                case PositionTimeBlock when d.Length >= 26 && t is not null:
                    t = Place(t, d);
                    var year = BinaryPrimitives.ReadUInt16LittleEndian(d[18..]);
                    if (year is >= 2015 and < 2100 && d[20] is >= 1 and <= 12 && d[21] >= 1 && d[21] <= DateTime.DaysInMonth(year, d[20])
                        && d[22] < 24 && d[23] < 60 && d[24] < 60)
                    {
                        t = t with { Time = new DateTimeOffset(year, d[20], d[21], d[22], d[23], d[24], d[25] < 100 ? d[25] * 10 : 0, TimeSpan.Zero) };
                    }

                    break;

                case EncryptedBlock when t is not null:
                    t = t with { Encrypted = true };
                    break;

                case ExtraBlock when d.Length > 1 && t is not null:
                    // The first byte numbers the instrument in the chain; the rest is its text.
                    var text = new string([.. d[1..].ToArray().Where(c => c is >= 0x20 and < 0x7F).Select(c => (char)c)]);
                    t = t with { ExtraData = t.ExtraData is null ? text : t.ExtraData + " " + text };
                    break;
            }
        }

        return t;
    }

    /// <summary>GPS week and milliseconds to UTC: GPS time runs ahead by the leap seconds since 1980.</summary>
    internal static DateTimeOffset? GpsTime(int week, uint milliseconds)
    {
        if (week is < 1700 or > 6000 || milliseconds >= 7 * 86_400_000u)
        {
            return null;
        }

        var gps = new DateTimeOffset(1980, 1, 6, 0, 0, 0, TimeSpan.Zero).AddDays(7 * week).AddMilliseconds(milliseconds);
        var leap = gps < new DateTimeOffset(2015, 7, 1, 0, 0, 17, TimeSpan.Zero) ? 16
            : gps < new DateTimeOffset(2017, 1, 1, 0, 0, 18, TimeSpan.Zero) ? 17 : 18;
        return gps.AddSeconds(-leap);
    }

    /// <summary>Position (cm) and velocity (cm/s) in earth-centred coordinates.</summary>
    private static Rs41Telemetry Place(Rs41Telemetry t, ReadOnlySpan<byte> d)
    {
        var x = BinaryPrimitives.ReadInt32LittleEndian(d) / 100.0;
        var y = BinaryPrimitives.ReadInt32LittleEndian(d[4..]) / 100.0;
        var z = BinaryPrimitives.ReadInt32LittleEndian(d[8..]) / 100.0;
        var r = Math.Sqrt((x * x) + (y * y) + (z * z));
        if (r is < 6_350_000 or > 6_440_000)
        {
            return t; // no fix: the receiver sends zeros
        }

        var (latitude, longitude, altitude) = FromEarthCentred(x, y, z);
        var vx = BinaryPrimitives.ReadInt16LittleEndian(d[12..]) / 100.0;
        var vy = BinaryPrimitives.ReadInt16LittleEndian(d[14..]) / 100.0;
        var vz = BinaryPrimitives.ReadInt16LittleEndian(d[16..]) / 100.0;
        var (sinLat, cosLat) = Math.SinCos(latitude * Math.PI / 180);
        var (sinLon, cosLon) = Math.SinCos(longitude * Math.PI / 180);
        var north = (-vx * sinLat * cosLon) - (vy * sinLat * sinLon) + (vz * cosLat);
        var east = (-vx * sinLon) + (vy * cosLon);
        return t with
        {
            Position = new GeoPosition(latitude, longitude),
            AltitudeM = altitude,
            ClimbMs = (vx * cosLat * cosLon) + (vy * cosLat * sinLon) + (vz * sinLat),
            SpeedMs = Math.Sqrt((north * north) + (east * east)),
            CourseDeg = ((Math.Atan2(east, north) * 180 / Math.PI) + 360) % 360,
        };
    }

    private const double A = 6_378_137.0;
    private const double E2 = 0.00669437999014;

    /// <summary>Earth-centred coordinates to WGS-84 degrees and height.</summary>
    internal static (double Latitude, double Longitude, double Altitude) FromEarthCentred(double x, double y, double z)
    {
        var p = Math.Sqrt((x * x) + (y * y));
        var latitude = Math.Atan2(z, p * (1 - E2));
        double altitude = 0;
        for (var i = 0; i < 6; i++)
        {
            var (s, c) = Math.SinCos(latitude);
            var n = A / Math.Sqrt(1 - (E2 * s * s));
            altitude = (p * c) + (z * s) - (A * A / n);
            latitude = Math.Atan2(z, p * (1 - (E2 * n / (n + altitude))));
        }

        return (latitude * 180 / Math.PI, Math.Atan2(y, x) * 180 / Math.PI, altitude);
    }

    internal static (double X, double Y, double Z) ToEarthCentred(double latitude, double longitude, double altitude)
    {
        var (s, c) = Math.SinCos(latitude * Math.PI / 180);
        var (sl, cl) = Math.SinCos(longitude * Math.PI / 180);
        var n = A / Math.Sqrt(1 - (E2 * s * s));
        return ((n + altitude) * c * cl, (n + altitude) * c * sl, ((n * (1 - E2)) + altitude) * s);
    }
}
