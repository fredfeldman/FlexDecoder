using System.Text;

namespace FlexDecoder.Modes.DStar;

/// <summary>
/// D-STAR DV (digital voice) as the JARL "D-STAR System" specification defines it: 4800 bit/s
/// GMSK, a bit sync of alternating bits, the 15-bit frame sync, the 41-byte radio header
/// (convolutionally coded, interleaved and scrambled to 660 bits), then 20 ms frames of 72 AMBE
/// voice bits and 24 data bits, a sync data frame every 21 frames, and a 48-bit end pattern.
/// Bytes go least significant bit first.
/// </summary>
public static class DStar
{
    public const int BitRate = 4800;

    /// <summary>GMSK with modulation index ½: the frequency swings ±1200 Hz.</summary>
    public const double DeviationHz = BitRate / 4.0;

    /// <summary>Gaussian filter bandwidth × bit time.</summary>
    public const double Bt = 0.5;

    public const int HeaderBytes = 41;
    public const int HeaderBits = 660;
    public const int VoiceBits = 72;
    public const int DataBits = 24;
    public const int FrameBits = VoiceBits + DataBits;

    /// <summary>Every 21st data frame, starting with the first, carries the data sync.</summary>
    public const int SuperFrame = 21;

    /// <summary>The frame sync before the radio header, sent left to right.</summary>
    public static readonly bool[] FrameSync = Bits("111011001010000");

    /// <summary>The data frame that keeps receivers in step: 10 alternating bits and "1101000" twice.</summary>
    public static readonly bool[] DataSync = Bits("101010101011010001101000");

    /// <summary>The end of a transmission: 32 bits of bit sync, "000100110101111" and a 0.</summary>
    public static readonly bool[] EndPattern = Bits("10101010101010101010101010101010" + "000100110101111" + "0");

    /// <summary>A string of '0' and '1' as bits.</summary>
    public static bool[] Bits(string text) => [.. text.Select(c => c == '1')];

    /// <summary>The scrambler's sequence, S(x) = x⁷ + x⁴ + 1 from all ones, for <paramref name="count"/> bits.</summary>
    public static bool[] Scrambler(int count)
    {
        var s = 0x7F;
        var bits = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var fb = ((s >> 3) ^ (s >> 6)) & 1;
            bits[i] = fb != 0;
            s = ((s << 1) | fb) & 0x7F;
        }

        return bits;
    }

    /// <summary>The slow-data scrambling of one data frame: the scrambler's first 24 bits, 0x70 0x4F 0x93.</summary>
    public static readonly byte[] DataScramble = [0x70, 0x4F, 0x93];

    private static readonly bool[] HeaderScramble = Scrambler(HeaderBits);

    /// <summary>
    /// CRC-CCITT, G(x) = x¹⁶ + x¹² + x⁵ + 1, least significant bit first (0x8408), from 0xFFFF and
    /// inverted at the end; sent low byte first. The specification gives the polynomial and bit order;
    /// the start value and final inversion are those D-STAR equipment is known to use (assumed).
    /// </summary>
    public static ushort Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
        }

        return (ushort)(~crc & 0xFFFF);
    }

    /// <summary>Whether a 41-byte header's last two bytes are its CRC.</summary>
    public static bool HeaderCrcOk(ReadOnlySpan<byte> header)
    {
        var crc = Crc(header[..39]);
        return header[39] == (byte)crc && header[40] == (byte)(crc >> 8);
    }

    /// <summary>Bytes as bits, each byte least significant bit first.</summary>
    public static bool[] ToBits(ReadOnlySpan<byte> bytes)
    {
        var bits = new bool[bytes.Length * 8];
        for (var i = 0; i < bits.Length; i++)
        {
            bits[i] = ((bytes[i / 8] >> (i % 8)) & 1) != 0;
        }

        return bits;
    }

    /// <summary>Bits (each byte least significant bit first) as bytes.</summary>
    public static byte[] ToBytes(ReadOnlySpan<bool> bits)
    {
        var bytes = new byte[bits.Length / 8];
        for (var i = 0; i < bytes.Length * 8; i++)
        {
            if (bits[i])
            {
                bytes[i / 8] |= (byte)(1 << (i % 8));
            }
        }

        return bytes;
    }

    /// <summary>
    /// The interleaver (Appendix, "interleave structure MATRIX"): the 660 coded bits fill columns
    /// of 24 from the top; rows are sent from the top, left to right. Rows 0–11 hold 28 bits and
    /// rows 12–23 hold 27. Entry k is the coded bit sent k-th.
    /// </summary>
    public static readonly int[] Interleave = BuildInterleave();

    private static int[] BuildInterleave()
    {
        var order = new List<int>(HeaderBits);
        for (var row = 0; row < 24; row++)
        {
            for (var col = 0; col < 28; col++)
            {
                var index = (24 * col) + row;
                if (index < HeaderBits)
                {
                    order.Add(index);
                }
            }
        }

        return [.. order];
    }

    /// <summary>The 660 bits sent for a 41-byte header: rate ½ convolutional code (K = 3, G1 = 1 + D + D², G2 = 1 + D²; two zero tail bits), interleaved, scrambled.</summary>
    public static bool[] EncodeHeader(ReadOnlySpan<byte> header)
    {
        var input = ToBits(header);
        var coded = new bool[HeaderBits];
        bool x1 = false, x2 = false;
        for (var i = 0; i < (HeaderBytes * 8) + 2; i++)
        {
            var u = i < input.Length && input[i];
            coded[2 * i] = u ^ x1 ^ x2;
            coded[(2 * i) + 1] = u ^ x2;
            x2 = x1;
            x1 = u;
        }

        var sent = new bool[HeaderBits];
        for (var k = 0; k < HeaderBits; k++)
        {
            sent[k] = coded[Interleave[k]] ^ HeaderScramble[k];
        }

        return sent;
    }

    /// <summary>
    /// Decodes 660 received soft values (positive for 1) to the 41 header bytes: descrambled,
    /// de-interleaved and Viterbi-decoded. <paramref name="corrected"/> counts the coded bits whose
    /// hard decision disagreed with the decoded path.
    /// </summary>
    public static byte[] DecodeHeader(ReadOnlySpan<float> soft, out int corrected)
    {
        var coded = new float[HeaderBits];
        for (var k = 0; k < HeaderBits; k++)
        {
            coded[Interleave[k]] = HeaderScramble[k] ? -soft[k] : soft[k];
        }

        const int steps = (HeaderBytes * 8) + 2;
        var metric = new double[4] { 0, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        var from = new byte[steps, 4];
        var next = new double[4];
        for (var t = 0; t < steps; t++)
        {
            Array.Fill(next, double.NegativeInfinity);
            var r1 = coded[2 * t];
            var r2 = coded[(2 * t) + 1];
            for (var s = 0; s < 4; s++)
            {
                if (double.IsNegativeInfinity(metric[s]))
                {
                    continue;
                }

                // State bit 0 is the last input (X1), bit 1 the one before (X2).
                var x1 = s & 1;
                var x2 = (s >> 1) & 1;
                for (var u = 0; u < 2; u++)
                {
                    if (t >= HeaderBytes * 8 && u == 1)
                    {
                        continue;
                    }

                    var g1 = u ^ x1 ^ x2;
                    var g2 = u ^ x2;
                    var m = metric[s] + (g1 == 1 ? r1 : -r1) + (g2 == 1 ? r2 : -r2);
                    var ns = u | (x1 << 1);
                    if (m > next[ns])
                    {
                        next[ns] = m;
                        from[t, ns] = (byte)s;
                    }
                }
            }

            (metric, next) = (next, metric);
        }

        var bits = new bool[steps];
        var state = 0;
        for (var t = steps - 1; t >= 0; t--)
        {
            bits[t] = (state & 1) != 0;
            state = from[t, state];
        }

        // Count the coded bits the decoded path disagrees with.
        corrected = 0;
        bool p1 = false, p2 = false;
        for (var t = 0; t < steps; t++)
        {
            var u = bits[t];
            if ((u ^ p1 ^ p2) != coded[2 * t] > 0)
            {
                corrected++;
            }

            if ((u ^ p2) != coded[(2 * t) + 1] > 0)
            {
                corrected++;
            }

            p2 = p1;
            p1 = u;
        }

        return ToBytes(bits.AsSpan(0, HeaderBytes * 8));
    }
}

/// <summary>The radio header: flags, the four callsign fields and the suffix.</summary>
/// <param name="Flag1">Bit 7 data, 6 via a repeater, 5 interruption, 4 control, 3 urgent; bits 2–0 a function.</param>
/// <param name="Rpt2">Destination repeater callsign (8 characters).</param>
/// <param name="Rpt1">Departure repeater callsign.</param>
/// <param name="Your">Companion (called) station, e.g. "CQCQCQ".</param>
/// <param name="My">Own callsign.</param>
/// <param name="Suffix">Own callsign 2: shown after a slash (4 characters).</param>
public sealed record DStarHeader(byte Flag1, byte Flag2, byte Flag3, string Rpt2, string Rpt1, string Your, string My, string Suffix)
{
    public bool IsData => (Flag1 & 0x80) != 0;

    public bool ViaRepeater => (Flag1 & 0x40) != 0;

    public bool Interrupted => (Flag1 & 0x20) != 0;

    public bool Control => (Flag1 & 0x10) != 0;

    public bool Urgent => (Flag1 & 0x08) != 0;

    /// <summary>Bits 2–0 of flag 1 in words; null for 000 (no information).</summary>
    public string? Function => (Flag1 & 7) switch
    {
        7 => "repeater control",
        6 => "auto reply",
        5 => "unused function 101",
        4 => "resend request",
        3 => "ACK",
        2 => "no reply available",
        1 => "relay unavailable",
        _ => null,
    };

    /// <summary>Through a gateway: the destination repeater ends in "G".</summary>
    public bool ViaGateway => ViaRepeater && Rpt2.TrimEnd().EndsWith('G') && Rpt2.TrimEnd().Length == 8;

    /// <summary>The callsign as shown, e.g. "N0CALL /ID51".</summary>
    public string From => string.IsNullOrWhiteSpace(Suffix) ? My.Trim() : $"{My.Trim()} /{Suffix.Trim()}";

    public byte[] ToBytes()
    {
        var bytes = new byte[DStar.HeaderBytes];
        bytes[0] = Flag1;
        bytes[1] = Flag2;
        bytes[2] = Flag3;
        Encoding.ASCII.GetBytes(Field(Rpt2, 8)).CopyTo(bytes, 3);
        Encoding.ASCII.GetBytes(Field(Rpt1, 8)).CopyTo(bytes, 11);
        Encoding.ASCII.GetBytes(Field(Your, 8)).CopyTo(bytes, 19);
        Encoding.ASCII.GetBytes(Field(My, 8)).CopyTo(bytes, 27);
        Encoding.ASCII.GetBytes(Field(Suffix, 4)).CopyTo(bytes, 35);
        var crc = DStar.Crc(bytes.AsSpan(0, 39));
        bytes[39] = (byte)crc;
        bytes[40] = (byte)(crc >> 8);
        return bytes;
    }

    private static string Field(string text, int length) => text.Length >= length ? text[..length] : text.PadRight(length);

    /// <summary>Reads a header whose CRC checks; null otherwise.</summary>
    public static DStarHeader? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < DStar.HeaderBytes || !DStar.HeaderCrcOk(bytes[..DStar.HeaderBytes]))
        {
            return null;
        }

        return new DStarHeader(bytes[0], bytes[1], bytes[2], Text(bytes[3..11]), Text(bytes[11..19]), Text(bytes[19..27]), Text(bytes[27..35]), Text(bytes[35..39]));
    }

    internal static string Text(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '?');
        }

        return sb.ToString();
    }
}
