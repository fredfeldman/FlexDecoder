using System.Globalization;
using FlexDecoder.Modes.Fsk.Dsc;

namespace FlexDecoder.Modes.Ais;

/// <summary>Hull dimensions from the position reference point, m.</summary>
public sealed record AisDimensions(int Bow, int Stern, int Port, int Starboard)
{
    public int Length => Bow + Stern;

    public int Beam => Port + Starboard;
}

/// <summary>
/// One AIS message read out. Field layouts from ITU-R M.1371-5 Annex 8 (messages 1–27). Only
/// what a message carries is set; <see cref="Fields"/> lists everything for display.
/// </summary>
public sealed record AisMessage
{
    public required int Type { get; init; }

    public required int Repeat { get; init; }

    public required uint Mmsi { get; init; }

    public string MmsiText => Mmsi.ToString("D9", CultureInfo.InvariantCulture);

    public required string TypeName { get; init; }

    public required string Summary { get; init; }

    public required IReadOnlyList<KeyValuePair<string, string>> Fields { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    public bool HasPosition => Latitude is not null && Longitude is not null;

    public double? SpeedKn { get; init; }

    public double? CourseDeg { get; init; }

    public int? HeadingDeg { get; init; }

    public int? NavStatus { get; init; }

    public string? Name { get; init; }

    public string? Callsign { get; init; }

    public int? ShipType { get; init; }

    public uint? Imo { get; init; }

    public string? Destination { get; init; }

    public double? DraughtM { get; init; }

    public AisDimensions? Dimensions { get; init; }

    public int? AltitudeM { get; init; }

    /// <summary>Safety-related text (messages 12 and 14).</summary>
    public string? Text { get; init; }

    public uint? DestinationMmsi { get; init; }

    /// <summary>What sent it: "Class A", "Class B", "Base station", "AtoN", "SAR aircraft", "AIS-SART" …</summary>
    public required string StationKind { get; init; }

    /// <summary>From an AIS-SART, MOB or EPIRB-AIS device, or a report with the status "AIS-SART / MOB / EPIRB active".</summary>
    public bool IsAlert { get; init; }
}

public static class AisParser
{
    public static readonly string[] NavStatuses =
    [
        "Under way using engine", "At anchor", "Not under command", "Restricted manoeuvrability",
        "Constrained by her draught", "Moored", "Aground", "Engaged in fishing", "Under way sailing",
        "Reserved (HSC)", "Reserved (WIG)", "Power-driven vessel towing astern",
        "Power-driven vessel pushing ahead or towing alongside", "Reserved", "AIS-SART / MOB / EPIRB active",
        "Not defined",
    ];

    private static readonly string[] EpfdTypes =
    [
        "Undefined", "GPS", "GLONASS", "GPS/GLONASS", "Loran-C", "Chayka", "Integrated navigation system",
        "Surveyed", "Galileo",
    ];

    private static readonly string[] AtonTypes =
    [
        "Default", "Reference point", "RACON", "Fixed structure off shore", "Spare", "Light, without sectors",
        "Light, with sectors", "Leading light front", "Leading light rear", "Beacon, cardinal N",
        "Beacon, cardinal E", "Beacon, cardinal S", "Beacon, cardinal W", "Beacon, port hand",
        "Beacon, starboard hand", "Beacon, preferred channel port hand", "Beacon, preferred channel starboard hand",
        "Beacon, isolated danger", "Beacon, safe water", "Beacon, special mark", "Cardinal mark N",
        "Cardinal mark E", "Cardinal mark S", "Cardinal mark W", "Port hand mark", "Starboard hand mark",
        "Preferred channel port hand", "Preferred channel starboard hand", "Isolated danger", "Safe water",
        "Special mark", "Light vessel / LANBY / rig",
    ];

    public static string TypeName(int type) => type switch
    {
        1 or 2 or 3 => "Position report (class A)",
        4 => "Base station report",
        5 => "Static and voyage data",
        6 => "Addressed binary message",
        7 => "Binary acknowledgement",
        8 => "Binary broadcast message",
        9 => "SAR aircraft position",
        10 => "UTC and date inquiry",
        11 => "UTC and date response",
        12 => "Addressed safety message",
        13 => "Safety acknowledgement",
        14 => "Safety broadcast message",
        15 => "Interrogation",
        16 => "Assigned mode command",
        17 => "DGNSS corrections",
        18 => "Position report (class B)",
        19 => "Extended position report (class B)",
        20 => "Data link management",
        21 => "Aid to navigation report",
        22 => "Channel management",
        23 => "Group assignment command",
        24 => "Static data (class B)",
        25 => "Single-slot binary message",
        26 => "Multiple-slot binary message",
        27 => "Long-range position report",
        _ => $"Message {type}",
    };

    /// <summary>The ship and cargo type (table 53) in words.</summary>
    public static string ShipTypeName(int t)
    {
        string Hazard(int d) => d switch
        {
            1 => ", hazard A",
            2 => ", hazard B",
            3 => ", hazard C",
            4 => ", hazard D",
            _ => "",
        };

        return t switch
        {
            0 => "Not available",
            >= 20 and <= 29 => "Wing in ground" + Hazard(t - 20),
            30 => "Fishing",
            31 => "Towing",
            32 => "Towing (large)",
            33 => "Dredging or underwater operations",
            34 => "Diving operations",
            35 => "Military operations",
            36 => "Sailing",
            37 => "Pleasure craft",
            >= 40 and <= 49 => "High-speed craft" + Hazard(t - 40),
            50 => "Pilot vessel",
            51 => "Search and rescue vessel",
            52 => "Tug",
            53 => "Port tender",
            54 => "Anti-pollution equipment",
            55 => "Law enforcement",
            58 => "Medical transport",
            59 => "Noncombatant ship",
            >= 60 and <= 69 => "Passenger" + Hazard(t - 60),
            >= 70 and <= 79 => "Cargo" + Hazard(t - 70),
            >= 80 and <= 89 => "Tanker" + Hazard(t - 80),
            >= 90 and <= 99 => "Other" + Hazard(t - 90),
            _ => $"Reserved ({t})",
        };
    }

    public static string FormatPosition(double lat, double lon) => string.Create(CultureInfo.InvariantCulture,
        $"{Math.Abs(lat):0.00000}° {(lat < 0 ? 'S' : 'N')}, {Math.Abs(lon):0.00000}° {(lon < 0 ? 'W' : 'E')}");

    /// <summary>Reads a message; never throws (a short message gives what it has).</summary>
    public static AisMessage Parse(byte[] message, int bitLength)
    {
        var r = new AisBitReader(message, bitLength);
        var type = (int)r.U(0, 6);
        var mmsi = r.U(8, 30);
        var mmsiText = mmsi.ToString("D9", CultureInfo.InvariantCulture);
        var (kind, country) = Mmsi.Describe(mmsiText);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Message", $"{type} ({TypeName(type)})"),
            new("MMSI", mmsiText),
        };
        if (country is not null)
        {
            fields.Add(new("Flag", country));
        }

        var repeat = (int)r.U(6, 2);
        if (repeat > 0)
        {
            fields.Add(new("Repeated", repeat.ToString(CultureInfo.InvariantCulture)));
        }

        var m = new Builder(r, fields);
        var stationKind = kind switch
        {
            "AIS-SART" or "MOB device" or "EPIRB-AIS" => kind,
            _ => type switch
            {
                1 or 2 or 3 or 5 or 27 => "Class A",
                18 or 19 or 24 => "Class B",
                4 or 11 or 17 or 20 or 22 or 23 => "Base station",
                9 => "SAR aircraft",
                21 => "AtoN",
                _ => kind switch
                {
                    "coast" => "Base station",
                    "aid to navigation" => "AtoN",
                    "SAR aircraft" => "SAR aircraft",
                    _ => "Station",
                },
            },
        };

        switch (type)
        {
            case 1 or 2 or 3:
                m.NavStatus(38);
                m.Rot(42);
                m.Speed(50, tenths: true);
                m.Position(61, 89, 28, 27, 10_000);
                m.Accuracy(60);
                m.Course(116);
                m.Heading(128);
                m.Second(137);
                if (r.U(143, 2) is var man and > 0)
                {
                    fields.Add(new("Manoeuvre", man == 1 ? "No special manoeuvre" : "Special manoeuvre"));
                }

                break;
            case 4 or 11:
                if (r.U(38, 14) is var year and > 0)
                {
                    fields.Add(new("UTC", string.Create(CultureInfo.InvariantCulture,
                        $"{year:0000}-{r.U(52, 4):00}-{r.U(56, 5):00} {r.U(61, 5):00}:{r.U(66, 6):00}:{r.U(72, 6):00}")));
                }

                m.Accuracy(78);
                m.Position(79, 107, 28, 27, 10_000);
                m.Epfd(134);
                break;
            case 5:
                fields.Add(new("AIS version", r.U(38, 2).ToString(CultureInfo.InvariantCulture)));
                m.Imo(40);
                m.Callsign(70);
                m.Name(112, 20);
                m.ShipType(232);
                m.Dimensions(240);
                m.Epfd(270);
                var month = r.U(274, 4);
                var day = r.U(278, 5);
                var hour = r.U(283, 5);
                var minute = r.U(288, 6);
                if (month > 0 && day > 0)
                {
                    fields.Add(new("ETA", string.Create(CultureInfo.InvariantCulture,
                        $"{month:00}-{day:00} {(hour < 24 ? $"{hour:00}" : "--")}:{(minute < 60 ? $"{minute:00}" : "--")} UTC")));
                }

                m.Draught(294);
                m.Destination(302);
                break;
            case 6:
                m.DestinationMmsi(40);
                m.Application(72);
                break;
            case 7 or 13:
                for (var k = 0; k < 4 && r.Has(40 + (32 * k), 30); k++)
                {
                    fields.Add(new($"Acknowledges {k + 1}", r.U(40 + (32 * k), 30).ToString("D9", CultureInfo.InvariantCulture)));
                }

                break;
            case 8:
                m.Application(40);
                break;
            case 9:
                if (r.U(38, 12) is var alt and < 4095)
                {
                    m.Altitude = (int)alt;
                    fields.Add(new("Altitude", $"{alt} m"));
                }

                m.Speed(50, tenths: false);
                m.Accuracy(60);
                m.Position(61, 89, 28, 27, 10_000);
                m.Course(116);
                m.Second(128);
                break;
            case 10:
                m.DestinationMmsi(40);
                break;
            case 12:
                m.DestinationMmsi(40);
                m.SafetyText(72);
                break;
            case 14:
                m.SafetyText(40);
                break;
            case 15:
                m.DestinationMmsi(40, "Interrogated");
                fields.Add(new("Requested", $"message {r.U(70, 6)}"));
                break;
            case 16:
                m.DestinationMmsi(40, "Assigned");
                break;
            case 17:
                if (r.Has(40, 35))
                {
                    m.Position(40, 58, 18, 17, 10);
                }

                break;
            case 18:
                m.Speed(46, tenths: true);
                m.Accuracy(56);
                m.Position(57, 85, 28, 27, 10_000);
                m.Course(112);
                m.Heading(124);
                m.Second(133);
                fields.Add(new("Unit", r.B(141) ? "Class B CS (carrier sense)" : "Class B SOTDMA"));
                break;
            case 19:
                m.Speed(46, tenths: true);
                m.Accuracy(56);
                m.Position(57, 85, 28, 27, 10_000);
                m.Course(112);
                m.Heading(124);
                m.Second(133);
                m.Name(143, 20);
                m.ShipType(263);
                m.Dimensions(271);
                m.Epfd(301);
                break;
            case 21:
                var aid = (int)r.U(38, 5);
                fields.Add(new("Aid type", aid < AtonTypes.Length ? AtonTypes[aid] : aid.ToString(CultureInfo.InvariantCulture)));
                var name = r.Text(43, 20) + r.TextToEnd(272);
                m.SetName(name);
                m.Accuracy(163);
                m.Position(164, 192, 28, 27, 10_000);
                m.Dimensions(219);
                m.Epfd(249);
                if (r.B(259))
                {
                    fields.Add(new("Off position", "yes"));
                }

                fields.Add(new("Virtual", r.B(269) ? "yes (virtual AtoN)" : "no (real)"));
                break;
            case 22:
                fields.Add(new("Channels", $"A {r.U(40, 12)}, B {r.U(52, 12)}"));
                break;
            case 24:
                var part = r.U(38, 2);
                fields.Add(new("Part", part == 0 ? "A" : part == 1 ? "B" : part.ToString(CultureInfo.InvariantCulture)));
                if (part == 0)
                {
                    m.Name(40, 20);
                }
                else if (part == 1)
                {
                    m.ShipType(40);
                    var vendor = r.Text(48, 3);
                    if (vendor.Length > 0)
                    {
                        fields.Add(new("Vendor", vendor));
                    }

                    m.Callsign(90);
                    if (mmsiText.StartsWith("98", StringComparison.Ordinal))
                    {
                        fields.Add(new("Parent ship", r.U(132, 30).ToString("D9", CultureInfo.InvariantCulture)));
                    }
                    else
                    {
                        m.Dimensions(132);
                    }
                }

                break;
            case 27:
                m.Accuracy(38);
                m.NavStatus(40);
                m.Position(44, 62, 18, 17, 10);
                if (r.U(79, 6) is var sog and < 63)
                {
                    m.SpeedKn = sog;
                    fields.Add(new("Speed", $"{sog} kn"));
                }

                if (r.U(85, 9) is var cog and < 511)
                {
                    m.CourseDeg = cog;
                    fields.Add(new("Course", $"{cog}°"));
                }

                break;
        }

        var alert = kind is "AIS-SART" or "MOB device" or "EPIRB-AIS" || m.Status == 14;
        return new AisMessage
        {
            Type = type,
            Repeat = repeat,
            Mmsi = mmsi,
            TypeName = TypeName(type),
            StationKind = stationKind,
            Fields = fields,
            Latitude = m.Latitude,
            Longitude = m.Longitude,
            SpeedKn = m.SpeedKn,
            CourseDeg = m.CourseDeg,
            HeadingDeg = m.HeadingDeg,
            NavStatus = m.Status,
            Name = m.NameText,
            Callsign = m.CallsignText,
            ShipType = m.Ship,
            Imo = m.ImoNumber,
            Destination = m.DestinationText,
            DraughtM = m.DraughtValue,
            Dimensions = m.Dims,
            AltitudeM = m.Altitude,
            Text = m.SafetyTextValue,
            DestinationMmsi = m.Addressee,
            IsAlert = alert,
            Summary = Summarise(type, mmsiText, stationKind, m),
        };
    }

    private static string Summarise(int type, string mmsi, string kind, Builder m)
    {
        var parts = new List<string>();
        if (m.NameText is { Length: > 0 } n)
        {
            parts.Add(n);
        }

        if (m.Status is { } s and not 15)
        {
            parts.Add(NavStatuses[s]);
        }

        if (m.SpeedKn is { } sog)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{sog:0.#} kn") + (m.CourseDeg is { } c ? string.Create(CultureInfo.InvariantCulture, $" {c:0}°") : ""));
        }

        if (m.Latitude is { } lat && m.Longitude is { } lon)
        {
            parts.Add(FormatPosition(lat, lon));
        }

        if (m.CallsignText is { Length: > 0 } cs)
        {
            parts.Add(cs);
        }

        if (m.Ship is { } st and > 0)
        {
            parts.Add(ShipTypeName(st));
        }

        if (m.DestinationText is { Length: > 0 } d)
        {
            parts.Add("to " + d);
        }

        if (m.Addressee is { } to)
        {
            parts.Add("to " + to.ToString("D9", CultureInfo.InvariantCulture));
        }

        if (m.SafetyTextValue is { Length: > 0 } text)
        {
            parts.Add($"\"{text}\"");
        }

        if (m.ApplicationText is { } app)
        {
            parts.Add(app);
        }

        var head = $"{mmsi} {kind}: {TypeName(type)}";
        return parts.Count == 0 ? head : head + " – " + string.Join(", ", parts);
    }

    /// <summary>Collects the common fields while a message is read.</summary>
    private sealed class Builder(AisBitReader r, List<KeyValuePair<string, string>> fields)
    {
        public double? Latitude, Longitude, SpeedKn, CourseDeg, DraughtValue;
        public int? HeadingDeg, Status, Ship, Altitude;
        public uint? ImoNumber, Addressee;
        public string? NameText, CallsignText, DestinationText, SafetyTextValue, ApplicationText;
        public AisDimensions? Dims;

        public void NavStatus(int at)
        {
            if (!r.Has(at, 4))
            {
                return;
            }

            Status = (int)r.U(at, 4);
            fields.Add(new("Navigational status", NavStatuses[Status.Value]));
        }

        public void Rot(int at)
        {
            if (!r.Has(at, 8))
            {
                return;
            }

            var v = r.S(at, 8);
            var text = v switch
            {
                -128 => null,
                0 => "Not turning",
                127 => "Turning right, more than 5° per 30 s",
                -127 => "Turning left, more than 5° per 30 s",
                _ => string.Create(CultureInfo.InvariantCulture, $"{(v > 0 ? "Right" : "Left")} {Math.Pow(v / 4.733, 2):0.#}° per minute"),
            };
            if (text is not null)
            {
                fields.Add(new("Rate of turn", text));
            }
        }

        public void Speed(int at, bool tenths)
        {
            if (!r.Has(at, 10))
            {
                return;
            }

            var v = r.U(at, 10);
            if (v == 1023)
            {
                return;
            }

            SpeedKn = tenths ? v / 10.0 : v;
            fields.Add(new("Speed", v == 1022 && tenths ? "102.2 kn or more" : string.Create(CultureInfo.InvariantCulture, $"{SpeedKn:0.#} kn")));
        }

        public void Accuracy(int at)
        {
            if (r.Has(at, 1))
            {
                fields.Add(new("Position accuracy", r.B(at) ? "High (better than 10 m)" : "Low"));
            }
        }

        /// <param name="scale">Units per minute of arc: 10 000 (1/10 000 min) or 10 (1/10 min).</param>
        public void Position(int lonAt, int latAt, int lonBits, int latBits, int scale)
        {
            if (!r.Has(latAt, latBits))
            {
                return;
            }

            var lon = r.S(lonAt, lonBits);
            var lat = r.S(latAt, latBits);
            var perDegree = 60.0 * scale;
            if (lon == 181 * 60 * scale || lat == 91 * 60 * scale)
            {
                return;
            }

            var la = lat / perDegree;
            var lo = lon / perDegree;
            if (Math.Abs(la) > 90 || Math.Abs(lo) > 180)
            {
                return;
            }

            Latitude = la;
            Longitude = lo;
            fields.Add(new("Position", FormatPosition(la, lo)));
        }

        public void Course(int at)
        {
            if (r.Has(at, 12) && r.U(at, 12) is var v && v < 3600)
            {
                CourseDeg = v / 10.0;
                fields.Add(new("Course", string.Create(CultureInfo.InvariantCulture, $"{CourseDeg:0.0}°")));
            }
        }

        public void Heading(int at)
        {
            if (r.Has(at, 9) && r.U(at, 9) is var v && v < 360)
            {
                HeadingDeg = (int)v;
                fields.Add(new("Heading", $"{v}°"));
            }
        }

        public void Second(int at)
        {
            if (!r.Has(at, 6))
            {
                return;
            }

            var s = r.U(at, 6);
            var text = s switch
            {
                < 60 => $"{s} s past the minute",
                60 => null,
                61 => "Manual input mode",
                62 => "Dead reckoning",
                _ => "Positioning system inoperative",
            };
            if (text is not null)
            {
                fields.Add(new("Time stamp", text));
            }
        }

        public void Epfd(int at)
        {
            if (r.Has(at, 4) && r.U(at, 4) is var v && v is > 0 and < 9)
            {
                fields.Add(new("Position fixing", EpfdTypes[v]));
            }
        }

        public void Imo(int at)
        {
            if (r.U(at, 30) is var v && v > 0)
            {
                ImoNumber = v;
                fields.Add(new("IMO", v.ToString(CultureInfo.InvariantCulture)));
            }
        }

        public void Callsign(int at)
        {
            var c = r.Text(at, 7);
            if (c.Length > 0)
            {
                CallsignText = c;
                fields.Add(new("Call sign", c));
            }
        }

        public void Name(int at, int chars) => SetName(r.Text(at, chars));

        public void SetName(string name)
        {
            name = name.Trim();
            if (name.Length > 0)
            {
                NameText = name;
                fields.Add(new("Name", name));
            }
        }

        public void ShipType(int at)
        {
            if (r.Has(at, 8) && r.U(at, 8) is var v && v > 0)
            {
                Ship = (int)v;
                fields.Add(new("Ship type", $"{ShipTypeName((int)v)} ({v})"));
            }
        }

        public void Dimensions(int at)
        {
            if (!r.Has(at, 30))
            {
                return;
            }

            var d = new AisDimensions((int)r.U(at, 9), (int)r.U(at + 9, 9), (int)r.U(at + 18, 6), (int)r.U(at + 24, 6));
            if (d.Length > 0 || d.Beam > 0)
            {
                Dims = d;
                fields.Add(new("Size", $"{d.Length} × {d.Beam} m (bow {d.Bow}, stern {d.Stern}, port {d.Port}, starboard {d.Starboard})"));
            }
        }

        public void Draught(int at)
        {
            if (r.U(at, 8) is var v && v > 0)
            {
                DraughtValue = v / 10.0;
                fields.Add(new("Draught", string.Create(CultureInfo.InvariantCulture, $"{DraughtValue:0.0} m")));
            }
        }

        public void Destination(int at)
        {
            var d = r.Text(at, 20);
            if (d.Length > 0)
            {
                DestinationText = d;
                fields.Add(new("Destination", d));
            }
        }

        public void DestinationMmsi(int at, string label = "To")
        {
            if (r.Has(at, 30))
            {
                Addressee = r.U(at, 30);
                fields.Add(new(label, Addressee.Value.ToString("D9", CultureInfo.InvariantCulture)));
            }
        }

        public void SafetyText(int at)
        {
            SafetyTextValue = r.TextToEnd(at);
            fields.Add(new("Text", SafetyTextValue));
        }

        /// <summary>Binary messages: the application identifier (DAC and FI); the data itself is not decoded.</summary>
        public void Application(int at)
        {
            if (!r.Has(at, 16))
            {
                return;
            }

            var dac = r.U(at, 10);
            var fi = r.U(at + 10, 6);
            ApplicationText = $"DAC {dac} FI {fi}";
            fields.Add(new("Application", ApplicationText + (dac == 1 && fi == 31 ? " (meteorological and hydrographic data)" : "")));
            fields.Add(new("Data bits", Math.Max(0, r.Length - at - 16).ToString(CultureInfo.InvariantCulture)));
        }
    }
}
