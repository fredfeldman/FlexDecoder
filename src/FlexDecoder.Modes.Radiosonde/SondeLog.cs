using System.Globalization;

namespace FlexDecoder.Modes.Radiosonde;

public enum SondePhase
{
    /// <summary>No position yet, or hardly any vertical movement.</summary>
    Level,
    Rising,

    /// <summary>The balloon has burst, or was cut loose.</summary>
    Falling,
}

/// <summary>One frame of a sonde, with what earlier ones have told about it.</summary>
/// <param name="FirstFalling">The first frame that shows it falling.</param>
/// <param name="IsNews">Worth a line in the message list: a frame comes every second.</param>
public sealed record SondeReport(
    DateTimeOffset Time,
    double FrequencyHz,
    Rs41Telemetry Telemetry,
    SondeWeather Weather,
    string? Model,
    SondePhase Phase,
    double? HighestM,
    int CalibrationParts,
    int CorrectedBytes,
    double SnrDb,
    bool FirstFalling,
    bool IsNews)
{
    public string Name => Model ?? "RS41";

    public string Summary
    {
        get
        {
            var t = Telemetry;
            var parts = new List<string>();
            if (FirstFalling && HighestM is { } top)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"balloon burst at about {top:0} m"));
            }

            if (t.Position is { } p)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{Math.Abs(p.Latitude):0.0000}°{(p.Latitude >= 0 ? 'N' : 'S')} {Math.Abs(p.Longitude):0.0000}°{(p.Longitude >= 0 ? 'E' : 'W')}"));
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{t.AltitudeM:0} m"));
                parts.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{(Phase == SondePhase.Level ? "level" : (Phase == SondePhase.Rising ? "rising " : "falling ") + Math.Abs(t.ClimbMs).ToString("0.0", CultureInfo.InvariantCulture) + " m/s")}"));
            }
            else
            {
                parts.Add(t.Encrypted ? "position encrypted" : "no position");
            }

            if (Weather.TemperatureC is { } c)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{c:0.0} °C"));
            }

            if (Weather.HumidityPercent is { } h)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{h:0} % RH"));
            }

            if (Weather.PressureHPa is { } hPa)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{hPa:0.0} hPa"));
            }

            return $"{Name} {t.Serial}: {string.Join(", ", parts)}";
        }
    }

    public IReadOnlyList<KeyValuePair<string, string>> Fields
    {
        get
        {
            var t = Telemetry;
            var fields = new List<KeyValuePair<string, string>>();
            void Add(string name, FormattableString value) => fields.Add(new(name, value.ToString(CultureInfo.InvariantCulture)));
            Add("Sonde", $"Vaisala {Name}");
            Add("Serial number", $"{t.Serial}");
            Add("Frame", $"{t.FrameNumber}");
            if (t.Time is { } time)
            {
                Add("Sonde's time", $"{time.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z");
            }

            if (t.Position is { } p)
            {
                Add("Position", $"{p.Latitude:0.00000}, {p.Longitude:0.00000}");
                Add("Altitude", $"{t.AltitudeM:0} m (WGS-84)");
                Add("Vertical speed", $"{t.ClimbMs:+0.0;-0.0;0.0} m/s");
                Add("Drifting", $"{t.SpeedMs:0.0} m/s towards {t.CourseDeg:0}° (the wind blows from {(t.CourseDeg + 180) % 360:0}°)");
            }
            else if (t.Encrypted)
            {
                Add("Position", $"encrypted (RS41-SGM)");
            }

            if (HighestM is { } top)
            {
                Add("Highest heard", $"{top:0} m");
            }

            if (Weather.TemperatureC is { } c)
            {
                Add("Temperature", $"{c:0.0} °C");
            }

            if (Weather.HumidityPercent is { } h)
            {
                Add("Relative humidity", $"{h:0.0} %");
            }

            if (Weather.PressureHPa is { } hPa)
            {
                Add("Pressure", $"{hPa:0.00} hPa");
            }

            if (CalibrationParts < 51 && !t.Encrypted)
            {
                Add("Calibration", $"{CalibrationParts} of 51 parts received; temperature and humidity need more of them");
            }

            if (t.Satellites is { } n)
            {
                Add("Satellites", $"{n}");
            }

            Add("Battery", $"{t.BatteryVolts:0.0} V");
            if (t.ExtraData is { Length: > 0 } extra)
            {
                Add("Attached instrument", $"{extra}");
            }

            Add("Frequency", $"{FrequencyHz / 1e6:0.0000} MHz");
            Add("Bytes corrected", $"{CorrectedBytes}");
            return fields;
        }
    }
}

/// <summary>
/// What is known of each sonde heard, by serial number: its calibration, how high it got, and
/// when it was last heard. Shared by a mode's channels; safe to use from their threads.
/// </summary>
internal sealed class SondeLog
{
    /// <summary>Between lines in the message list for one sonde: every tenth frame, whose times waver a little.</summary>
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(9.5);

    private const int MaxSondes = 200;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, State> _sondes = [];

    private sealed class State
    {
        public Rs41Calibration Calibration { get; } = new();

        public DateTimeOffset Heard { get; set; }

        public DateTimeOffset Told { get; set; } = DateTimeOffset.MinValue;

        public double? Highest { get; set; }

        /// <summary>Heard rising: without that, the highest heard is not where the balloon burst.</summary>
        public bool Rose { get; set; }

        public bool Fell { get; set; }
    }

    /// <summary>Takes in a frame; null if that one or a later one has already been heard, on another channel or stream.</summary>
    public SondeReport? Add(DateTimeOffset time, double frequencyHz, Rs41Telemetry t, int corrected, double snrDb)
    {
        lock (_lock)
        {
            if (!_sondes.TryGetValue(t.Serial, out var s))
            {
                if (_sondes.Count >= MaxSondes)
                {
                    _sondes.Remove(_sondes.MinBy(x => x.Value.Heard).Key);
                }

                _sondes[t.Serial] = s = new State();
            }
            else if (time - s.Heard < TimeSpan.FromSeconds(0.5) && time - s.Heard > TimeSpan.FromSeconds(-30))
            {
                return null;
            }

            s.Heard = time;
            s.Calibration.Add(t.SubframeIndex, t.Subframe);
            if (t.Position is not null)
            {
                s.Highest = Math.Max(s.Highest ?? double.MinValue, t.AltitudeM);
            }

            // Balloons bob: falling means fast, and well below the highest point.
            var phase = t.Position is null || Math.Abs(t.ClimbMs) < 1 ? SondePhase.Level
                : t.ClimbMs > 0 ? SondePhase.Rising : SondePhase.Falling;
            var below = s.Highest - t.AltitudeM;
            s.Rose |= phase == SondePhase.Rising;
            var first = s.Rose && !s.Fell && phase == SondePhase.Falling && t.ClimbMs < -3 && below is > 50 and < 2000;
            s.Fell |= first;
            var weather = t.Sensors is { } counts
                ? s.Calibration.Weather(counts, t.SensorTemperature, t.Position is null ? null : t.AltitudeM)
                : new SondeWeather(null, null, null);

            // Backwards too: a recording may be played again.
            var news = first || (time - s.Told).Duration() >= Between;
            if (news)
            {
                s.Told = time;
            }

            return new SondeReport(time, frequencyHz, t, weather, t.Encrypted ? "RS41-SGM" : s.Calibration.Model, phase, s.Highest,
                s.Calibration.Parts, corrected, snrDb, first, news);
        }
    }
}
