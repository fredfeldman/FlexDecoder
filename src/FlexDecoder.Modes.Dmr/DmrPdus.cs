using System.Globalization;
using System.Text;

namespace FlexDecoder.Modes.Dmr;

/// <summary>Service Options of a call (TS 102 361-2 table 7.11).</summary>
public readonly record struct DmrServiceOptions(int Value)
{
    public bool Emergency => (Value & 0x80) != 0;

    /// <summary>Privacy (encryption) is on. The content is never decrypted.</summary>
    public bool Privacy => (Value & 0x40) != 0;

    public bool Broadcast => (Value & 0x08) != 0;

    public bool OpenVoiceCallMode => (Value & 0x04) != 0;

    /// <summary>0 none, 1 to 3 (3 highest).</summary>
    public int Priority => Value & 0x03;
}

/// <summary>A Full Link Control PDU: 9 octets (TS 102 361-1 figure 7.1).</summary>
public sealed record DmrLc(byte[] Octets)
{
    public bool ProtectFlag => (Octets[0] & 0x80) != 0;

    public int Flco => Octets[0] & 0x3F;

    public int Fid => Octets[1];

    public bool Standard => Fid == 0;

    /// <summary>Group or unit-to-unit voice channel user LC (FLCO 0 or 3, SFID).</summary>
    public bool IsVoiceUser => Standard && Flco is 0 or 3;

    public bool IsGroup => Flco == 0;

    public DmrServiceOptions Options => new(Octets[2]);

    public int Destination => (Octets[3] << 16) | (Octets[4] << 8) | Octets[5];

    public int Source => (Octets[6] << 16) | (Octets[7] << 8) | Octets[8];

    /// <summary>Terminator Data LC (TS 102 361-3 table 7.1): destination, source and G/I.</summary>
    public bool IsTerminatorData => Standard && Flco == 0x30;

    public int TdDestination => (Octets[2] << 16) | (Octets[3] << 8) | Octets[4];

    public int TdSource => (Octets[5] << 16) | (Octets[6] << 8) | Octets[7];

    public bool TdGroup => (Octets[8] & 0x80) != 0;

    public string Name => !Standard ? $"FLCO {Flco} with manufacturer FID 0x{Fid:X2}" : Flco switch
    {
        0 => "Group voice channel user",
        3 => "Unit to unit voice channel user",
        4 => "Talker alias header",
        5 => "Talker alias block 1",
        6 => "Talker alias block 2",
        7 => "Talker alias block 3",
        8 => "GPS info",
        0x30 => "Terminator data",
        _ => $"FLCO {Flco}",
    };

    /// <summary>The GPS Info LC (TS 102 361-2 table 7.3), when this is one: position error code, latitude, longitude.</summary>
    public (int Error, double Latitude, double Longitude)? Gps
    {
        get
        {
            if (!Standard || Flco != 8)
            {
                return null;
            }

            var bits = DmrBits.FromBytes(Octets);
            var error = DmrBits.Value(bits.AsSpan(20, 3));
            var lon = (int)DmrBits.LongValue(bits.AsSpan(23, 25));
            var lat = (int)DmrBits.LongValue(bits.AsSpan(48, 24));
            lon = (lon << 7) >> 7;
            lat = (lat << 8) >> 8;
            return (error, lat * 180.0 / (1 << 24), lon * 360.0 / (1 << 25));
        }
    }

    public string Hex => Convert.ToHexString(Octets);

    public static DmrLc FromBits(ReadOnlySpan<byte> bits72) => new(DmrBits.ToBytes(bits72));
}

/// <summary>Collects talker alias header and blocks (TS 102 361-2 clauses 5.4.3, 7.1.1.4 and 7.1.1.5).</summary>
public sealed class DmrTalkerAlias
{
    private readonly byte[]?[] _parts = new byte[4][];
    private int _format = -1;
    private int _length;

    public void Add(DmrLc lc)
    {
        if (!lc.Standard || lc.Flco is < 4 or > 7)
        {
            return;
        }

        var bits = DmrBits.FromBytes(lc.Octets);
        if (lc.Flco == 4)
        {
            var format = DmrBits.Value(bits.AsSpan(16, 2));
            var length = DmrBits.Value(bits.AsSpan(18, 5));
            if (format != _format || length != _length)
            {
                Array.Clear(_parts);
            }

            _format = format;
            _length = length;
            _parts[0] = bits[23..72];
        }
        else
        {
            _parts[lc.Flco - 4] = bits[16..72];
        }
    }

    public void Clear()
    {
        Array.Clear(_parts);
        _format = -1;
        _length = 0;
    }

    /// <summary>The alias once the header and every block its length needs are in, else null.</summary>
    public string? Text
    {
        get
        {
            if (_format < 0 || _parts[0] is null || _length == 0)
            {
                return null;
            }

            var unitBits = _format switch { 0 => 7, 3 => 16, _ => 8 };
            var all = new List<byte>();

            // For 8- and 16-bit formats the header's first data bit is reserved.
            all.AddRange(unitBits == 7 ? _parts[0]! : _parts[0]!.Skip(1));
            for (var i = 1; i < 4 && all.Count < _length * unitBits; i++)
            {
                if (_parts[i] is not { } p)
                {
                    return null;
                }

                all.AddRange(p);
            }

            if (all.Count < _length * unitBits)
            {
                return null;
            }

            var span = all.ToArray().AsSpan();
            return _format switch
            {
                0 => Seven(span, _length),
                1 => Encoding.Latin1.GetString(DmrBits.ToBytes(span[..(_length * 8)])),
                2 => Encoding.UTF8.GetString(DmrBits.ToBytes(span[..(_length * 8)])),
                _ => Encoding.BigEndianUnicode.GetString(DmrBits.ToBytes(span[..(_length * 16)])),
            };
        }
    }

    private static string Seven(ReadOnlySpan<byte> bits, int count)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            sb.Append((char)DmrBits.Value(bits.Slice(i * 7, 7)));
        }

        return DmrText.Printable(sb.ToString());
    }
}

/// <summary>A Short LC from the CACH (TS 102 361-2 clause 7.1.3, TS 102 361-4 clause 7.1.2).</summary>
public sealed record DmrShortLc(int Opcode, int Data)
{
    public string Describe()
    {
        switch (Opcode)
        {
            case 0:
                return "Null";
            case 1:
                return $"Activity: TS1 {Activity((Data >> 20) & 0xF)}, TS2 {Activity((Data >> 16) & 0xF)}";
            case 2:
            case 3:
                var model = (Data >> 22) & 3;
                var (net, site) = DmrSystemCode.Split(model, (Data >> 10) & 0xFFF);
                var tail = Opcode == 2
                    ? ((Data >> 9) & 1) == 1 ? ", registration required" : ""
                    : ((Data >> 9) & 1) == 1 ? ", composite control channel" : "";
                return $"{(Opcode == 2 ? "Control channel" : "Payload channel")} system: {DmrSystemCode.ModelName(model)} network {net}, site {site}{tail}";
            default:
                return $"Short LC opcode {Opcode}: 0x{Data:X6}";
        }
    }

    /// <summary>For C_SYS_Parms/P_SYS_Parms: the 14 most significant bits of the system identity code.</summary>
    public int? SystemCode14 => Opcode is 2 or 3 ? (Data >> 10) & 0x3FFF : null;

    public static string Activity(int code) => code switch
    {
        0 => "idle",
        2 => "group CSBK",
        3 => "individual CSBK",
        8 => "group voice",
        9 => "individual voice",
        10 => "individual data",
        11 => "group data",
        12 => "emergency group voice",
        13 => "emergency individual voice",
        _ => $"code {code}",
    };
}

/// <summary>The System Identity Code of Tier III (TS 102 361-4 clause 6.3.2.2.1.1, table 6.5).</summary>
public static class DmrSystemCode
{
    public static string ModelName(int model) => model switch
    {
        0 => "Tiny",
        1 => "Small",
        2 => "Large",
        _ => "Huge",
    };

    /// <summary>Splits the 12 NET + SITE bits by model; SITE is shown as coded.</summary>
    public static (int Net, int Site) Split(int model, int netSite12)
    {
        var siteBits = model switch { 0 => 3, 1 => 5, 2 => 8, _ => 10 };
        return (netSite12 >> siteBits, netSite12 & ((1 << siteBits) - 1));
    }

    /// <summary>A 16-bit C_SYScode as "Small net 5 site 3 (PAR 0)".</summary>
    public static string Describe(int sysCode)
    {
        var model = (sysCode >> 14) & 3;
        var (net, site) = Split(model, (sysCode >> 2) & 0xFFF);
        return $"{ModelName(model)} network {net}, site {site}";
    }

    /// <summary>Key naming a system (model and network) regardless of site.</summary>
    public static string SystemKey(int sysCode14)
    {
        var model = (sysCode14 >> 12) & 3;
        var (net, _) = Split(model, sysCode14 & 0xFFF);
        return $"{ModelName(model)}-{net}";
    }
}

/// <summary>A CSBK or MBC header: 10 octets before the CRC (TS 102 361-1 figure 7.8).</summary>
public sealed record DmrCsbk(byte[] Octets)
{
    public bool LastBlock => (Octets[0] & 0x80) != 0;

    public int Opcode => Octets[0] & 0x3F;

    public int Fid => Octets[1];

    public bool Standard => Fid == 0;

    public int Address(int octet) => (Octets[octet] << 16) | (Octets[octet + 1] << 8) | Octets[octet + 2];

    /// <summary>Preamble CSBK (TS 102 361-2 table 7.7).</summary>
    public bool IsPreamble => Standard && Opcode == 0x3D;

    public string Hex => Convert.ToHexString(Octets);

    /// <summary>The CSBK opcode's name in TS 102 361-2 and -4 annex B, or "opcode n".</summary>
    public string Name => !Standard ? $"opcode {Opcode} with manufacturer FID 0x{Fid:X2}" : Opcode switch
    {
        4 => "Unit to unit voice service request",
        5 => "Unit to unit voice service answer",
        7 => "Channel timing",
        0x26 => "Negative acknowledge",
        0x38 => Octets[2] == 0 && Octets[3] == 0 ? "BS outbound activation" : "Talkgroup data channel grant (multi-item)",
        0x3D => "Preamble",
        25 => "Aloha",
        26 => "UDT outbound header",
        27 => "UDT inbound header",
        28 => "Ahoy",
        30 => "Ackvitation",
        31 => "Random access request",
        32 => "Acknowledgement (TSCC outbound)",
        33 => "Acknowledgement (TSCC inbound)",
        34 => "Acknowledgement (payload outbound)",
        35 => "Acknowledgement (payload inbound)",
        36 => "DGNA UDT outbound header",
        37 => "DGNA UDT inbound header",
        40 => "Announcement",
        42 => "Maintenance",
        46 => "Payload channel clear",
        47 => "Protect",
        48 => "Private voice channel grant",
        49 => "Talkgroup voice channel grant",
        50 => "Broadcast talkgroup voice channel grant",
        51 => "Private data channel grant",
        52 => "Talkgroup data channel grant",
        53 => "Duplex private voice channel grant",
        54 => "Duplex private data channel grant",
        55 => "Private data channel grant (multi-item)",
        57 => "Move TSCC",
        _ => $"opcode {Opcode}",
    };
}

/// <summary>A data header block (TS 102 361-1 clause 9.2): 10 octets before the CRC.</summary>
public sealed record DmrDataHeader(byte[] Octets)
{
    public bool Group => (Octets[0] & 0x80) != 0;

    public bool ResponseRequested => (Octets[0] & 0x40) != 0;

    /// <summary>Data Packet Format (table 9.30).</summary>
    public int Format => Octets[0] & 0x0F;

    public int Sap => Octets[1] >> 4;

    public int Destination => (Octets[2] << 16) | (Octets[3] << 8) | Octets[4];

    public int Source => (Octets[5] << 16) | (Octets[6] << 8) | Octets[7];

    public bool Confirmed => Format == 3;

    /// <summary>Pad octet count of a confirmed or unconfirmed header.</summary>
    public int PadOctets => ((Octets[0] & 0x10) << 0) | (Octets[1] & 0x0F);

    /// <summary>
    /// Blocks that follow the header: BF for (un)confirmed and response headers, the appended blocks
    /// for short data, UAB + 1 for UDT; 0 for status/precoded and proprietary headers.
    /// </summary>
    public int BlocksToFollow => Format switch
    {
        1 or 2 or 3 => Octets[8] & 0x7F,
        0x0D or 0x0E => (((Octets[0] >> 4) & 3) << 4) | (Octets[1] & 0x0F),
        0 => (Octets[8] & 3) + 1,
        _ => 0,
    };

    /// <summary>Defined Data format (table 9.50), for a DD_HEAD.</summary>
    public int DefinedDataFormat => Octets[8] >> 2;

    /// <summary>UDT format (table 9.51) and pad nibbles, for a UDT header.</summary>
    public int UdtFormat => Octets[1] & 0x0F;

    public int UdtPadNibbles => Octets[8] >> 3;

    public int UdtOpcode => Octets[9] & 0x3F;

    public bool IsStatus => Format == 0x0E && BlocksToFollow == 0;

    public int StatusValue => ((Octets[8] & 3) << 8) | Octets[9];

    public string FormatName => Format switch
    {
        0 => "Unified data transport",
        1 => "Response",
        2 => "Unconfirmed data",
        3 => "Confirmed data",
        0x0D => "Short data (defined)",
        0x0E => IsStatus ? "Short data (status/precoded)" : "Short data (raw)",
        0x0F => "Proprietary",
        _ => $"Format {Format}",
    };

    public string SapName => Sap switch
    {
        0 => "UDT",
        2 => "TCP/IP header compression",
        3 => "UDP/IP header compression",
        4 => "IP packet data",
        5 => "ARP",
        9 => "Proprietary packet data",
        10 => "Short data",
        _ => $"SAP {Sap}",
    };

    public string Hex => Convert.ToHexString(Octets);
}

/// <summary>Text in DMR data (TS 102 361-1 tables 9.50 and 9.51).</summary>
public static class DmrText
{
    static DmrText()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>Defined Data short data, by DD format; null when the format is not text.</summary>
    public static string? DefinedData(int format, ReadOnlySpan<byte> octets)
    {
        try
        {
            return format switch
            {
                0 => null,
                1 => Bcd(octets),
                2 => Printable(string.Concat(octets.ToArray().Select(b => (char)(b & 0x7F)))),
                >= 3 and <= 0x11 => Printable(Encoding.GetEncoding(Iso8859Page(format)).GetString(octets)),
                0x12 => Printable(Encoding.UTF8.GetString(octets)),
                0x13 => Printable(Utf16WithBom(octets)),
                0x14 => Printable(Encoding.BigEndianUnicode.GetString(octets)),
                0x15 => Printable(Encoding.Unicode.GetString(octets)),
                0x16 or 0x17 => Printable(new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(octets)),
                0x18 => Printable(Encoding.UTF32.GetString(octets)),
                _ => null,
            };
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static string DefinedDataFormatName(int format) => format switch
    {
        0 => "binary",
        1 => "BCD",
        2 => "7-bit characters",
        >= 3 and <= 0x11 => $"ISO/IEC 8859-{Iso8859Part(format)}",
        0x12 => "UTF-8",
        0x13 => "UTF-16",
        0x14 => "UTF-16BE",
        0x15 => "UTF-16LE",
        0x16 => "UTF-32",
        0x17 => "UTF-32BE",
        0x18 => "UTF-32LE",
        _ => $"format {format}",
    };

    private static int Iso8859Part(int format) => format switch
    {
        <= 0x0D => format - 2,

        // 8859-12 was never published: the table goes from -11 to -13.
        _ => format - 1,
    };

    private static int Iso8859Page(int format) => 28590 + Iso8859Part(format);

    private static string Utf16WithBom(ReadOnlySpan<byte> octets)
    {
        if (octets.Length >= 2 && octets[0] == 0xFF && octets[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(octets[2..]);
        }

        return Encoding.BigEndianUnicode.GetString(octets.Length >= 2 && octets[0] == 0xFE && octets[1] == 0xFF ? octets[2..] : octets);
    }

    /// <summary>UDT appended data (TS 102 361-4 annex B.3) as text, by UDT format; null when not text.</summary>
    public static string? Udt(int format, ReadOnlySpan<byte> bits)
    {
        switch (format)
        {
            case 2:
                return Bcd(DmrBits.ToBytes(bits[..(bits.Length / 8 * 8)])).TrimEnd('F');
            case 3:
                var sb = new StringBuilder();
                for (var i = 0; i + 7 <= bits.Length; i += 7)
                {
                    sb.Append((char)DmrBits.Value(bits.Slice(i, 7)));
                }

                return Printable(sb.ToString());
            case 4:
                return Printable(Encoding.Latin1.GetString(DmrBits.ToBytes(bits[..(bits.Length / 8 * 8)])));
            case 5:
                return Printable(Encoding.ASCII.GetString(DmrBits.ToBytes(bits[..(bits.Length / 8 * 8)])));
            case 7:
                return Printable(Encoding.BigEndianUnicode.GetString(DmrBits.ToBytes(bits[..(bits.Length / 16 * 16)])));
            default:
                return null;
        }
    }

    public static string UdtFormatName(int format) => format switch
    {
        0 => "binary",
        1 => "MS or talkgroup address",
        2 => "BCD",
        3 => "ISO 7-bit characters",
        4 => "ISO 8-bit characters",
        5 => "NMEA location",
        6 => "IP address",
        7 => "UTF-16BE",
        8 or 9 => "manufacturer specific",
        10 => "mixed address and UTF-16BE",
        _ => $"format {format}",
    };

    private static string Bcd(ReadOnlySpan<byte> octets)
    {
        var sb = new StringBuilder();
        foreach (var b in octets)
        {
            sb.Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 0xF]);
        }

        return sb.ToString();
    }

    /// <summary>Drops trailing padding and shows control characters as dots.</summary>
    public static string Printable(string s)
    {
        var t = s.TrimEnd('\0', '￿', ' ', '\u007F');
        return string.Concat(t.Select(c => c is '\r' or '\n' || !char.IsControl(c) ? c : '·'));
    }

    /// <summary>True when most characters are letters, digits, punctuation or spaces.</summary>
    public static bool LooksLikeText(string s) =>
        s.Length > 0 && s.Count(c => char.IsLetterOrDigit(c) || char.IsPunctuation(c) || char.IsWhiteSpace(c) || char.IsSymbol(c)) >= 0.85 * s.Length;

    public static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);
}
