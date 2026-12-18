using System.Globalization;
using System.Text;
using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Aprs;

/// <summary>What an APRS packet says.</summary>
/// <param name="Type">Kind of report, e.g. "Position", "Mic-E position", "Message", "Object".</param>
/// <param name="Summary">One line: who and what.</param>
/// <param name="Fields">Its content, in display order.</param>
/// <param name="Position">Where the station (or object) is, when the packet gives a position.</param>
public sealed record AprsPacket(string Type, string Summary, IReadOnlyList<KeyValuePair<string, string>> Fields, GeoPosition? Position)
{
    /// <summary>
    /// Whose position this is: the sending station, the originating station of third-party
    /// traffic, or the name of the object or item the packet reports.
    /// </summary>
    public string Station { get; init; } = "";

    /// <summary>True when <see cref="Station"/> is an object or item rather than a station.</summary>
    public bool IsObject { get; init; }

    /// <summary>True for an object or item report that kills it (chapter 11).</summary>
    public bool Killed { get; init; }

    /// <summary>The symbol table (or overlay) and code, e.g. "/>", when the packet gives one.</summary>
    public string? Symbol { get; init; }

    /// <summary>The symbol's name from appendix 2, when it is one of the rows read there.</summary>
    public string? SymbolName { get; init; }
}

/// <summary>
/// Reads the APRS content of AX.25 frames. Formats follow "APRS Protocol Reference, Protocol
/// Version 1.2" (unofficial compilation of APRS 1.0.1 and its later corrections, draft C,
/// WB2OSZ, November 2024), cited below by chapter. Covered: positions (uncompressed,
/// compressed, Mic-E) with their data extensions, altitude and !DAO!; weather (complete and
/// positionless); objects and items; messages, acks, rejects and bulletins; status; telemetry;
/// third-party traffic. Anything else is shown as its data type and text.
/// </summary>
public static class AprsParser
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Symbol names from appendix 2 (only rows that read unambiguously there).</summary>
    private static readonly Dictionary<string, string> Symbols = new()
    {
        ["/!"] = "Police, Sheriff", ["/#"] = "Digipeater", ["/$"] = "Phone", ["/%"] = "DX Cluster",
        ["/&"] = "HF Gateway", ["/'"] = "Small aircraft", ["/("] = "Mobile satellite station",
        ["/)"] = "Wheelchair", ["/*"] = "Snowmobile", ["/+"] = "Red Cross", ["/,"] = "Boy Scouts",
        ["/-"] = "House", ["/."] = "X", ["//"] = "Dot", ["/:"] = "Fire", ["/;"] = "Campground",
        ["/<"] = "Motorcycle", ["/="] = "Railroad engine", ["/>"] = "Car", ["/?"] = "File server",
        ["/A"] = "Aid station", ["/B"] = "BBS", ["/C"] = "Canoe", ["/_"] = "Weather station",
        ["/j"] = "Jeep", ["/\\"] = "DF station", ["\\#"] = "Digipeater (green star)", ["\\-"] = "House (HF)",
        ["\\9"] = "Gas station", ["\\d"] = "DX spot", ["\\l"] = "Area object", ["\\m"] = "Signpost",
        ["\\!"] = "Emergency", ["\\$"] = "Bank or ATM", ["\\+"] = "Church", ["\\."] = "Ambiguous position",
        ["\\0"] = "Circle (IRLP/EchoLink/WIRES)", ["\\_"] = "Weather station with digipeater",
    };

    /// <summary>Mic-E device suffixes named in chapter 10 and in "Understanding APRS Packets" (WB2OSZ, 2024).</summary>
    private static readonly Dictionary<string, string> MicEDevices = new()
    {
        ["_("] = "Yaesu FT2D", ["_0"] = "Yaesu FT3D", ["_3"] = "Yaesu FT5D", ["_%"] = "Yaesu FTM-400DR",
        ["|3"] = "Byonics TinyTrack 3", ["|4"] = "Byonics TinyTrack 4",
    };

    public static AprsPacket Parse(Ax25Frame frame)
    {
        var report = new Report(frame.Source.ToString());
        report.Add("From", frame.Source.ToString());
        report.Add("To", frame.Destination.ToString());
        if (frame.Digipeaters.Count > 0)
        {
            report.Add("Path", Path(frame));
        }

        if (!frame.IsUi || frame.Pid != Ax25Frame.NoLayer3)
        {
            report.Type = "AX.25 frame";
            report.Add("Frame", FrameKind(frame.Control));
            if (frame.Info.Length > 0)
            {
                report.Add("Data", Ax25Frame.Printable(frame.Info));
            }

            report.Short = FrameKind(frame.Control);
            return report.Build();
        }

        ParseInfo(frame, Encoding.Latin1.GetString(frame.Info), report);
        return report.Build();
    }

    private static string Path(Ax25Frame frame)
    {
        var last = -1;
        for (var i = 0; i < frame.Digipeaters.Count; i++)
        {
            if (frame.Digipeaters[i].HighBit)
            {
                last = i;
            }
        }

        return string.Join(",", frame.Digipeaters.Select((d, i) => i == last ? d + "*" : d.ToString()));
    }

    private static string FrameKind(byte control) =>
        (control & 1) == 0 ? "I frame"
        : (control & 3) == 1 ? "S frame"
        : (control & 0xEF) == Ax25Frame.UiControl ? "UI frame"
        : $"U frame 0x{control:X2}";

    private static void ParseInfo(Ax25Frame frame, string s, Report r)
    {
        s = s.TrimEnd('\r', '\n');
        if (s.Length == 0)
        {
            r.Type = "Empty";
            r.Short = "empty packet";
            return;
        }

        switch (s[0])
        {
            case '!' when s.Length > 1 && s[1] == '!':
                RawWeather(s, r);
                break;
            case '!' or '=':
                r.Add("Messaging", s[0] == '=' ? "yes" : "no");
                Position(s, 1, r, "Position");
                break;
            case '/' or '@':
                r.Add("Messaging", s[0] == '@' ? "yes" : "no");
                if (s.Length < 8 || Timestamp(s.AsSpan(1, 7)) is not { } time)
                {
                    Other(s, r, "Position (bad timestamp)");
                    break;
                }

                r.Add("Time", time);
                Position(s, 8, r, "Position");
                break;
            case '`' or '\'' or '\x1c' or '\x1d':
                MicE(frame, s, r);
                break;
            case ':':
                Message(s, r);
                break;
            case ';':
                ObjectReport(s, r);
                break;
            case ')':
                Item(s, r);
                break;
            case '>':
                Status(s, r);
                break;
            case '_':
                PositionlessWeather(s, r);
                break;
            case 'T' when s.StartsWith("T#", StringComparison.Ordinal):
                Telemetry(s, r);
                break;
            case '}':
                ThirdParty(s, r);
                break;
            case '#' or '*':
                RawWeather(s, r);
                break;
            case '$':
                r.Type = "NMEA";
                r.Add("Sentence", s);
                r.Short = s.Length > 6 ? s[..6] + " sentence" : "NMEA sentence";
                break;
            case '<':
                Other(s, r, "Station capabilities");
                break;
            case '?':
                Other(s, r, "Query");
                break;
            case '{':
                Other(s, r, "User-defined");
                break;
            case '[':
                Other(s, r, "Grid locator beacon");
                break;
            case ',':
                Other(s, r, "Test data");
                break;
            default:
                r.Type = "Beacon";
                r.Add("Text", Ax25Frame.Printable(Encoding.Latin1.GetBytes(s)));
                r.Short = Clip(Ax25Frame.Printable(Encoding.Latin1.GetBytes(s)));
                break;
        }
    }

    private static void Other(string s, Report r, string type)
    {
        r.Type = type;
        r.Add("Data", Ax25Frame.Printable(Encoding.Latin1.GetBytes(s[1..])));
        r.Short = $"{type.ToLowerInvariant()}: {Clip(s[1..])}";
    }

    // ---- Positions (chapters 6, 8 and 9) ----

    /// <summary>A position at <paramref name="at"/>, then its data extension and comment.</summary>
    private static bool Position(string s, int at, Report r, string type)
    {
        r.Type = type;
        if (at < s.Length && char.IsAsciiDigit(s[at]))
        {
            return Uncompressed(s, at, r);
        }

        if (at < s.Length && IsCompressed(s, at))
        {
            return Compressed(s, at, r);
        }

        r.Type = type + " (unreadable)";
        r.Add("Data", s[Math.Min(at, s.Length)..]);
        r.Short = "unreadable position";
        return false;
    }

    private static bool Uncompressed(string s, int at, Report r)
    {
        if (s.Length < at + 19)
        {
            r.Short = "short position";
            r.Type += " (short)";
            return false;
        }

        var lat = Latitude(s.AsSpan(at, 8), out var ambiguity);
        var lon = Longitude(s.AsSpan(at + 9, 9), ambiguity);
        if (lat is null || lon is null)
        {
            r.Short = "unreadable position";
            r.Type += " (unreadable)";
            return false;
        }

        var table = s[at + 8];
        var code = s[at + 18];
        var rest = s[(at + 19)..];
        var (latD, lonD) = Dao(ref rest, lat.Value, lon.Value);
        r.SetPosition(latD, lonD);
        if (ambiguity > 0)
        {
            r.Add("Ambiguity", ambiguity switch { 1 => "nearest 0.1 minute", 2 => "nearest minute", 3 => "nearest 10 minutes", _ => "nearest degree" });
        }

        r.Symbol(table, code);
        if (code == '_')
        {
            if (rest.Length >= 7 && rest[3] == '/' && IsField(rest.AsSpan(0, 3)) && IsField(rest.AsSpan(4, 3)))
            {
                r.Add("Wind", WindText(Number(rest.AsSpan(0, 3)), Number(rest.AsSpan(4, 3)), "kn"));
                rest = rest[7..];
            }

            Weather(rest, r, positionless: false);
            return true;
        }

        rest = Extension(rest, r, code == '\\' && table == '/');
        Comment(rest, r);
        return true;
    }

    private static bool IsCompressed(string s, int at)
    {
        if (s.Length < at + 13)
        {
            return false;
        }

        var table = s[at];
        if (!(table is '/' or '\\' or >= 'A' and <= 'Z' or >= 'a' and <= 'j'))
        {
            return false;
        }

        for (var k = 1; k <= 8; k++)
        {
            if (s[at + k] is < '!' or > '{')
            {
                return false;
            }
        }

        return true;
    }

    private static bool Compressed(string s, int at, Report r)
    {
        var y = Base91(s.AsSpan(at + 1, 4));
        var x = Base91(s.AsSpan(at + 5, 4));
        var lat = 90 - (y / 380926.0);
        var lon = -180 + (x / 190463.0);
        if (lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            r.Short = "unreadable position";
            r.Type += " (unreadable)";
            return false;
        }

        var table = s[at];
        var code = s[at + 9];
        var c = s[at + 10];
        var sp = s[at + 11];
        var t = s[at + 12] - 33;
        var rest = s[(at + 13)..];
        var (latD, lonD) = Dao(ref rest, lat, lon);
        r.SetPosition(latD, lonD);
        // In compressed form an overlay is sent in place of the table: A-Z, or a-j for 0-9 (chapter 9).
        char? overlay = table switch
        {
            >= 'A' and <= 'Z' => table,
            >= 'a' and <= 'j' => (char)(table - 'a' + '0'),
            _ => null,
        };
        r.Symbol(overlay is null ? table : '\\', code, overlay);
        r.Add("Format", "compressed");

        if (c != ' ')
        {
            var cv = c - 33;
            var sv = sp - 33;
            if (((t >> 3) & 3) == 2)
            {
                // GGA source: cs is the altitude, 1.002^cs feet.
                var feet = Math.Floor(Math.Pow(1.002, (cv * 91) + sv)); // chapter 9 gives "S]" as 10004 ft (10004.8)
                r.Add("Altitude", AltitudeText(feet));
            }
            else if (c is >= '!' and <= 'z')
            {
                var course = cv * 4;
                var knots = Math.Pow(1.08, sv) - 1;
                if (code == '_')
                {
                    r.Add("Wind", WindText(course, (int)Math.Round(knots), "kn"));
                }
                else
                {
                    r.Add("Course", $"{course}°");
                    r.Add("Speed", $"{knots.ToString("0.#", Inv)} kn ({(knots * 1.852).ToString("0", Inv)} km/h)");
                    r.Motion = $"{course}° {knots.ToString("0", Inv)} kn";
                }
            }
            else if (c == '{')
            {
                r.Add("Radio range", $"{(2 * Math.Pow(1.08, sv)).ToString("0", Inv)} miles");
            }
        }

        if (code == '_')
        {
            Weather(rest, r, positionless: false);
        }
        else
        {
            Comment(rest, r);
        }

        return true;
    }

    /// <summary>"ddmm.hhN": degrees, minutes, hundredths; spaces from the right give ambiguity (chapter 6).</summary>
    private static double? Latitude(ReadOnlySpan<char> f, out int ambiguity)
    {
        ambiguity = 0;
        if (f[4] != '.' || f[7] is not ('N' or 'S' or 'n' or 's'))
        {
            return null;
        }

        Span<char> d = stackalloc char[7];
        f[..7].CopyTo(d);
        int[] order = [6, 5, 3, 2];
        foreach (var k in order)
        {
            if (d[k] != ' ')
            {
                break;
            }

            d[k] = '0';
            ambiguity++;
        }

        if (!AllDigits(d[..4]) || !AllDigits(d[5..7]))
        {
            return null;
        }

        var deg = ((d[0] - '0') * 10) + (d[1] - '0');
        var min = ((d[2] - '0') * 10) + (d[3] - '0') + ((((d[5] - '0') * 10) + (d[6] - '0')) / 100.0);
        if (deg > 90 || min >= 60)
        {
            return null;
        }

        var v = deg + (min / 60);
        return f[7] is 'S' or 's' ? -v : v;
    }

    /// <summary>"dddmm.hhW"; the latitude's ambiguity applies (spaces allowed in the same places).</summary>
    private static double? Longitude(ReadOnlySpan<char> f, int ambiguity)
    {
        if (f[5] != '.' || f[8] is not ('E' or 'W' or 'e' or 'w'))
        {
            return null;
        }

        Span<char> d = stackalloc char[8];
        f[..8].CopyTo(d);
        int[] order = [7, 6, 4, 3];
        for (var i = 0; i < order.Length; i++)
        {
            if (d[order[i]] == ' ' || i < ambiguity)
            {
                d[order[i]] = '0';
            }
        }

        if (!AllDigits(d[..5]) || !AllDigits(d[6..8]))
        {
            return null;
        }

        var deg = ((d[0] - '0') * 100) + ((d[1] - '0') * 10) + (d[2] - '0');
        var min = ((d[3] - '0') * 10) + (d[4] - '0') + ((((d[6] - '0') * 10) + (d[7] - '0')) / 100.0);
        if (deg > 180 || min >= 60)
        {
            return null;
        }

        var v = deg + (min / 60);
        return f[8] is 'W' or 'w' ? -v : v;
    }

    /// <summary>
    /// The !DAO! option (chapter 5): a datum letter and an extra latitude and longitude digit,
    /// human-readable (upper-case datum) or base-91 (lower case, value × 1.1 in hundredths of
    /// hundredths of a minute). Removed from the comment.
    /// </summary>
    private static (double Lat, double Lon) Dao(ref string rest, double lat, double lon)
    {
        for (var i = rest.Length - 5; i >= 0; i--)
        {
            if (rest[i] != '!' || rest[i + 4] != '!')
            {
                continue;
            }

            var datum = rest[i + 1];
            var a = rest[i + 2];
            var o = rest[i + 3];
            double dLat, dLon;
            if (datum is >= 'A' and <= 'Z' && (a is ' ' or (>= '0' and <= '9')) && (o is ' ' or (>= '0' and <= '9')))
            {
                dLat = a == ' ' ? 0 : (a - '0') / 1000.0;
                dLon = o == ' ' ? 0 : (o - '0') / 1000.0;
            }
            else if (datum is >= 'a' and <= 'z' && a is >= '!' and <= '{' && o is >= '!' and <= '{')
            {
                dLat = (a - 33) * 1.1 / 10000.0;
                dLon = (o - 33) * 1.1 / 10000.0;
            }
            else
            {
                continue;
            }

            rest = rest.Remove(i, 5);
            return (lat + (Math.Sign(lat == 0 ? 1 : lat) * dLat / 60), lon + (Math.Sign(lon == 0 ? 1 : lon) * dLon / 60));
        }

        return (lat, lon);
    }

    /// <summary>A 7-byte data extension (chapter 7): CSE/SPD (and DF BRG/NRQ), PHG, RNG, DFS.</summary>
    private static string Extension(string rest, Report r, bool df)
    {
        if (rest.Length >= 7 && rest[3] == '/' && IsField(rest.AsSpan(0, 3)) && IsField(rest.AsSpan(4, 3)))
        {
            var course = Number(rest.AsSpan(0, 3));
            var speed = Number(rest.AsSpan(4, 3));
            if (course > 0 || speed > 0)
            {
                if (course > 0)
                {
                    r.Add("Course", $"{course}°");
                }

                r.Add("Speed", $"{speed} kn ({(speed * 1.852).ToString("0", Inv)} km/h)");
                r.Motion = $"{course}° {speed} kn";
            }

            rest = rest[7..];
            if (df && rest.Length >= 8 && rest[0] == '/' && rest[4] == '/' && AllDigits(rest.AsSpan(1, 3)) && AllDigits(rest.AsSpan(5, 3)))
            {
                r.Add("Bearing", $"{Number(rest.AsSpan(1, 3))}°");
                r.Add("NRQ", rest.Substring(5, 3));
                rest = rest[8..];
            }

            return rest;
        }

        if (rest.Length >= 7 && rest.StartsWith("PHG", StringComparison.Ordinal) && AllDigits(rest.AsSpan(3, 1)) && rest[4] >= '0' && AllDigits(rest.AsSpan(5, 2)))
        {
            var p = rest[3] - '0';
            var h = rest[4] - '0';
            var g = rest[5] - '0';
            var d = rest[6] - '0';
            var dir = d == 0 ? "omni" : $"{d * 45}°";
            r.Add("PHG", $"{p * p} W, {10 * Math.Pow(2, h)} ft HAAT, {g} dBi, {dir}");
            return rest[7..];
        }

        if (rest.Length >= 7 && rest.StartsWith("RNG", StringComparison.Ordinal) && AllDigits(rest.AsSpan(3, 4)))
        {
            r.Add("Radio range", $"{Number(rest.AsSpan(3, 4))} miles");
            return rest[7..];
        }

        if (rest.Length >= 7 && rest.StartsWith("DFS", StringComparison.Ordinal) && AllDigits(rest.AsSpan(3, 4)))
        {
            r.Add("DF signal", $"S{rest[3]}, {10 * Math.Pow(2, rest[4] - '0')} ft, {rest[5]} dB, {(rest[6] == '0' ? "omni" : $"{(rest[6] - '0') * 45}°")}");
            return rest[7..];
        }

        return rest;
    }

    /// <summary>The free comment: altitude /A=aaaaaa (chapter 6) is taken out of it.</summary>
    private static void Comment(string rest, Report r)
    {
        var i = rest.IndexOf("/A=", StringComparison.Ordinal);
        if (i >= 0 && rest.Length >= i + 9 && (AllDigits(rest.AsSpan(i + 3, 6)) || (rest[i + 3] == '-' && AllDigits(rest.AsSpan(i + 4, 5)))))
        {
            r.Add("Altitude", AltitudeText(int.Parse(rest.AsSpan(i + 3, 6), NumberStyles.AllowLeadingSign, Inv)));
            rest = rest.Remove(i, 9);
        }

        rest = rest.Trim();
        if (rest.Length > 0)
        {
            r.Add("Comment", Ax25Frame.Printable(Encoding.Latin1.GetBytes(rest)));
            r.Comment = rest;
        }
    }

    // ---- Mic-E (chapter 10) ----

    private static void MicE(Ax25Frame frame, string s, Report r)
    {
        r.Type = "Mic-E position";
        var dest = frame.Destination.Callsign;
        if (s.Length < 9 || dest.Length != 6)
        {
            Other(s, r, "Mic-E (short)");
            return;
        }

        // Destination: six latitude digits, message bits A/B/C, N/S, longitude offset, W/E.
        var digits = new int[6];
        var ambiguity = 0;
        var bits = new int[3];
        var custom = new bool[3];
        for (var k = 0; k < 6; k++)
        {
            var c = dest[k];
            int? digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'A' and <= 'J' when k < 3 => c - 'A',
                >= 'P' and <= 'Y' => c - 'P',
                'K' when k < 3 => null,
                'L' or 'Z' => null,
                _ => -1,
            };
            if (digit == -1)
            {
                Other(s, r, "Mic-E (bad destination)");
                return;
            }

            if (digit is null)
            {
                ambiguity++;
            }
            else if (ambiguity > 0)
            {
                Other(s, r, "Mic-E (bad destination)");
                return; // ambiguity only replaces the last digits
            }

            digits[k] = digit ?? 0;
            if (k < 3)
            {
                bits[k] = c is >= 'A' and <= 'K' or >= 'P' and <= 'Z' ? 1 : 0;
                custom[k] = c is >= 'A' and <= 'K';
            }
        }

        var north = dest[3] is >= 'P' and <= 'Z';
        var plus100 = dest[4] is >= 'P' and <= 'Z';
        var west = dest[5] is >= 'P' and <= 'Z';
        var latDeg = (digits[0] * 10) + digits[1];
        var latMin = (digits[2] * 10) + digits[3] + (((digits[4] * 10) + digits[5]) / 100.0);
        if (latDeg > 90 || latMin >= 60)
        {
            Other(s, r, "Mic-E (bad latitude)");
            return;
        }

        // Information field: longitude degrees, minutes and hundredths, all + 28.
        var d = s[1] - 28 + (plus100 ? 100 : 0);
        if (d is >= 180 and <= 189)
        {
            d -= 80;
        }
        else if (d is >= 190 and <= 199)
        {
            d -= 190;
        }

        var m = s[2] - 28;
        if (m >= 60)
        {
            m -= 60;
        }

        var h = s[3] - 28;
        if (ambiguity >= 1)
        {
            h -= h % 10;
        }

        if (ambiguity >= 2)
        {
            h = 0;
        }

        if (ambiguity >= 3)
        {
            m -= m % 10;
        }

        if (ambiguity >= 4)
        {
            m = 0;
        }

        if (d is < 0 or > 180 || m is < 0 or > 59 || h is < 0 or > 99)
        {
            Other(s, r, "Mic-E (bad longitude)");
            return;
        }

        var lat = (latDeg + (latMin / 60)) * (north ? 1 : -1);
        var lon = (d + ((m + (h / 100.0)) / 60)) * (west ? -1 : 1);
        if (lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            Other(s, r, "Mic-E (bad position)");
            return;
        }

        var rest = s[9..];
        var (latD, lonD) = Dao(ref rest, lat, lon);
        r.SetPosition(latD, lonD);
        if (ambiguity > 0)
        {
            r.Add("Ambiguity", ambiguity switch { 1 => "nearest 0.1 minute", 2 => "nearest minute", 3 => "nearest 10 minutes", _ => "nearest degree" });
        }

        // Speed and course: SP+28, DC+28, SE+28.
        var sp = s[4] - 28;
        var dc = s[5] - 28;
        var se = s[6] - 28;
        var speed = (sp * 10) + (dc / 10);
        var course = ((dc % 10) * 100) + se;
        if (speed >= 800)
        {
            speed -= 800;
        }

        if (course >= 400)
        {
            course -= 400;
        }

        r.Symbol(s[8], s[7]);
        if (speed > 0 || course > 0)
        {
            if (course > 0)
            {
                r.Add("Course", $"{course}°");
            }

            r.Add("Speed", $"{speed} kn ({(speed * 1.852).ToString("0", Inv)} km/h)");
            r.Motion = $"{course}° {speed} kn";
        }

        var abc = (bits[0] << 2) | (bits[1] << 1) | bits[2];
        var anyCustom = custom.Any(c => c);
        var anyStd = Enumerable.Range(0, 3).Any(k => bits[k] == 1 && !custom[k]);
        string[] standard = ["Emergency", "M6: Priority", "M5: Special", "M4: Committed", "M3: Returning", "M2: In Service", "M1: En Route", "M0: Off Duty"];
        var status = abc == 0 ? "Emergency"
            : anyCustom && anyStd ? "unknown"
            : anyCustom ? $"C{7 - abc}: Custom-{7 - abc}"
            : standard[abc];
        r.Add("Mic-E status", status);
        if (abc == 0)
        {
            r.Motion = "EMERGENCY " + r.Motion;
        }

        MicEText(rest, r);
    }

    /// <summary>Mic-E status text: device prefix, optional altitude "xxx}", text, device suffix.</summary>
    private static void MicEText(string text, Report r)
    {
        if (text.Length > 0 && text[0] is ',' or '\x1d')
        {
            r.Add("Telemetry", Ax25Frame.Printable(Encoding.Latin1.GetBytes(text)));
            return;
        }

        var prefix = text.Length > 0 && text[0] is '>' or ']' or '`' or '\'' ? text[0] : '\0';
        if (prefix != '\0')
        {
            text = text[1..];
        }

        if (text.Length >= 4 && text[3] == '}' && text[..3].All(c => c is >= '!' and <= '{'))
        {
            var metres = Base91(text.AsSpan(0, 3)) - 10000;
            r.Add("Altitude", AltitudeText(metres / 0.3048));
            text = text[4..];
        }

        string? device = null;
        switch (prefix)
        {
            case '>':
                device = "Kenwood TH-D7";
                if (text.EndsWith('='))
                {
                    device = "Kenwood TH-D72";
                }
                else if (text.EndsWith('^'))
                {
                    device = "Kenwood TH-D74";
                }
                else if (text.EndsWith('&'))
                {
                    device = "Kenwood TH-D75";
                }

                if (device != "Kenwood TH-D7")
                {
                    text = text[..^1];
                }

                break;
            case ']':
                device = "Kenwood TM-D700";
                if (text.EndsWith('='))
                {
                    device = "Kenwood TM-D710";
                    text = text[..^1];
                }
                else if (text.EndsWith('&'))
                {
                    device = "Kenwood TM-D750";
                    text = text[..^1];
                }

                break;
            case '`' or '\'':
                if (text.Length >= 2)
                {
                    var suffix = text[^2..];
                    device = MicEDevices.TryGetValue(suffix, out var name) ? name : $"device code {suffix}";
                    text = text[..^2];
                }

                r.Add("Messaging", prefix == '`' ? "yes" : "no");
                break;
        }

        if (device is not null)
        {
            r.Add("Device", device);
        }

        Comment(text, r);
    }

    // ---- Weather (chapter 12) ----

    private static void PositionlessWeather(string s, Report r)
    {
        r.Type = "Weather";
        if (s.Length >= 9 && AllDigits(s.AsSpan(1, 8)))
        {
            r.Add("Time", $"{s.Substring(1, 2)}-{s.Substring(3, 2)} {s.Substring(5, 2)}:{s.Substring(7, 2)} UTC");
            Weather(s[9..], r, positionless: true);
        }
        else
        {
            Weather(s[1..], r, positionless: true);
        }
    }

    private static void RawWeather(string s, Report r)
    {
        r.Type = "Raw weather";
        r.Add("Data", s);
        r.Short = "raw weather station data";
    }

    private static void Weather(string s, Report r, bool positionless)
    {
        if (r.Type is "Position")
        {
            r.Type = "Weather";
        }

        var parts = new List<string>();
        int? windDir = null, windSpeed = null;
        var i = 0;
        while (i < s.Length)
        {
            var key = s[i];
            var length = key switch
            {
                'c' or 'g' or 't' or 'r' or 'p' or 'P' or 'L' or 'l' or 's' => 3,
                'h' => 2,
                'b' => 5,
                '#' => 3,
                _ => 0,
            };
            if (length == 0 || i + 1 + length > s.Length)
            {
                break;
            }

            var raw = s.Substring(i + 1, length);
            if (!IsWeatherValue(raw, key == 't'))
            {
                break;
            }

            i += 1 + length;
            if (raw.Trim(' ', '.').Length == 0)
            {
                continue; // unknown
            }

            var v = int.Parse(raw, NumberStyles.AllowLeadingSign, Inv);
            switch (key)
            {
                case 'c':
                    windDir = v;
                    break;
                case 's' when positionless:
                    windSpeed = v;
                    break;
                case 's':
                    r.Add("Snow (24 h)", $"{v} in");
                    break;
                case 'g':
                    r.Add("Gust", $"{v} mph ({(v * 1.609).ToString("0", Inv)} km/h)");
                    break;
                case 't':
                    r.Add("Temperature", $"{v} °F ({((v - 32) / 1.8).ToString("0.0", Inv)} °C)");
                    parts.Add($"{v} °F");
                    break;
                case 'r':
                    r.Add("Rain (1 h)", $"{(v / 100.0).ToString("0.00", Inv)} in");
                    break;
                case 'p':
                    r.Add("Rain (24 h)", $"{(v / 100.0).ToString("0.00", Inv)} in");
                    break;
                case 'P':
                    r.Add("Rain (since midnight)", $"{(v / 100.0).ToString("0.00", Inv)} in");
                    break;
                case 'h':
                    var rh = v == 0 ? 100 : v;
                    r.Add("Humidity", $"{rh} %");
                    parts.Add($"{rh} %");
                    break;
                case 'b':
                    r.Add("Pressure", $"{(v / 10.0).ToString("0.0", Inv)} hPa");
                    parts.Add($"{(v / 10.0).ToString("0.0", Inv)} hPa");
                    break;
                case 'L':
                    r.Add("Luminosity", $"{v} W/m²");
                    break;
                case 'l':
                    r.Add("Luminosity", $"{v + 1000} W/m²");
                    break;
                case '#':
                    r.Add("Rain counter", v.ToString(Inv));
                    break;
            }
        }

        if (windDir is not null || windSpeed is not null)
        {
            r.Add("Wind", WindText(windDir ?? 0, windSpeed ?? 0, "mph"));
        }

        var wind = r.Fields.FirstOrDefault(f => f.Key == "Wind").Value;
        if (wind is not null)
        {
            parts.Insert(0, "wind " + wind);
        }

        var tail = s[i..].Trim();
        if (tail.Length > 0)
        {
            r.Add("Station", Ax25Frame.Printable(Encoding.Latin1.GetBytes(tail)));
        }

        r.Short = "weather" + (parts.Count > 0 ? ": " + string.Join(", ", parts) : "");
    }

    private static bool IsWeatherValue(string raw, bool signed)
    {
        if (raw.All(c => c is '.' or ' '))
        {
            return true;
        }

        var start = signed && raw[0] == '-' ? 1 : 0;
        return raw.Length > start && raw[start..].All(char.IsAsciiDigit);
    }

    private static string WindText(int dir, int speed, string unit) =>
        $"{dir}° {speed} {unit}";

    // ---- Objects and items (chapter 11) ----

    private static void ObjectReport(string s, Report r)
    {
        r.Type = "Object";
        if (s.Length < 18 || s[10] is not ('*' or '_'))
        {
            Other(s, r, "Object (unreadable)");
            return;
        }

        var name = s[1..10].TrimEnd();
        var live = s[10] == '*';
        r.Add("Object", name);
        r.Add("State", live ? "live" : "killed");
        if (Timestamp(s.AsSpan(11, 7)) is { } time)
        {
            r.Add("Time", time);
        }

        Position(s, 18, r, "Object");
        r.Name = name + (live ? "" : " (killed)");
        r.ObjectName = name;
        r.Killed = !live;
    }

    private static void Item(string s, Report r)
    {
        var end = -1;
        for (var k = 4; k <= Math.Min(10, s.Length - 1); k++)
        {
            if (s[k] is '!' or '_')
            {
                end = k;
                break;
            }
        }

        if (end < 0)
        {
            Other(s, r, "Item (unreadable)");
            return;
        }

        var name = s[1..end];
        var live = s[end] == '!';
        r.Add("Item", name);
        r.Add("State", live ? "live" : "killed");
        Position(s, end + 1, r, "Item");
        r.Name = name + (live ? "" : " (killed)");
        r.ObjectName = name;
        r.Killed = !live;
    }

    // ---- Messages (chapter 14) ----

    private static void Message(string s, Report r)
    {
        if (s.Length < 11 || s[10] != ':')
        {
            Other(s, r, "Message (unreadable)");
            return;
        }

        var to = s[1..10].Trim();
        var text = s[11..];
        r.Add("Addressee", to);
        if ((text.StartsWith("ack", StringComparison.Ordinal) || text.StartsWith("rej", StringComparison.Ordinal)) &&
            text.Length is > 3 and <= 8 && text[3..].All(c => char.IsAsciiLetterOrDigit(c) || c == '}'))
        {
            var ack = text.StartsWith("ack", StringComparison.Ordinal);
            r.Type = ack ? "Message ack" : "Message reject";
            r.Add("Message number", text[3..]);
            r.Short = $"{(ack ? "ack" : "reject")} {text[3..]} to {to}";
            return;
        }

        string? id = null;
        var brace = text.LastIndexOf('{');
        if (brace >= 0 && text.Length - brace - 1 is >= 1 and <= 8 && text[(brace + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c == '}'))
        {
            id = text[(brace + 1)..];
            text = text[..brace];
        }

        if (to.StartsWith("BLN", StringComparison.Ordinal))
        {
            var which = to[3..];
            r.Type = which.Length == 1 && char.IsAsciiLetter(which[0]) ? "Announcement" : "Bulletin";
            r.Add(r.Type == "Announcement" ? "Announcement" : "Bulletin", which.Length > 0 ? which : "-");
        }
        else if (to.StartsWith("NWS", StringComparison.Ordinal) || to.StartsWith("SKY", StringComparison.Ordinal))
        {
            r.Type = "Weather bulletin";
        }
        else if (text.StartsWith("PARM.", StringComparison.Ordinal) || text.StartsWith("UNIT.", StringComparison.Ordinal) ||
                 text.StartsWith("EQNS.", StringComparison.Ordinal) || text.StartsWith("BITS.", StringComparison.Ordinal))
        {
            r.Type = "Telemetry definition";
        }
        else
        {
            r.Type = "Message";
        }

        r.Add("Text", Ax25Frame.Printable(Encoding.Latin1.GetBytes(text)));
        if (id is not null)
        {
            r.Add("Message number", id);
        }

        r.Short = r.Type switch
        {
            "Message" => $"message to {to}: {Clip(text)}",
            "Telemetry definition" => $"telemetry definition for {to}: {Clip(text)}",
            _ => $"{r.Type.ToLowerInvariant()} {to}: {Clip(text)}",
        };
    }

    // ---- Status (chapter 16), telemetry (13), third party (17) ----

    private static void Status(string s, Report r)
    {
        r.Type = "Status";
        var text = s[1..];
        if (text.Length >= 7 && AllDigits(text.AsSpan(0, 6)) && text[6] == 'z' && Timestamp(text.AsSpan(0, 7)) is { } time)
        {
            r.Add("Time", time);
            text = text[7..];
        }
        else if (Grid(text) is { } grid)
        {
            r.Add("Locator", grid);
            text = text[grid.Length..];
            if (text.Length >= 2 && text[0] is '/' or '\\')
            {
                r.Symbol(text[0], text[1]);
                text = text[2..];
            }
        }

        text = text.Trim();
        r.Add("Status", Ax25Frame.Printable(Encoding.Latin1.GetBytes(text)));
        r.Short = $"status: {Clip(Ax25Frame.Printable(Encoding.Latin1.GetBytes(text)))}";
    }

    private static string? Grid(string text)
    {
        if (text.Length < 4 || !(char.ToUpperInvariant(text[0]) is >= 'A' and <= 'R' && char.ToUpperInvariant(text[1]) is >= 'A' and <= 'R' &&
            char.IsAsciiDigit(text[2]) && char.IsAsciiDigit(text[3])))
        {
            return null;
        }

        if (text.Length >= 6 && char.ToUpperInvariant(text[4]) is >= 'A' and <= 'X' && char.ToUpperInvariant(text[5]) is >= 'A' and <= 'X')
        {
            return text.Length == 6 || text[6] is '/' or '\\' or ' ' ? text[..6] : null;
        }

        return text.Length == 4 || text[4] is '/' or '\\' or ' ' ? text[..4] : null;
    }

    private static void Telemetry(string s, Report r)
    {
        r.Type = "Telemetry";
        var values = s[2..].Split(',');
        r.Add("Sequence", values[0]);
        for (var k = 1; k < values.Length && k <= 5; k++)
        {
            r.Add($"A{k}", values[k]);
        }

        if (values.Length > 6)
        {
            var bits = new string(values[6].TakeWhile(c => c is '0' or '1').ToArray());
            r.Add("Bits", bits);
            var comment = values[6][bits.Length..] + (values.Length > 7 ? "," + string.Join(",", values[7..]) : "");
            if (comment.Trim().Length > 0)
            {
                r.Add("Comment", comment.Trim());
            }
        }

        r.Short = $"telemetry #{values[0]}: {string.Join(", ", values.Skip(1).Take(5))}";
    }

    private static void ThirdParty(string s, Report r)
    {
        Ax25Frame inner;
        try
        {
            inner = Ax25Frame.ParseMonitor(s[1..], lenient: true);
        }
        catch (FormatException)
        {
            Other(s, r, "Third-party (unreadable)");
            return;
        }

        var packet = Parse(inner);
        r.Type = "Third-party: " + packet.Type;
        r.Add("Relayed for", inner.Source.ToString());
        r.Add("Original path", inner.Destination + (inner.Digipeaters.Count > 0 ? "," + Path(inner) : ""));
        foreach (var f in packet.Fields.Where(f => f.Key is not ("From" or "To" or "Path")))
        {
            r.Add(f.Key, f.Value);
        }

        if (packet.Position is { } p)
        {
            r.SetPosition(p.Latitude, p.Longitude);
        }

        r.Inner = packet;

        var colon = packet.Summary.IndexOf(": ", StringComparison.Ordinal);
        r.Short = $"{(colon >= 0 ? packet.Summary[(colon + 2)..] : packet.Summary)} (relayed by {r.Source})";
        r.Source = inner.Source.ToString();
    }

    // ---- Helpers ----

    /// <summary>DHM (ddhhmm z or /) or HMS (hhmmss h) timestamps (chapter 6).</summary>
    private static string? Timestamp(ReadOnlySpan<char> t)
    {
        if (t.Length != 7 || !AllDigits(t[..6]))
        {
            return null;
        }

        var a = t[..2].ToString();
        var b = t.Slice(2, 2).ToString();
        var c = t.Slice(4, 2).ToString();
        return t[6] switch
        {
            'z' => $"day {a}, {b}:{c} UTC",
            '/' => $"day {a}, {b}:{c} local",
            'h' => $"{a}:{b}:{c} UTC",
            _ => null,
        };
    }

    private static int Base91(ReadOnlySpan<char> chars)
    {
        var v = 0;
        foreach (var c in chars)
        {
            v = (v * 91) + (c - 33);
        }

        return v;
    }

    private static bool AllDigits(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsField(ReadOnlySpan<char> s) => AllDigits(s) || s.SequenceEqual("...") || s.SequenceEqual("   ");

    private static int Number(ReadOnlySpan<char> s) => AllDigits(s) ? int.Parse(s, Inv) : 0;

    private static string AltitudeText(double feet) =>
        $"{feet.ToString("0", Inv)} ft ({(feet * 0.3048).ToString("0", Inv)} m)";

    private static string Clip(string text) => text.Length > 60 ? text[..57] + "..." : text;

    /// <summary>A position as degrees and decimal minutes, e.g. "49°03.50'N 072°01.75'W".</summary>
    public static string FormatPosition(double lat, double lon)
    {
        static string Part(double v, int degDigits, char pos, char neg)
        {
            var a = Math.Abs(v);
            var deg = (int)a;
            var min = (a - deg) * 60;
            if (Math.Round(min, 2) >= 60)
            {
                deg++;
                min = 0;
            }

            return $"{deg.ToString(new string('0', degDigits), Inv)}°{min.ToString("00.00", Inv)}'{(v < 0 ? neg : pos)}";
        }

        return $"{Part(lat, 2, 'N', 'S')} {Part(lon, 3, 'E', 'W')}";
    }

    /// <summary>Collects a packet's fields while it is parsed.</summary>
    private sealed class Report(string source)
    {
        public List<KeyValuePair<string, string>> Fields { get; } = [];

        public string Source { get; set; } = source;

        public string Type { get; set; } = "APRS";

        public string? Short { get; set; }

        public string? Name { get; set; }

        public string? Motion { get; set; }

        public string? Comment { get; set; }

        public string? SymbolName { get; private set; }

        public string? SymbolCode { get; private set; }

        /// <summary>Name of the object or item reported, if any.</summary>
        public string? ObjectName { get; set; }

        public bool Killed { get; set; }

        /// <summary>The unwrapped packet of third-party traffic.</summary>
        public AprsPacket? Inner { get; set; }

        public GeoPosition? Position { get; private set; }

        public void Add(string key, string? value)
        {
            if (value is not null)
            {
                Fields.Add(new(key, value));
            }
        }

        public void SetPosition(double lat, double lon)
        {
            lat = Math.Clamp(lat, -90, 90);
            lon = Math.Clamp(lon, -180, 180);
            Position = new GeoPosition(lat, lon);
            Add("Position", FormatPosition(lat, lon));
        }

        public void Symbol(char table, char code, char? overlay = null)
        {
            var key = $"{(table is '/' ? '/' : '\\')}{code}";
            var ov = overlay ?? (table is '/' or '\\' ? null : table);
            SymbolName = Symbols.TryGetValue(key, out var name) ? name : null;
            SymbolCode = $"{table}{code}";
            Add("Symbol", $"{table}{code}" + (SymbolName is not null ? $" ({SymbolName}{(ov is not null ? $", overlay {ov}" : "")})" : ""));
        }

        public AprsPacket Build()
        {
            var what = Short;
            if (what is null)
            {
                var head = Type.ToLowerInvariant();
                if (Name is not null)
                {
                    head = $"{head} {Name}";
                }

                var bits = new List<string> { head };
                if (Position is { } p)
                {
                    bits.Add(FormatPosition(p.Latitude, p.Longitude));
                }

                if (SymbolName is not null)
                {
                    bits.Add(SymbolName.ToLowerInvariant());
                }

                if (Motion is not null)
                {
                    bits.Add(Motion);
                }

                if (Comment is not null)
                {
                    bits.Add(Clip(Comment));
                }

                what = bits.Count == 1 ? head : $"{head} {string.Join(", ", bits.Skip(1))}";
            }
            else if (Name is not null && Position is { } p2)
            {
                what = $"{Type.ToLowerInvariant()} {Name}, {FormatPosition(p2.Latitude, p2.Longitude)}, {what}";
            }
            else if (Position is { } p3 && Type is "Weather")
            {
                what = $"{what} at {FormatPosition(p3.Latitude, p3.Longitude)}";
            }

            var packet = new AprsPacket(Type, $"{Source}: {what}", Fields, Position);
            return Inner is { } inner
                ? packet with
                {
                    Station = inner.Station, IsObject = inner.IsObject, Killed = inner.Killed,
                    Symbol = inner.Symbol, SymbolName = inner.SymbolName,
                }
                : packet with
                {
                    Station = ObjectName ?? Source, IsObject = ObjectName is not null, Killed = Killed,
                    Symbol = SymbolCode, SymbolName = SymbolName,
                };
        }
    }
}
