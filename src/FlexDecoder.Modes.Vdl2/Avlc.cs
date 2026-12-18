using System.Globalization;
using System.Text;
using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Vdl2;

/// <summary>A VDL2 station address: 3-bit type and 24-bit address (an aircraft's ICAO address, or a ground station's).</summary>
/// <param name="Type">1 aircraft, 4 ground station (ICAO-administered), 5 ground station (delegated), 7 all stations.</param>
public readonly record struct Vdl2Address(int Type, uint Address)
{
    public bool IsAircraft => Type == 1;

    public bool IsGround => Type is 4 or 5;

    public string TypeName => Type switch
    {
        1 => "Aircraft",
        4 => "Ground",
        5 => "Ground (delegated)",
        7 => "All stations",
        _ => "Type " + Type.ToString(CultureInfo.InvariantCulture),
    };

    public override string ToString() => Address.ToString("X6", CultureInfo.InvariantCulture);
}

/// <summary>An AVLC frame (VDL2 link layer) whose FCS checked.</summary>
/// <param name="Destination">Where it goes.</param>
/// <param name="Source">Who sent it.</param>
/// <param name="CommandResponse">Destination address's C/R bit.</param>
/// <param name="AirGround">Source address's A/G bit: set when an aircraft is on the ground (or the frame is from a ground station).</param>
/// <param name="Control">The HDLC control octet.</param>
/// <param name="Info">Information field (may be empty).</param>
/// <param name="Acars">The ACARS block carried, if the information field is ACARS.</param>
/// <param name="Octets">The whole frame, FCS included.</param>
public sealed record AvlcFrame(
    Vdl2Address Destination,
    Vdl2Address Source,
    bool CommandResponse,
    bool AirGround,
    byte Control,
    byte[] Info,
    AcarsMessage? Acars,
    byte[] Octets)
{
    /// <summary>Sent by an aircraft (otherwise by a ground station).</summary>
    public bool IsDownlink => Source.IsAircraft;

    /// <summary>"I", "S" or "U".</summary>
    public string FrameKind => (Control & 1) == 0 ? "I" : (Control & 3) == 1 ? "S" : "U";

    /// <summary>The control field spelt out, e.g. "I N(S)=2 N(R)=5", "RR N(R)=3", "XID P", "UI".</summary>
    public string ControlName
    {
        get
        {
            var pf = (Control & 0x10) != 0 ? " P/F" : "";
            if ((Control & 1) == 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"I N(S)={(Control >> 1) & 7} N(R)={Control >> 5}{pf}");
            }

            if ((Control & 3) == 1)
            {
                var s = ((Control >> 2) & 3) switch { 0 => "RR", 1 => "RNR", 2 => "REJ", _ => "SREJ" };
                return string.Create(CultureInfo.InvariantCulture, $"{s} N(R)={Control >> 5}{pf}");
            }

            var u = (Control & ~0x10) switch
            {
                0x03 => "UI",
                0x2F => "SABM",
                0x6F => "SABME",
                0x43 => "DISC",
                0x63 => "UA",
                0x0F => "DM",
                0x87 => "FRMR",
                0xAF => "XID",
                0xE3 => "TEST",
                _ => string.Create(CultureInfo.InvariantCulture, $"U 0x{Control:X2}"),
            };
            return u + pf;
        }
    }

    /// <summary>Parses a frame (FCS included). Null if it is too short or its FCS is wrong.</summary>
    public static AvlcFrame? TryParse(byte[] octets)
    {
        if (octets.Length < 11 || !Hdlc.CheckFcs(octets))
        {
            return null;
        }

        var (dst, cr) = ReadAddress(octets.AsSpan(0, 4));
        var (src, ag) = ReadAddress(octets.AsSpan(4, 4));
        var control = octets[8];
        var info = octets[9..^2];
        AcarsMessage? acars = null;
        if (info.Length > 3 && info[0] == 0xFF && info[1] == 0xFF && info[2] == 0x01)
        {
            acars = HfdlPduParser.ParseAcars(info.AsSpan(3), src.IsAircraft);
        }

        return new AvlcFrame(dst, src, cr, ag, control, info, acars, octets);
    }

    /// <summary>
    /// Reads a 4-octet address field: 7 bits per octet above the extension bit, least significant
    /// octet first, giving 28 bits sent most significant first; bit-reversed, the top bit is C/R
    /// or A/G, then the 3-bit type and 24-bit address.
    /// </summary>
    public static (Vdl2Address Address, bool Flag) ReadAddress(ReadOnlySpan<byte> b)
    {
        uint v = 0;
        for (var i = 0; i < 4; i++)
        {
            v |= (uint)(b[i] >> 1) << (7 * i);
        }

        var r = Reverse28(v);
        return (new Vdl2Address((int)((r >> 24) & 7), r & 0xFFFFFF), (r >> 27) != 0);
    }

    /// <summary>The 4 octets of an address field; <paramref name="last"/> sets the extension bit of its last octet.</summary>
    public static byte[] WriteAddress(Vdl2Address address, bool flag, bool last)
    {
        var r = ((flag ? 1u : 0u) << 27) | ((uint)(address.Type & 7) << 24) | (address.Address & 0xFFFFFF);
        var v = Reverse28(r);
        var b = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            b[i] = (byte)(((v >> (7 * i)) & 0x7F) << 1);
        }

        if (last)
        {
            b[3] |= 1;
        }

        return b;
    }

    private static uint Reverse28(uint v)
    {
        uint r = 0;
        for (var i = 0; i < 28; i++)
        {
            r = (r << 1) | ((v >> i) & 1);
        }

        return r;
    }

    /// <summary>One line for message lists.</summary>
    public string Summary()
    {
        var sb = new StringBuilder();
        sb.Append(Source.IsAircraft ? "Aircraft " : Source.IsGround ? "Ground " : Source.TypeName + " ").Append(Source)
            .Append(" → ")
            .Append(Destination.IsAircraft ? "aircraft " : Destination.IsGround ? "ground " : Destination.TypeName.ToLowerInvariant() + " ").Append(Destination)
            .Append(": ");
        if (Acars is { } a)
        {
            sb.Append(HfdlPduFormatter.Summary(a));
        }
        else if (Info.Length > 0)
        {
            sb.Append(ControlName).Append(", ").Append(Info.Length).Append(" octets").Append(InfoKind() is { } k ? " (" + k + ")" : "");
        }
        else
        {
            sb.Append(ControlName);
        }

        return sb.ToString();
    }

    /// <summary>What the information field seems to carry when it is not ACARS.</summary>
    public string? InfoKind() => Info switch
    {
        [0xFF, 0xFF, 0x01, ..] => "ACARS, unreadable",
        [0xFF, 0xFF, ..] => "ACARS envelope",
        _ when (Control & ~0x10) == 0xAF => "XID parameters",
        _ when FrameKind == "I" => "ATN / ISO 8208",
        _ => null,
    };

    /// <summary>Several lines for the detail view.</summary>
    public string Details()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Source.TypeName} {Source} → {Destination.TypeName} {Destination}, {ControlName}"
            + (CommandResponse ? ", response" : ", command") + (Source.IsAircraft && AirGround ? ", on ground" : ""));
        if (Acars is { } a)
        {
            sb.AppendLine($"ACARS mode {a.Mode}, reg {a.Tail}, ack {Printable(a.Ack)}, label {a.Label}, block {Printable(a.BlockId)}"
                + (a.MessageNumber is { } num ? $", msg {num}" : "")
                + (a.FlightId is { } fl ? $", flight {fl.Trim()}" : "")
                + (a.CrcOk ? "" : ", BCS bad")
                + (a.FinalBlock ? "" : ", more blocks follow")
                + (a.Blocks > 1 ? $", joined from {a.Blocks} blocks" : "")
                + (a.EarlierBlocksMissing ? ", earlier blocks missing" : ""));
            foreach (var line in a.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                sb.AppendLine("  " + line);
            }

            var decoded = a.DecodeApplication() is { } app ? FlexDecoder.Modes.Acars.Arinc622Formatter.Details(app)
                : a.DecodeMiam() is { } miam ? FlexDecoder.Modes.Acars.MiamFormatter.Details(miam, a.IsDownlink)
                : null;
            if (decoded is not null)
            {
                foreach (var line in decoded.Split('\n'))
                {
                    sb.AppendLine("    " + line.TrimEnd('\r'));
                }
            }
        }
        else if (Info.Length > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Info ({Info.Length} octets{(InfoKind() is { } k ? ", " + k : "")})");
        }

        sb.Append(Convert.ToHexString(Octets));
        return sb.ToString();
    }

    private static string Printable(char c) => c is >= ' ' and < (char)0x7F ? c.ToString() : $"0x{(int)c:X2}";
}
