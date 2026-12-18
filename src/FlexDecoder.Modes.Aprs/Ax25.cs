using System.Text;

namespace FlexDecoder.Modes.Aprs;

/// <summary>
/// One AX.25 address subfield: callsign and SSID, plus the bit at the top of the SSID octet
/// (C for destination and source, H, "has been repeated", for a digipeater).
/// </summary>
/// <remarks>
/// AX.25 2.2 (TAPR, July 1998) §3.12: six upper-case ASCII characters shifted one bit left,
/// padded with spaces, then an SSID octet laid out CRRSSSS0, whose low bit is the HDLC address
/// extension bit (1 on the last octet of the address field).
/// </remarks>
public sealed record Ax25Address(string Callsign, int Ssid, bool HighBit = false)
{
    /// <summary>"CALL-SSID", without the SSID when it is 0.</summary>
    public override string ToString() => Ssid == 0 ? Callsign : $"{Callsign}-{Ssid}";

    /// <summary>Parses "CALL" or "CALL-SSID"; a trailing '*' sets <see cref="HighBit"/> (has been repeated).</summary>
    public static Ax25Address Parse(string text)
    {
        var repeated = text.EndsWith('*');
        if (repeated)
        {
            text = text[..^1];
        }

        var dash = text.IndexOf('-');
        var call = dash < 0 ? text : text[..dash];
        var ssid = dash < 0 ? 0 : int.Parse(text[(dash + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        if (call.Length is 0 or > 6 || ssid is < 0 or > 15)
        {
            throw new FormatException($"'{text}' is not an AX.25 address.");
        }

        return new Ax25Address(call.ToUpperInvariant(), ssid, repeated);
    }

    /// <summary>
    /// Reads a name from a third-party header, which "does not need to adhere to the AX.25
    /// address restrictions" (APRS 1.2 chapter 17): anything up to '-' is the call, and an
    /// SSID that is not a number 0–15 stays part of it.
    /// </summary>
    public static Ax25Address ParseLenient(string text)
    {
        var repeated = text.EndsWith('*');
        if (repeated)
        {
            text = text[..^1];
        }

        var dash = text.LastIndexOf('-');
        if (dash > 0 && int.TryParse(text.AsSpan(dash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ssid) && ssid <= 15)
        {
            return new Ax25Address(text[..dash], ssid, repeated);
        }

        return new Ax25Address(text, 0, repeated);
    }

    internal void Write(List<byte> octets, bool last)
    {
        for (var i = 0; i < 6; i++)
        {
            var c = i < Callsign.Length ? Callsign[i] : ' ';
            octets.Add((byte)(c << 1));
        }

        // Reserved bits (RR) are set to one when not used (§3.12.2).
        octets.Add((byte)((HighBit ? 0x80 : 0) | 0x60 | ((Ssid & 0x0F) << 1) | (last ? 1 : 0)));
    }
}

/// <summary>An AX.25 frame as received: the address field, control, PID (I and UI frames only) and information field.</summary>
public sealed record Ax25Frame(
    Ax25Address Destination,
    Ax25Address Source,
    IReadOnlyList<Ax25Address> Digipeaters,
    byte Control,
    byte? Pid,
    byte[] Info)
{
    /// <summary>Control field of an Unnumbered Information frame, P/F bit clear (AX.25 2.2 §4.3.3; APRS: always 0x03).</summary>
    public const byte UiControl = 0x03;

    /// <summary>PID "no layer 3 protocol" (AX.25 2.2 figure 3.2), which APRS uses.</summary>
    public const byte NoLayer3 = 0xF0;

    /// <summary>The most digipeater addresses a frame carries (APRS: "from zero to 8").</summary>
    public const int MaxDigipeaters = 8;

    /// <summary>An unnumbered information frame, the only kind APRS sends.</summary>
    public bool IsUi => (Control & 0xEF) == UiControl;

    /// <summary>
    /// A UI frame for APRS: control 0x03, PID 0xF0, the destination's C bit set and the
    /// source's clear, as APRS asks of UI frames (receivers must ignore both).
    /// </summary>
    public static Ax25Frame Ui(string source, string destination, IEnumerable<string> path, string info) =>
        new(Ax25Address.Parse(destination) with { HighBit = true }, Ax25Address.Parse(source) with { HighBit = false }, [.. path.Select(Ax25Address.Parse)],
            UiControl, NoLayer3, Encoding.Latin1.GetBytes(info));

    /// <summary>Parses a frame in the monitor ("TNC-2") form, e.g. <c>N0CALL-9&gt;APRS,WIDE1-1:!4903.50N/07201.75W-</c>.</summary>
    /// <param name="lenient">Accept names that are not AX.25 addresses (third-party headers); such a frame cannot be sent.</param>
    public static Ax25Frame ParseMonitor(string text, bool lenient = false)
    {
        var colon = text.IndexOf(':');
        var gt = text.IndexOf('>');
        if (colon < 0 || gt < 0 || gt > colon)
        {
            throw new FormatException("Not a monitor-format packet.");
        }

        var calls = text[(gt + 1)..colon].Split(',');
        if (lenient)
        {
            return new Ax25Frame(Ax25Address.ParseLenient(calls[0]), Ax25Address.ParseLenient(text[..gt]),
                [.. calls.Skip(1).Select(Ax25Address.ParseLenient)], UiControl, NoLayer3, Encoding.Latin1.GetBytes(text[(colon + 1)..]));
        }

        return Ui(text[..gt], calls[0], calls.Skip(1), text[(colon + 1)..]);
    }

    /// <summary>The frame's octets, from the first address octet to the end of the information field (no FCS).</summary>
    public byte[] ToOctets()
    {
        var octets = new List<byte>(16 + (7 * Digipeaters.Count) + Info.Length);
        Destination.Write(octets, false);
        Source.Write(octets, Digipeaters.Count == 0);
        for (var i = 0; i < Digipeaters.Count; i++)
        {
            Digipeaters[i].Write(octets, i == Digipeaters.Count - 1);
        }

        octets.Add(Control);
        if (Pid is { } pid)
        {
            octets.Add(pid);
        }

        octets.AddRange(Info);
        return [.. octets];
    }

    /// <summary>
    /// Reads a frame (octets without the FCS). Fails on anything that is not a well-formed
    /// address field: callsigns of upper-case letters and digits, padded with spaces only at the
    /// end, two to ten subfields. That check also keeps noise that happens to pass the FCS out.
    /// </summary>
    public static Ax25Frame? TryParse(ReadOnlySpan<byte> octets)
    {
        var addresses = new List<Ax25Address>();
        var i = 0;
        while (true)
        {
            if (i + 7 > octets.Length || addresses.Count == 2 + MaxDigipeaters)
            {
                return null;
            }

            var address = ReadAddress(octets.Slice(i, 7));
            if (address is null)
            {
                return null;
            }

            addresses.Add(address);
            var last = (octets[i + 6] & 1) != 0;
            i += 7;
            if (last)
            {
                break;
            }
        }

        if (addresses.Count < 2 || i >= octets.Length)
        {
            return null;
        }

        var control = octets[i++];
        byte? pid = null;

        // I frames (bit 0 clear) and UI frames carry a PID (AX.25 2.2 §3.4).
        if ((control & 1) == 0 || (control & 0xEF) == UiControl)
        {
            if (i >= octets.Length)
            {
                return null;
            }

            pid = octets[i++];
        }

        return new Ax25Frame(addresses[0], addresses[1], addresses.Skip(2).ToArray(), control, pid, octets[i..].ToArray());
    }

    private static Ax25Address? ReadAddress(ReadOnlySpan<byte> a)
    {
        Span<char> call = stackalloc char[6];
        var length = 0;
        var padded = false;
        for (var k = 0; k < 6; k++)
        {
            if ((a[k] & 1) != 0)
            {
                return null; // the extension bit is only ever set in an SSID octet
            }

            var c = (char)(a[k] >> 1);
            if (c == ' ')
            {
                padded = true;
                continue;
            }

            if (padded || !(c is >= 'A' and <= 'Z' or >= '0' and <= '9'))
            {
                return null;
            }

            call[length++] = c;
        }

        return length == 0 ? null : new Ax25Address(new string(call[..length]), (a[6] >> 1) & 0x0F, (a[6] & 0x80) != 0);
    }

    /// <summary>
    /// The monitor ("TNC-2") form: <c>SOURCE&gt;DEST,DIGI1*,DIGI2:info</c>, with '*' after the
    /// last digipeater that has repeated the frame and unprintable bytes shown as &lt;0xNN&gt;.
    /// </summary>
    public string ToMonitorString()
    {
        var sb = new StringBuilder();
        sb.Append(Source).Append('>').Append(Destination);
        var lastRepeated = -1;
        for (var i = 0; i < Digipeaters.Count; i++)
        {
            if (Digipeaters[i].HighBit)
            {
                lastRepeated = i;
            }
        }

        for (var i = 0; i < Digipeaters.Count; i++)
        {
            sb.Append(',').Append(Digipeaters[i]);
            if (i == lastRepeated)
            {
                sb.Append('*');
            }
        }

        sb.Append(':').Append(Printable(Info));
        return sb.ToString();
    }

    /// <summary>Text with control and non-ASCII bytes shown as &lt;0xNN&gt;.</summary>
    public static string Printable(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b is >= 0x20 and < 0x7F)
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append($"<0x{b:x2}>");
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// The AX.25 frame-check sequence: the HDLC FCS of ISO 3309 (AX.25 2.2 §3.7), known in the CRC
/// catalogue (reveng) as CRC-16/IBM-SDLC (alias X-25): poly 0x1021 reflected, init 0xFFFF,
/// final XOR 0xFFFF, check value 0x906E for "123456789". Sent low octet first.
/// </summary>
public static class Ax25Fcs
{
    private static readonly ushort[] Table = BuildTable();

    public static ushort Compute(ReadOnlySpan<byte> octets)
    {
        var crc = (ushort)0xFFFF;
        foreach (var b in octets)
        {
            crc = (ushort)((crc >> 8) ^ Table[(crc ^ b) & 0xFF]);
        }

        return (ushort)(crc ^ 0xFFFF);
    }

    /// <summary>True when the last two octets are the FCS of the ones before them.</summary>
    public static bool Check(ReadOnlySpan<byte> frameWithFcs) =>
        frameWithFcs.Length >= 3 &&
        Compute(frameWithFcs[..^2]) == (ushort)(frameWithFcs[^2] | (frameWithFcs[^1] << 8));

    /// <summary>The octets followed by their FCS, low octet first.</summary>
    public static byte[] Append(ReadOnlySpan<byte> octets)
    {
        var fcs = Compute(octets);
        var result = new byte[octets.Length + 2];
        octets.CopyTo(result);
        result[^2] = (byte)fcs;
        result[^1] = (byte)(fcs >> 8);
        return result;
    }

    private static ushort[] BuildTable()
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (ushort)i;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0x8408) : (ushort)(crc >> 1);
            }

            table[i] = crc;
        }

        return table;
    }
}
