using System.Globalization;
using System.Text;

namespace FlexDecoder.Modes.Ais;

/// <summary>Reads fields from an AIS message, bits numbered from 0 at the most significant bit of the first octet.</summary>
public readonly struct AisBitReader(byte[] message, int bitLength)
{
    public int Length => bitLength;

    public bool Has(int start, int width) => start + width <= bitLength;

    public uint U(int start, int width)
    {
        uint v = 0;
        for (var i = 0; i < width; i++)
        {
            var b = start + i;
            var bit = b < bitLength && ((message[b >> 3] >> (7 - (b & 7))) & 1) != 0;
            v = (v << 1) | (bit ? 1u : 0u);
        }

        return v;
    }

    public int S(int start, int width)
    {
        var v = U(start, width);
        return (v & (1u << (width - 1))) != 0 ? (int)(v | (uint.MaxValue << width)) : (int)v;
    }

    public bool B(int start) => U(start, 1) != 0;

    /// <summary>Six-bit text (ITU-R M.1371 table 47), trailing "@" padding and spaces removed.</summary>
    public string Text(int start, int chars)
    {
        var sb = new StringBuilder(chars);
        for (var i = 0; i < chars && start + (6 * i) + 6 <= bitLength; i++)
        {
            sb.Append(AisText.Char(U(start + (6 * i), 6)));
        }

        var s = sb.ToString();
        var at = s.IndexOf('@', StringComparison.Ordinal);
        return (at >= 0 ? s[..at] : s).TrimEnd();
    }

    /// <summary>Six-bit text to the end of the message (whole characters only).</summary>
    public string TextToEnd(int start) => start >= bitLength ? "" : Text(start, (bitLength - start) / 6);
}

/// <summary>Builds AIS messages field by field (for tests, the simulator and the NMEA reader).</summary>
public sealed class AisBitWriter
{
    private readonly List<bool> _bits = [];

    public int Length => _bits.Count;

    public AisBitWriter U(long value, int width)
    {
        for (var i = width - 1; i >= 0; i--)
        {
            _bits.Add(((value >> i) & 1) != 0);
        }

        return this;
    }

    public AisBitWriter S(long value, int width) => U(value & ((1L << width) - 1), width);

    public AisBitWriter B(bool value) => U(value ? 1 : 0, 1);

    public AisBitWriter Text(string text, int chars)
    {
        var t = text.ToUpperInvariant().PadRight(chars, '@');
        for (var i = 0; i < chars; i++)
        {
            U(AisText.Code(t[i]), 6);
        }

        return this;
    }

    /// <summary>The message, zero-padded to whole octets.</summary>
    public byte[] ToBytes(bool padToOctet = true)
    {
        var n = padToOctet ? (_bits.Count + 7) / 8 * 8 : _bits.Count;
        var bytes = new byte[(n + 7) / 8];
        for (var i = 0; i < _bits.Count; i++)
        {
            if (_bits[i])
            {
                bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return bytes;
    }
}

/// <summary>The 6-bit character set of AIS text fields, and NMEA 0183 payload armouring.</summary>
public static class AisText
{
    /// <summary>Table 47: 0–31 are "@A…_", 32–63 are " !…?".</summary>
    public static char Char(uint v) => (char)(v < 32 ? v + 64 : v);

    public static uint Code(char c)
    {
        var v = (uint)c;
        return v is >= 64 and < 96 ? v - 64 : v is >= 32 and < 64 ? v : 0;
    }

    /// <summary>NMEA armouring of six bits: 0–39 → '0'…'W', 40–63 → '`'…'w'.</summary>
    public static char Armour(uint v) => (char)(v < 40 ? v + 48 : v + 56);

    public static uint Unarmour(char c)
    {
        var v = (uint)c - 48;
        return v > 40 ? v - 8 : v;
    }

    /// <summary>
    /// The message as NMEA 0183 !AIVDM sentences (IEC 61162-1), split at 60 payload characters,
    /// one per line: the form other AIS software reads.
    /// </summary>
    public static string ToNmea(byte[] message, int bitLength, string channel, int sequenceId = 0, string talker = "AIVDM")
    {
        var reader = new AisBitReader(message, bitLength);
        var chars = (bitLength + 5) / 6;
        var fill = (chars * 6) - bitLength;
        var payload = new StringBuilder(chars);
        for (var i = 0; i < chars; i++)
        {
            payload.Append(Armour(reader.U(6 * i, 6)));
        }

        var p = payload.ToString();
        var parts = Math.Max(1, (p.Length + 59) / 60);
        var lines = new List<string>(parts);
        for (var k = 0; k < parts; k++)
        {
            var chunk = p.Substring(60 * k, Math.Min(60, p.Length - (60 * k)));
            var seq = parts > 1 ? (sequenceId % 10).ToString(CultureInfo.InvariantCulture) : "";
            var f = k == parts - 1 ? fill : 0;
            var body = $"{talker},{parts},{k + 1},{seq},{channel},{chunk},{f}";
            lines.Add($"!{body}*{Checksum(body):X2}");
        }

        return string.Join("\n", lines);
    }

    /// <summary>Reads the payload of one or more !AIVDM/!AIVDO sentences (all parts of one message).</summary>
    public static (byte[] Message, int BitLength) FromNmea(params string[] sentences)
    {
        var payload = new StringBuilder();
        var fill = 0;
        foreach (var s in sentences)
        {
            var star = s.IndexOf('*', StringComparison.Ordinal);
            var fields = (star > 0 ? s[..star] : s).Split(',');
            payload.Append(fields[5]);
            fill = int.Parse(fields[6], CultureInfo.InvariantCulture);
        }

        var w = new AisBitWriter();
        foreach (var c in payload.ToString())
        {
            w.U(Unarmour(c), 6);
        }

        var bits = w.Length - fill;
        return (w.ToBytes()[..((bits + 7) / 8)], bits);
    }

    public static int Checksum(string body)
    {
        var x = 0;
        foreach (var c in body)
        {
            x ^= c;
        }

        return x;
    }
}
