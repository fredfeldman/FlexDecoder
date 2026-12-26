using System.Buffers.Binary;
using System.Text;

namespace FlexDecoder.Modes.Radiosonde.Tests;

/// <summary>Makes the frames of a sonde in flight.</summary>
internal static class Sonde
{
    /// <summary>A calibration table; the temperature's values are those published for one sonde.</summary>
    public static byte[] Table(string model = "RS41-SG")
    {
        var t = new byte[816];
        void F(int offset, params float[] values)
        {
            foreach (var v in values)
            {
                BinaryPrimitives.WriteSingleLittleEndian(t.AsSpan(offset), v);
                offset += 4;
            }
        }

        t[2] = 0x80;
        t[3] = 132;
        F(61, 750, 1100);
        F(77, -243.9108f, 0.187654f, 8.2e-06f, 1.279928f, -0.063965678f, 0.0038336662f);
        F(293, -243.9108f, 0.187654f, 8.2e-06f, 1.3234462f, -0.01772682f, 0.0073917112f);
        Encoding.ASCII.GetBytes(model.PadRight(8, '\0')).CopyTo(t, 0x218);
        return t;
    }

    public static (double X, double Y, double Z) Velocity(double latitude, double longitude, double north, double east, double up)
    {
        var (s, c) = Math.SinCos(latitude * Math.PI / 180);
        var (sl, cl) = Math.SinCos(longitude * Math.PI / 180);
        return ((-north * s * cl) - (east * sl) + (up * c * cl), (-north * s * sl) + (east * cl) + (up * c * sl), (north * c) + (up * s));
    }

    public static byte[] Position(double latitude, double longitude, double altitude, double north, double east, double up)
    {
        var d = new byte[21];
        var (x, y, z) = Rs41Telemetry.ToEarthCentred(latitude, longitude, altitude);
        var (vx, vy, vz) = Velocity(latitude, longitude, north, east, up);
        double[] p = [x, y, z], v = [vx, vy, vz];
        for (var i = 0; i < 3; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4 * i), (int)Math.Round(100 * p[i]));
            BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(12 + (2 * i)), (short)Math.Round(100 * v[i]));
        }

        d[18] = 9;
        return d;
    }

    public static Rs41Block Status(string serial, int number, byte[] table)
    {
        var d = new byte[40];
        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)number);
        Encoding.ASCII.GetBytes(serial).CopyTo(d, 2);
        d[10] = 27;
        d[22] = 50;
        d[23] = (byte)(number % 51);
        table.AsSpan(16 * (number % 51), 16).CopyTo(d.AsSpan(24));
        return new Rs41Block(0x79, d);
    }

    public static byte[] Frame(string serial, int number, double altitude = 1000, double up = 5) => Rs41Frame.Encode(
    [
        Status(serial, number, Table()),
        new Rs41Block(0x7B, Position(-33.5, -70.25, altitude, -3, 4, up)),
    ]);
}
