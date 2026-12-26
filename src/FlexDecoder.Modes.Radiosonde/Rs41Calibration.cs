using System.Buffers.Binary;

namespace FlexDecoder.Modes.Radiosonde;

/// <summary>The weather a sonde measures: null where its calibration is not complete yet or it has no such sensor.</summary>
public sealed record SondeWeather(double? TemperatureC, double? HumidityPercent, double? PressureHPa);

/// <summary>
/// One RS41's settings and calibration: an 816-byte table, sent 16 bytes a frame, so it takes 51
/// frames to collect. The sensor counts mean nothing without it. The layout and the formulas are
/// those published by the amateur radiosonde community (the rs1729 and bazjo projects).
/// </summary>
public sealed class Rs41Calibration
{
    private const int Subframes = 51;

    private readonly byte[] _table = new byte[Subframes * 16];
    private readonly bool[] _have = new bool[Subframes];

    /// <summary>Of 51, how many parts have come in.</summary>
    public int Parts { get; private set; }

    public bool IsComplete => Parts == Subframes;

    public void Add(int index, ReadOnlySpan<byte> data)
    {
        if (index is < 0 or >= Subframes || data.Length != 16)
        {
            return;
        }

        // The last part holds running values; the others do not change.
        data.CopyTo(_table.AsSpan(index * 16));
        if (!_have[index])
        {
            _have[index] = true;
            Parts++;
        }
    }

    private bool Have(int offset, int bytes)
    {
        for (var i = offset / 16; i <= (offset + bytes - 1) / 16; i++)
        {
            if (!_have[i])
            {
                return false;
            }
        }

        return true;
    }

    private double F(int offset) => BinaryPrimitives.ReadSingleLittleEndian(_table.AsSpan(offset));

    /// <summary>The model, e.g. RS41-SGP; null until received.</summary>
    public string? Model
    {
        get
        {
            if (!Have(0x218, 8))
            {
                return null;
            }

            var text = new string([.. _table.AsSpan(0x218, 8).ToArray().Where(c => c is > 0x20 and < 0x7F).Select(c => (char)c)]);
            return text.StartsWith("RS41", StringComparison.Ordinal) ? text : null;
        }
    }

    /// <summary>The frequency it was set to, Hz (in steps of 10 kHz); null until received.</summary>
    public double? FrequencyHz => Have(2, 2) ? 400e6 + (_table[3] * 40e3) + ((_table[2] >> 6) * 10e3) : null;

    public int? Firmware => Have(0x15, 2) ? BinaryPrimitives.ReadUInt16LittleEndian(_table.AsSpan(0x15)) : null;

    /// <summary>Works out what the sensors measured.</summary>
    /// <param name="altitudeM">For the pressure where the sonde does not measure it, which humidity depends on a little.</param>
    public SondeWeather Weather(ReadOnlySpan<int> counts, double pressureSensorC, double? altitudeM)
    {
        if (counts.Length < 12)
        {
            return new SondeWeather(null, null, null);
        }

        var air = Temperature(counts[0], counts[1], counts[2], 77);
        var pressure = Pressure(counts[9], counts[10], counts[11], pressureSensorC);
        var sensor = Temperature(counts[6], counts[7], counts[8], 293);
        double? humidity = air is { } t && sensor is { } h
            ? Humidity(counts[3], counts[4], counts[5], t, h, pressure ?? (altitudeM is { } a ? StandardPressure(a) : null))
            : null;
        return new SondeWeather(air, humidity, pressure);
    }

    /// <summary>
    /// A platinum resistor measured against two known ones. At <paramref name="offset"/> are the three
    /// terms of its polynomial, then this sonde's three corrections.
    /// </summary>
    private double? Temperature(double f, double f1, double f2, int offset)
    {
        if (!Have(61, 8) || !Have(offset, 24) || f2 <= f1 || f <= 0)
        {
            return null;
        }

        var low = F(61);
        var high = F(65);
        var gain = (f2 - f1) / (high - low);
        var bias = ((f1 * high) - (f2 * low)) / (f2 - f1);
        var r = ((f / gain) - bias) * F(offset + 12);
        var c = (F(offset) + (F(offset + 4) * r) + (F(offset + 8) * r * r) + F(offset + 16)) * (1 + F(offset + 20));
        return c is > -120 and < 80 ? c : null;
    }

    private double? Pressure(double f, double f1, double f2, double sensorC)
    {
        // Only the models with a P have the sensor, and coefficients for it.
        if (Model is not { } model || !model.EndsWith('P') || !Have(606, 72) || f1 == f2 || f == f1)
        {
            return null;
        }

        // Polynomial in the inverse of the relative reading (rows) and the temperature (columns);
        // terms that are not in the table are zero.
        ReadOnlySpan<int> order = [0, 4, 8, 12, 16, 20, 24, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11];
        Span<double> c = stackalloc double[25];
        c.Clear();
        for (var i = 0; i < order.Length; i++)
        {
            c[order[i]] = F(606 + (4 * i));
        }

        var x = c[24] / ((f - f1) / (f2 - f1));
        double p = 0, xj = 1;
        for (var j = 0; j < 6; j++)
        {
            p += xj * (c[4 * j] + (sensorC * (c[(4 * j) + 1] + (sensorC * (c[(4 * j) + 2] + (sensorC * c[(4 * j) + 3]))))));
            xj *= x;
        }

        return p is > 0 and < 1200 ? p : null;
    }

    /// <summary>
    /// Relative humidity at the air's temperature from a capacitor kept warmer than the air:
    /// a polynomial in its capacitance and temperature, less a pressure effect.
    /// </summary>
    private double? Humidity(double f, double f1, double f2, double airC, double sensorC, double? pressureHPa)
    {
        if (!Have(69, 8) || !Have(117, 8) || !Have(125, 168) || !Have(678, 12) || !Have(698, 48) || f2 <= f1 || F(117) == 0)
        {
            return null;
        }

        var capacitance = F(69) + ((F(73) - F(69)) * (f - f1) / (f2 - f1));
        var cp = ((capacitance / F(117)) - 1) * F(121);
        var t = (sensorC - 20) / 180;
        if (pressureHPa is { } hPa and > 0)
        {
            var bar = hPa / 1000;
            double effect = 0, power = 1;
            for (var j = 0; j < 3; j++)
            {
                var k = F(678 + (4 * j));
                effect += k * ((bar / (1 + (k * bar))) - (power / (1 + k))) * Polynomial(698 + (16 * j), 4, t);
                power *= cp;
            }

            cp -= effect;
        }

        double rh = 0, cj = 1;
        for (var j = 0; j < 7; j++)
        {
            rh += cj * Polynomial(125 + (24 * j), 6, t);
            cj *= cp;
        }

        rh *= VapourPressure(sensorC) / VapourPressure(airC);
        return double.IsFinite(rh) ? Math.Clamp(rh, 0, 100) : null;
    }

    private double Polynomial(int offset, int terms, double x)
    {
        double y = 0;
        for (var i = terms - 1; i >= 0; i--)
        {
            y = (y * x) + F(offset + (4 * i));
        }

        return y;
    }

    /// <summary>Saturation vapour pressure over water, Pa (Hyland and Wexler, 1983).</summary>
    internal static double VapourPressure(double celsius)
    {
        var k = celsius + 273.15;
        return Math.Exp((-5800.2206 / k) + 1.3914993 + (6.5459673 * Math.Log(k)) - (4.8640239e-2 * k) + (4.1764768e-5 * k * k) - (1.4452093e-8 * k * k * k));
    }

    /// <summary>Pressure at an altitude in the standard atmosphere, hPa.</summary>
    internal static double StandardPressure(double altitudeM)
    {
        var (p, t, lapse, from) = altitudeM > 32_000 ? (8.6802, 228.65, 0.0028, 32_000)
            : altitudeM > 20_000 ? (54.7489, 216.65, 0.001, 20_000)
            : altitudeM > 11_000 ? (226.321, 216.65, 0.0, 11_000)
            : (1013.25, 288.15, -0.0065, 0);
        const double G = 9.80665 * 0.0289644 / 8.31446;
        return lapse == 0
            ? p * Math.Exp(-G * (altitudeM - from) / t)
            : p * Math.Pow(1 + (lapse * (altitudeM - from) / t), -G / lapse);
    }
}
