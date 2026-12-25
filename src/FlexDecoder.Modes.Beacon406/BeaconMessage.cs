using System.Globalization;
using FlexDecoder.Core.Model;
using FlexDecoder.Modes.Fsk.Dsc;

namespace FlexDecoder.Modes.Beacon406;

/// <summary>What a first-generation beacon message says (C/S T.001 Annex A).</summary>
/// <param name="HexId">The beacon's 15-digit identification: bits 26–85 with the position set to its default.</param>
/// <param name="Hex">The message, bit 25 to the end, 22 or 30 digits.</param>
/// <param name="Kind">"EPIRB", "ELT", "ELT(DT)", "PLB", "Ship security", or "Beacon" where the message does not say.</param>
/// <param name="Protocol">The coding protocol, e.g. "Standard location, serial".</param>
/// <param name="Identity">Who or what it is, in a few words: "MMSI 227123456", "aircraft 3C6444", "serial 173"; null if not given.</param>
/// <param name="Position">The position it sent, or null.</param>
/// <param name="ResolutionM">How far the position may be out by its coding alone, m north-south.</param>
/// <param name="IsSelfTest">Sent with the self-test synchronisation: not an alert.</param>
/// <param name="IsTestCoded">Coded with a test protocol (or an orbitography or system beacon): not an alert.</param>
/// <param name="IsCancellation">An ELT(DT) withdrawing its alert.</param>
public sealed record BeaconMessage(
    string HexId,
    string Hex,
    string Kind,
    string Protocol,
    int CountryCode,
    string? Country,
    string? Identity,
    GeoPosition? Position,
    double? ResolutionM,
    bool IsSelfTest,
    bool IsTestCoded,
    bool IsCancellation,
    IReadOnlyList<KeyValuePair<string, string>> Fields)
{
    /// <summary>A beacon asking for help: neither a test nor a cancellation.</summary>
    public bool IsAlert => !IsSelfTest && !IsTestCoded && !IsCancellation;

    public string Status =>
        IsSelfTest ? "self-test"
        : IsTestCoded ? "test"
        : IsCancellation ? "alert cancelled"
        : "DISTRESS ALERT";

    public string Summary
    {
        get
        {
            var s = $"{Kind} {Status}: {HexId}, {Country ?? $"country {CountryCode:000}"}";
            if (Identity is not null)
            {
                s += ", " + Identity;
            }

            if (Position is { } p)
            {
                s += ", " + BeaconParser.Format(p);
            }

            return s;
        }
    }
}

/// <summary>Reads the fields of a beacon message whose BCH codes have been checked.</summary>
public static class BeaconParser
{
    private const double MetresPerMinute = 1852;

    /// <param name="m">The corrected bits.</param>
    /// <param name="secondFieldValid">
    /// The second protected field's code checked. When it did not, nothing in that field is used:
    /// the position is the coarse one of the first field.
    /// </param>
    public static BeaconMessage Parse(BeaconBits m, bool secondFieldValid = true)
    {
        var r = new Reader(m, m.IsLong && secondFieldValid);
        if (m[26])
        {
            r.User();
        }
        else if (m.IsLong)
        {
            r.Location();
        }
        else
        {
            // Short messages with a location protocol are no longer allowed; their fields are not defined.
            r.Protocol = "Short location (obsolete)";
        }

        return r.Finish(!secondFieldValid && m.IsLong);
    }

    /// <summary>
    /// Whether the first field could have been sent: an assigned country code, a protocol in use,
    /// a position on the globe or none. Random bits pass about one time in ten.
    /// </summary>
    internal static bool IsPlausible(BeaconBits m)
    {
        if (Mmsi.Country(m.U(27, 36).ToString("000", CultureInfo.InvariantCulture)) is null)
        {
            return false;
        }

        if (m[26])
        {
            // The orbitography beacons have fields of their own; the code for second-generation beacons is never sent.
            return m.U(37, 39) != 0b101 && (m.U(37, 39) != 0b011 || m.U(40, 42) is not (0b101 or 0b111));
        }

        if (!m.IsLong)
        {
            return false;
        }

        // Latitude and longitude, each a flag, then a magnitude that is all ones when not known.
        static bool Valid(ulong value, ulong most, int bits) => value <= most || value == (1UL << bits) - 1;
        return m.U(37, 40) switch
        {
            0b0000 or 0b0001 => false,
            0b1101 or 0b1001 => m.U(67, 85) == 0b1_11111010_1_111111010
                || (Valid(m.U(68, 75), 180, 8) && Valid(m.U(77, 85), 360, 9)),
            0b1000 or 0b1010 or 0b1011 or 0b1111 => Valid(m.U(60, 66), 90, 7) && Valid(m.U(73, 80), 180, 8)
                && m.U(67, 71) < 30 && m.U(81, 85) < 30,
            _ => Valid(m.U(66, 74), 360, 9) && Valid(m.U(76, 85), 720, 10),
        };
    }

    /// <summary>Whether the second field of a long message could have been sent: its fixed bits and the range of its offsets.</summary>
    internal static bool IsSecondFieldPlausible(BeaconBits m)
    {
        if (m[26])
        {
            return m.U(37, 39) is 0b000 or 0b100
                || ((m.U(109, 115) is <= 90 or 127) && (m.U(121, 128) is <= 180 or 255) && m.U(116, 119) < 15 && m.U(129, 132) < 15);
        }

        return m.U(37, 40) switch
        {
            0b1101 or 0b1001 => true,
            0b1000 or 0b1010 or 0b1011 or 0b1111 => m.U(107, 109) == 0b110,
            _ => m.U(107, 110) == 0b1101 && m.U(114, 118) <= 30 && m.U(124, 128) <= 30,
        };
    }

    internal static string Format(GeoPosition p)
    {
        static string Part(double v, char plus, char minus, int digits)
        {
            // In whole seconds, so 59.99″ never prints as 60.
            var s = (long)Math.Round(Math.Abs(v) * 3600);
            return string.Create(CultureInfo.InvariantCulture,
                $"{(s / 3600).ToString("D" + digits, CultureInfo.InvariantCulture)}°{s / 60 % 60:00}′{s % 60:00}″{(v < 0 ? minus : plus)}");
        }

        return $"{Part(p.Latitude, 'N', 'S', 2)} {Part(p.Longitude, 'E', 'W', 3)}";
    }

    private sealed class Reader(BeaconBits m, bool second)
    {
        private readonly List<KeyValuePair<string, string>> _fields = [];
        private readonly BeaconBits _id = CopyOf(m);
        private readonly int _country = (int)m.U(27, 36);
        private GeoPosition? _position;
        private double? _resolution;
        private string? _identity;
        private string _kind = "Beacon";
        private bool _test, _cancelled;

        public string Protocol { get; set; } = "Unknown";

        private static BeaconBits CopyOf(BeaconBits m) => new(m.ToArray());

        private void Add(string name, string value) => _fields.Add(new(name, value));

        private void Homing(bool on) => Add("Homing", on ? "121.5 MHz" : "none or other");

        private void Source(bool isInternal) => Add("Position from", isInternal ? "the beacon's own receiver" : "an external device");

        public BeaconMessage Finish(bool secondFailed)
        {
            var country = Mmsi.Country(_country.ToString("000", CultureInfo.InvariantCulture));
            var hexId = _id.U(26, 85).ToString("X15", CultureInfo.InvariantCulture);
            var result = new BeaconMessage(hexId, m.ToHex(), _kind, Protocol, _country, country, _identity, _position,
                _resolution, m[17], _test, _cancelled, _fields);
            List<KeyValuePair<string, string>> head =
            [
                new("Beacon", _kind),
                new("Status", result.Status),
                new("Hex ID", hexId),
                new("Country", country is null ? $"{_country:000}" : $"{country} ({_country:000})"),
                new("Protocol", Protocol),
            ];
            if (_position is { } p)
            {
                head.Add(new("Position", Format(p)));
                head.Add(new("Position accuracy", _resolution < 1000 ? $"±{_resolution:0} m" : string.Create(CultureInfo.InvariantCulture, $"±{_resolution / 1000:0} km")));
            }

            _fields.InsertRange(0, head);
            if (secondFailed && Protocol != "Orbitography")
            {
                Add("Note", "The second part of the message was damaged and is not used");
            }

            return result;
        }

        // ---- User protocols -------------------------------------------------------------------

        public void User()
        {
            var code = (int)m.U(37, 39);
            var maritime = false;
            switch (code)
            {
                case 0b010:
                    Protocol = "Maritime user";
                    _kind = "EPIRB";
                    maritime = true;
                    CallSignOrMmsi(m.Text(40, 6).Trim());
                    Add("Beacon number", m.Text(76, 1));
                    break;

                case 0b110:
                    Protocol = "Radio call sign user";
                    _kind = "EPIRB";
                    maritime = true;
                    var last = string.Concat(Enumerable.Range(0, 3).Select(i => m.U(64 + (4 * i), 67 + (4 * i)))
                        .Select(d => d < 10 ? (char)('0' + d) : d == 10 ? ' ' : '?'));
                    CallSign((m.Text(40, 4) + last).Trim());
                    Add("Beacon number", m.Text(76, 1));
                    break;

                case 0b001:
                    Protocol = "Aviation user";
                    _kind = "ELT";
                    var registration = m.Text(40, 7).Trim();
                    _identity = "aircraft " + registration;
                    Add("Aircraft registration", registration);
                    Add("ELT number", (m.U(82, 83) + 1).ToString(CultureInfo.InvariantCulture));
                    break;

                case 0b011:
                    maritime = Serial();
                    break;

                case 0b100:
                    Protocol = "National user";
                    Add("National data", m.U(40, 85).ToString("X12", CultureInfo.InvariantCulture));
                    if (second)
                    {
                        Add("National data 2", m.U(107, 132).ToString("X7", CultureInfo.InvariantCulture));
                    }

                    return;

                case 0b111:
                    Protocol = "Test user";
                    _test = true;
                    Add("Test data", m.U(40, 85).ToString("X12", CultureInfo.InvariantCulture));
                    break;

                case 0b000:
                    Protocol = "Orbitography";
                    _kind = "System beacon";
                    _test = true;
                    Add("Orbitography data", m.U(40, 85).ToString("X12", CultureInfo.InvariantCulture));
                    return;

                default:
                    Protocol = "Reserved (second generation)";
                    return;
            }

            if (code != 0b111)
            {
                Add("Homing", m.U(84, 85) switch
                {
                    0 => "none",
                    1 => "121.5 MHz",
                    2 => "9 GHz radar transponder (SART)",
                    _ => "other",
                });
            }

            if (m.IsLong)
            {
                UserPosition();
            }
            else if (code != 0b111)
            {
                Emergency(maritime);
            }
        }

        /// <summary>The serial user protocol; returns whether the beacon is a maritime one.</summary>
        private bool Serial()
        {
            var type = m.U(40, 42);
            (Protocol, _kind) = type switch
            {
                0b000 => ("Serial user", "ELT"),
                0b001 => ("Serial user, aircraft operator", "ELT"),
                0b010 => ("Serial user, float-free", "EPIRB"),
                0b100 => ("Serial user, not float-free", "EPIRB"),
                0b110 => ("Serial user", "PLB"),
                0b011 => ("Serial user, aircraft address", "ELT"),
                _ => ("Serial user, spare type", "Beacon"),
            };
            switch (type)
            {
                case 0b011:
                    Aircraft(m.U(44, 67));
                    Add("ELT number", (m.U(68, 73) + 1).ToString(CultureInfo.InvariantCulture));
                    break;
                case 0b001:
                    Operator(m.Text(44, 3), m.U(62, 73));
                    break;
                default:
                    SerialNumber(m.U(44, 63));
                    break;
            }

            if (m[43])
            {
                Add("Type approval", m.U(74, 83).ToString(CultureInfo.InvariantCulture));
            }

            return type is 0b010 or 0b100;
        }

        /// <summary>Latitude and longitude to 4 minutes in the second field of a user-location message.</summary>
        private void UserPosition()
        {
            Protocol = Protocol.Replace("user", "user-location", StringComparison.Ordinal);
            if (!second)
            {
                return;
            }

            if (Place(m[108], m.U(109, 115) * 60.0 + (m.U(116, 119) * 4), m[120], m.U(121, 128) * 60.0 + (m.U(129, 132) * 4), 2))
            {
                Source(m[107]);
            }
        }

        private void Emergency(bool maritime)
        {
            Add("Activation", m[108] ? "automatic or manual" : "manual only");
            if (!m[107])
            {
                return;
            }

            var code = m.U(109, 112);
            if (maritime)
            {
                Add("Nature of distress", code switch
                {
                    0 => "unspecified distress",
                    1 => "fire or explosion",
                    2 => "flooding",
                    3 => "collision",
                    4 => "grounding",
                    5 => "listing, in danger of capsizing",
                    6 => "sinking",
                    7 => "disabled and adrift",
                    8 => "abandoning ship",
                    _ => $"spare code {code}",
                });
                return;
            }

            List<string> what = [];
            if (m[109])
            {
                what.Add("fire");
            }

            if (m[110])
            {
                what.Add("medical help required");
            }

            if (m[111])
            {
                what.Add("disabled");
            }

            Add("Nature of distress", what.Count > 0 ? string.Join(", ", what) : "not specified");
        }

        // ---- Location protocols ---------------------------------------------------------------

        public void Location()
        {
            var code = (int)m.U(37, 40);
            switch (code)
            {
                case 0b0010:
                    Protocol = "Standard location, MMSI";
                    _kind = "EPIRB";
                    Ship(m.U(41, 60));
                    Add("Beacon number", m.U(61, 64).ToString(CultureInfo.InvariantCulture));
                    break;
                case 0b1100:
                    Protocol = "Standard location, ship security";
                    _kind = "Ship security";
                    Ship(m.U(41, 60));
                    break;
                case 0b0011:
                    Protocol = "Standard location, aircraft address";
                    _kind = "ELT";
                    Aircraft(m.U(41, 64));
                    break;
                case 0b0101:
                    Protocol = "Standard location, aircraft operator";
                    _kind = "ELT";
                    Operator(m.ShortText(41, 3), m.U(56, 64));
                    break;
                case 0b0100 or 0b0110 or 0b0111:
                    Protocol = "Standard location, serial";
                    _kind = code switch { 0b0100 => "ELT", 0b0110 => "EPIRB", _ => "PLB" };
                    SerialNumber(m.U(51, 64), m.U(41, 50));
                    break;
                case 0b1110:
                    Protocol = "Standard location, test";
                    _test = true;
                    Add("Test data", m.U(41, 64).ToString("X6", CultureInfo.InvariantCulture));
                    break;
                case 0b1000 or 0b1010 or 0b1011 or 0b1111:
                    Protocol = code == 0b1111 ? "National location, test" : "National location";
                    _kind = code switch { 0b1000 => "ELT", 0b1010 => "EPIRB", 0b1011 => "PLB", _ => "Beacon" };
                    _test = code == 0b1111;
                    SerialNumber(m.U(41, 58));
                    NationalPosition();
                    return;
                case 0b1101:
                    ReturnLink();
                    return;
                case 0b1001:
                    DistressTracking();
                    return;
                default:
                    Protocol = $"Spare location protocol {code}";
                    return;
            }

            StandardPosition();
        }

        private void StandardPosition()
        {
            _id.Set(65, 85, 0b0_111111111_0_1111111111);
            var lat = m.U(66, 74) * 15.0;
            var lon = m.U(76, 85) * 15.0;
            var fine = second && m.U(107, 109) == 0b110
                && Offset(ref lat, 113, 5) & Offset(ref lon, 123, 5);
            Place(m[65], lat, m[75], lon, fine ? 2 / 60.0 : 7.5);
            if (second)
            {
                if (_position is not null)
                {
                    Source(m[111]);
                }

                Homing(m[112]);
            }
        }

        private void NationalPosition()
        {
            _id.Set(59, 85, 0b0_1111111_00000_0_11111111_00000);
            var lat = (m.U(60, 66) * 60.0) + (m.U(67, 71) * 2);
            var lon = (m.U(73, 80) * 60.0) + (m.U(81, 85) * 2);
            var fine = second && m.U(107, 110) == 0b1101
                && Offset(ref lat, 113, 2) & Offset(ref lon, 120, 2);
            Place(m[59], lat, m[72], lon, fine ? 2 / 60.0 : 1);
            if (second)
            {
                if (_position is not null)
                {
                    Source(m[111]);
                }

                Homing(m[112]);
                var national = m[110] ? m.U(127, 132) : m.U(113, 132);
                if (national != 0)
                {
                    Add("National data", national.ToString("X", CultureInfo.InvariantCulture));
                }
            }
        }

        /// <summary>Return Link Service: beacons that are told their alert was received.</summary>
        private void ReturnLink()
        {
            Protocol = "Return link location (RLS)";
            var type = m.U(41, 42);
            _test = type == 0b11;
            if (m.U(43, 46) == 0b1111)
            {
                _kind = type switch { 0b00 or 0b01 => "EPIRB", 0b10 => "PLB", _ => "Beacon" };
                Ship(m.U(47, 66));
                if (type < 2)
                {
                    Add("Beacon number", (type + 1).ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                (_kind, var series) = type switch { 0b00 => ("ELT", 2000), 0b01 => ("EPIRB", 1000), 0b10 => ("PLB", 3000), _ => ("Beacon", 0) };
                SerialNumber(m.U(53, 66), m.U(43, 52) + (ulong)series);
            }

            HalfDegreePosition(second);
            if (!second)
            {
                return;
            }

            if (_position is not null)
            {
                Source(m[107]);
            }

            Homing(m[108]);
            Add("Return link", (m[109], m[110]) switch
            {
                (true, true) => "accepts automatic and manual replies",
                (true, false) => "accepts automatic replies",
                (false, true) => "accepts manual replies",
                _ => "accepts no replies (not valid)",
            });
            Add("Reply received", (m[111], m[112]) switch
            {
                (true, true) => "automatic and manual",
                (true, false) => "automatic",
                (false, true) => "manual",
                _ => "not yet",
            });
            Add("Return link provider", m.U(113, 114) switch { 0b01 => "Galileo", 0b10 => "GLONASS", _ => "other" });
        }

        /// <summary>ELT(DT): distress tracking of an aircraft in flight.</summary>
        private void DistressTracking()
        {
            Protocol = "Distress tracking location";
            _kind = "ELT(DT)";
            var id = m.U(43, 66);
            _test = id is 0 or 0xFFFFFF;
            if (_test)
            {
                Add("Test data", id.ToString("X6", CultureInfo.InvariantCulture));
            }
            else
            {
                switch (m.U(41, 42))
                {
                    case 0b00:
                        Aircraft(id);
                        break;
                    case 0b01:
                        Operator(m.ShortText(43, 3), m.U(58, 66));
                        break;
                    case 0b10:
                        SerialNumber(m.U(53, 66), m.U(43, 52));
                        break;
                }
            }

            _cancelled = m.U(67, 85) == 0b1_11111010_1_111111010;
            if (_cancelled)
            {
                _id.Set(67, 85, 0b0_11111111_0_111111111);
                return;
            }

            var freshness = m.U(113, 114);
            HalfDegreePosition(second && freshness != 0);
            if (!second)
            {
                return;
            }

            Add("Activation", m.U(107, 108) switch { 0b00 => "manual", 0b01 => "automatic, by the beacon", 0b10 => "automatic, by the aircraft", _ => "spare code" });
            var altitude = (int)m.U(109, 112);
            if (altitude < 15)
            {
                Add("Altitude", altitude switch
                {
                    0 => "up to 400 m",
                    14 => "above 10000 m",
                    _ => $"{AltitudeSteps[altitude - 1]} to {AltitudeSteps[altitude]} m",
                });
            }

            if (freshness == 0)
            {
                if (m.U(115, 117) == 0)
                {
                    Add("Aircraft operator", m.ShortText(118, 3) is var o && o == "ZLR" ? "none (ZLR)" : o);
                }
            }
            else if (_position is not null)
            {
                Add("Position age", freshness switch { 1 => "over 60 s", 2 => "2 to 60 s", _ => "under 2 s" });
            }
        }

        private static readonly int[] AltitudeSteps = [400, 800, 1200, 1600, 2200, 2800, 3400, 4000, 4800, 5600, 6600, 7600, 8800, 10000];

        private void HalfDegreePosition(bool offsets)
        {
            _id.Set(67, 85, 0b0_11111111_0_111111111);
            var lat = m.U(68, 75) * 30.0;
            var lon = m.U(77, 85) * 30.0;
            var fine = offsets && Offset(ref lat, 115, 4) & Offset(ref lon, 124, 4);
            Place(m[67], lat, m[76], lon, fine ? 2 / 60.0 : 15);
        }

        // ---- Pieces ---------------------------------------------------------------------------

        /// <summary>
        /// Adds the offset at bit <paramref name="at"/> (a sign, 1 for plus, minutes, 4-second steps)
        /// to a magnitude in minutes. False when it holds the default, "no offset known".
        /// </summary>
        private bool Offset(ref double minutes, int at, int minuteBits)
        {
            var seconds = m.U(at + minuteBits + 1, at + minuteBits + 4) * 4;
            if (seconds == 60)
            {
                return false;
            }

            var offset = m.U(at + 1, at + minuteBits) + (seconds / 60.0);
            minutes += m[at] ? offset : -offset;
            return true;
        }

        /// <summary>Sets the position from magnitudes in minutes; false for the default (all ones) or anything off the globe.</summary>
        private bool Place(bool south, double latMinutes, bool west, double lonMinutes, double accuracyMinutes)
        {
            if (latMinutes is < 0 or > 5400 || lonMinutes is < 0 or > 10800)
            {
                Add("Position", "not known to the beacon");
                return false;
            }

            _position = new GeoPosition((south ? -1 : 1) * latMinutes / 60, (west ? -1 : 1) * lonMinutes / 60);
            _resolution = accuracyMinutes * MetresPerMinute;
            return true;
        }

        private void Ship(ulong last6)
        {
            var mmsi = $"{_country:000}{last6:000000}";
            _identity = "MMSI " + mmsi;
            Add("MMSI", mmsi);
        }

        private void CallSignOrMmsi(string text)
        {
            if (text.Length == 6 && text.All(char.IsAsciiDigit))
            {
                Ship(ulong.Parse(text, CultureInfo.InvariantCulture));
            }
            else
            {
                CallSign(text);
            }
        }

        private void CallSign(string text)
        {
            _identity = "call sign " + text;
            Add("Call sign", text);
        }

        private void Aircraft(ulong address)
        {
            _identity = $"aircraft {address:X6}";
            Add("Aircraft address", $"{address:X6}");
        }

        private void Operator(string designator, ulong serial)
        {
            _identity = $"aircraft operator {designator}, serial {serial}";
            Add("Aircraft operator", designator);
            Add("Serial number", serial.ToString(CultureInfo.InvariantCulture));
        }

        private void SerialNumber(ulong serial, ulong? approval = null)
        {
            _identity = $"serial {serial}";
            Add("Serial number", serial.ToString(CultureInfo.InvariantCulture));
            if (approval is { } a)
            {
                Add("Type approval", a.ToString(CultureInfo.InvariantCulture));
            }
        }
    }
}
