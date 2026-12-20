using System.Globalization;
using System.Text;

namespace FlexDecoder.Modes.Fsk.Dsc;

/// <summary>A position in a DSC call: whole minutes, by quadrant.</summary>
public sealed record DscPosition(double Latitude, double Longitude)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Math.Abs(Math.Truncate(Latitude)):00}°{Math.Abs(Latitude % 1) * 60:00}'{(Latitude >= 0 ? "N" : "S")} {Math.Abs(Math.Truncate(Longitude)):000}°{Math.Abs(Longitude % 1) * 60:00}'{(Longitude >= 0 ? "E" : "W")}");
}

/// <summary>A decoded DSC call: who to whom, why, and what it carried.</summary>
public sealed record DscCall(
    int Format,
    string? To,
    int? Category,
    string? From,
    int? Telecommand1,
    int? Telecommand2,
    string? DistressId,
    int? Nature,
    DscPosition? Position,
    string? Time,
    int? SubsequentComms,
    string? Frequencies,
    int Eos,
    bool EccOk,
    int Errors,
    IReadOnlyList<int> Symbols,
    int Corrected = 0)
{
    public string FormatName => DscNames.Format(Format);

    /// <summary>Distress or urgency (alert-worthy).</summary>
    public bool IsDistress => Format == 112 || Category == 112;

    public bool IsUrgency => Category == 110;

    /// <summary>"Distress", "Urgency", "Safety" or "Routine".</summary>
    public string Priority => Format == 112 ? "Distress" : Category is { } c ? DscNames.Category(c) : "";

    /// <summary>One line for message lists.</summary>
    public string Summary
    {
        get
        {
            var sb = new StringBuilder();
            if (Format == 121)
            {
                return $"ATIS {From ?? "?"}{(EccOk ? "" : " (check failed)")}";
            }

            sb.Append(Format == 112 ? "DISTRESS" : $"{Priority} {FormatName.ToLowerInvariant()}".Trim());
            sb.Append(" from ").Append(Station(From));
            if (To is not null)
            {
                sb.Append(" to ").Append(Format == 102 ? $"area {To}" : Station(To));
            }

            if (Telecommand1 is { } tc && Format != 112)
            {
                sb.Append(": ").Append(DscNames.Telecommand1(tc));
            }

            if (DistressId is not null)
            {
                sb.Append($", distress {Station(DistressId)}");
            }

            if (Nature is { } nature)
            {
                sb.Append(": ").Append(DscNames.Nature(nature));
            }

            if (Position is not null)
            {
                sb.Append(" at ").Append(Position);
            }

            if (Time is not null)
            {
                sb.Append(' ').Append(Time).Append(" UTC");
            }

            if (Frequencies is not null)
            {
                sb.Append(", ").Append(Frequencies);
            }

            if (!EccOk)
            {
                sb.Append(" (check failed)");
            }

            return sb.ToString();
        }
    }

    /// <summary>"366123450 (USA)", "coast 002320011 (United Kingdom)".</summary>
    public static string Station(string? mmsi)
    {
        if (mmsi is null)
        {
            return "?";
        }

        var (kind, country) = Mmsi.Describe(mmsi);
        var who = kind is null ? mmsi : $"{kind} {mmsi}";
        return country is null ? who : $"{who} ({country})";
    }
}

public static class DscParser
{
    /// <summary>Reads a frame's fields. Null when it is too short or garbled to make sense of.</summary>
    public static DscCall? Parse(DscFrame frame)
    {
        var s = frame.Symbols;
        var eos = -1;
        for (var i = 2; i < s.Count - 1; i++)
        {
            if (s[i] is DscReceiver.EosAcknowledgeRequest or DscReceiver.EosAcknowledgeGiven or DscReceiver.EosOther)
            {
                eos = i;
                break;
            }
        }

        if (eos < 0 || s[0] < 0)
        {
            return null;
        }

        var format = s[0];
        var i0 = s[1] == format ? 2 : 1;
        var body = s.Skip(i0).Take(eos - i0).ToList();
        var p = 0;
        string? Take5() => p + 5 <= body.Count ? Digits(body.Skip((p += 5) - 5).Take(5)) : null;
        int? Take1() => p < body.Count ? body[p++] : null;

        string? to = null;
        string? from;
        int? category = null, tc1 = null, tc2 = null, nature = null, subsequent = null;
        string? distressId = null, time = null, frequencies = null;
        DscPosition? position = null;

        if (format == 121)
        {
            // ATIS (inland waterways, EN 300 698): the ten-digit transmitter identity. Only the
            // format specifier is confirmed from published descriptions; the identity in the
            // first five symbols is an assumption.
            from = Take5();
        }
        else if (format == 112)
        {
            from = Mmsi.FromDigits(Take5());
            nature = Take1();
            position = Position(Take5());
            time = Time(body, ref p);
            subsequent = Take1();
        }
        else
        {
            if (format != 116)
            {
                var address = Take5();
                to = format == 102 ? Area(address) : Mmsi.FromDigits(address);
            }

            category = Take1();
            from = Mmsi.FromDigits(Take5());
            tc1 = Take1();
            if (category == 112 && tc1 is 110 or 112)
            {
                // A distress acknowledgement or relay has one telecommand only; the distressed
                // ship's identity follows it at once (ITU-R M.493).
                distressId = Mmsi.FromDigits(Take5());
                nature = Take1();
                position = Position(Take5());
                time = Time(body, ref p);
                subsequent = Take1();
            }
            else
            {
                tc2 = Take1();
                if (p + 6 <= body.Count)
                {
                    frequencies = Frequencies(body.Skip(p).Take(6).ToList());
                    p += 6;
                }
            }
        }

        return new DscCall(format, to, category, from, tc1, tc2, distressId, nature, position, time, subsequent,
            frequencies, s[eos], frame.EccOk, frame.Errors, s, frame.Corrected);
    }

    /// <summary>Symbols 0–99 as two decimal digits each; null if any is not a digit pair.</summary>
    internal static string? Digits(IEnumerable<int> symbols)
    {
        var sb = new StringBuilder();
        foreach (var v in symbols)
        {
            if (v is < 0 or > 99)
            {
                return null;
            }

            sb.Append(v.ToString("00", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>Ten digits: quadrant (0 NE, 1 NW, 2 SE, 3 SW), lat ddmm, lon dddmm. Null for 9999999999.</summary>
    internal static DscPosition? Position(string? digits)
    {
        if (digits is not { Length: 10 } || digits == "9999999999")
        {
            return null;
        }

        var q = digits[0] - '0';
        if (q > 3)
        {
            return null;
        }

        var lat = int.Parse(digits[1..3], CultureInfo.InvariantCulture) + (int.Parse(digits[3..5], CultureInfo.InvariantCulture) / 60.0);
        var lon = int.Parse(digits[5..8], CultureInfo.InvariantCulture) + (int.Parse(digits[8..10], CultureInfo.InvariantCulture) / 60.0);
        if (lat > 90 || lon > 180)
        {
            return null;
        }

        return new DscPosition(q is 2 or 3 ? -lat : lat, q is 1 or 3 ? -lon : lon);
    }

    private static string? Time(List<int> body, ref int p)
    {
        if (p + 2 > body.Count)
        {
            return null;
        }

        var digits = Digits(body.Skip(p).Take(2));
        p += 2;
        return digits is null or "8888" ? null : $"{digits[..2]}:{digits[2..]}";
    }

    /// <summary>Geographic area: quadrant, lat dd, lon ddd, Δlat dd, Δlon ddd (degrees).</summary>
    private static string? Area(string? digits)
    {
        if (digits is not { Length: 10 })
        {
            return digits;
        }

        var q = digits[0] - '0';
        var ns = q is 2 or 3 ? "S" : "N";
        var ew = q is 1 or 3 ? "W" : "E";
        return $"{digits[1..3]}°{ns} {digits[3..6]}°{ew} +{digits[6..8]}° +{digits[8..10]}°";
    }

    /// <summary>RX and TX frequency (3 symbols each): 100 Hz units, or an HF/VHF channel.</summary>
    private static string? Frequencies(List<int> six)
    {
        string? One(List<int> three)
        {
            if (three.All(v => v == 126))
            {
                return null;
            }

            var d = Digits(three);
            if (d is null)
            {
                return null;
            }

            return d[0] switch
            {
                '0' or '1' or '2' => (int.Parse(d, CultureInfo.InvariantCulture) / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " kHz",
                '3' => $"HF ch {int.Parse(d[1..], CultureInfo.InvariantCulture)}",
                '9' => $"VHF ch {int.Parse(d[2..], CultureInfo.InvariantCulture)}",
                _ => d,
            };
        }

        var rx = One(six.Take(3).ToList());
        var tx = One(six.Skip(3).ToList());
        return rx is null && tx is null ? null : tx is null ? $"RX {rx}" : $"RX {rx ?? "-"} / TX {tx}";
    }
}

public static class DscNames
{
    public static string Format(int f) => f switch
    {
        102 => "Geographic area",
        112 => "Distress",
        114 => "Group",
        116 => "All ships",
        120 => "Individual",
        121 => "ATIS identification",
        123 => "Individual (semi-automatic)",
        _ => $"Format {f}",
    };

    public static string Category(int c) => c switch
    {
        100 => "Routine",
        108 => "Safety",
        110 => "Urgency",
        112 => "Distress",
        _ => $"Category {c}",
    };

    public static string Nature(int n) => n switch
    {
        100 => "Fire, explosion",
        101 => "Flooding",
        102 => "Collision",
        103 => "Grounding",
        104 => "Listing, in danger of capsizing",
        105 => "Sinking",
        106 => "Disabled and adrift",
        107 => "Undesignated distress",
        108 => "Abandoning ship",
        109 => "Piracy / armed robbery",
        110 => "Man overboard",
        112 => "EPIRB emission",
        _ => $"Nature {n}",
    };

    public static string Telecommand1(int t) => t switch
    {
        100 => "F3E/G3E all modes telephony",
        101 => "F3E/G3E duplex telephony",
        103 => "Polling",
        104 => "Unable to comply",
        105 => "End of call",
        106 => "Data",
        109 => "J3E telephony",
        110 => "Distress acknowledgement",
        112 => "Distress relay",
        113 => "F1B/J2B TTY-FEC",
        115 => "F1B/J2B TTY-ARQ",
        118 => "Test",
        121 => "Position update",
        126 => "No information",
        _ => $"Telecommand {t}",
    };

    public static string Eos(int e) => e switch
    {
        117 => "Acknowledgement requested",
        122 => "Acknowledgement",
        127 => "End of sequence",
        _ => $"EOS {e}",
    };
}
