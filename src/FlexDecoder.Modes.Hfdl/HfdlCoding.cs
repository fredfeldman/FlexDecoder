namespace FlexDecoder.Modes.Hfdl;

/// <summary>Interleaver, octet bit order and CRC of HFDL.</summary>
internal static class HfdlCoding
{
    /// <summary>
    /// Interleaver position of transmitted chip <paramref name="k"/> (Appendix C §2.2.2.1.5):
    /// chips are written column by column with the row stepping +9, and read with the row
    /// stepping +1 and the column stepping back 17 (23 for the long interleaver).
    /// Returns the chip's index in encoder order.
    /// </summary>
    public static int EncoderIndexOf(int k, HfdlMode mode)
    {
        var n = mode.InterleaverColumns;
        var row = k % HfdlPhy.InterleaverRows;
        var col = (int)((((long)(k / HfdlPhy.InterleaverRows) - ((long)mode.InterleaverColumnStep * k)) % n + n) % n);
        // Written at row 9·(w mod 40) mod 40, column w / 40; 9 is its own inverse mod 40.
        return (HfdlPhy.InterleaverRows * col) + ((9 * row) % HfdlPhy.InterleaverRows);
    }

    public static float[] Deinterleave(ReadOnlySpan<float> received, HfdlMode mode)
    {
        var output = new float[mode.Chips];
        for (var k = 0; k < mode.Chips; k++)
        {
            output[EncoderIndexOf(k, mode)] = received[k];
        }

        return output;
    }

    public static byte[] Interleave(ReadOnlySpan<byte> chips, HfdlMode mode)
    {
        var output = new byte[mode.Chips];
        for (var k = 0; k < mode.Chips; k++)
        {
            output[k] = chips[EncoderIndexOf(k, mode)];
        }

        return output;
    }

    /// <summary>Octets from bits, least significant bit first (as sent).</summary>
    public static byte[] ToOctets(ReadOnlySpan<byte> bits)
    {
        var octets = new byte[bits.Length / 8];
        for (var i = 0; i < octets.Length; i++)
        {
            var v = 0;
            for (var j = 0; j < 8; j++)
            {
                v |= bits[(8 * i) + j] << j;
            }

            octets[i] = (byte)v;
        }

        return octets;
    }

    public static byte[] ToBits(ReadOnlySpan<byte> octets)
    {
        var bits = new byte[octets.Length * 8];
        for (var i = 0; i < octets.Length; i++)
        {
            for (var j = 0; j < 8; j++)
            {
                bits[(8 * i) + j] = (byte)((octets[i] >> j) & 1);
            }
        }

        return bits;
    }

    /// <summary>CRC-16 x^16+x^12+x^5+1, preset and inverted (CRC-16/X-25); sent low octet first.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data)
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

        return (ushort)(crc ^ 0xFFFF);
    }

    /// <summary>True if <paramref name="data"/>[..length] is followed by its CRC.</summary>
    public static bool CrcMatches(ReadOnlySpan<byte> data, int length) =>
        length >= 1 && length + 2 <= data.Length && Crc16(data[..length]) == (data[length] | (data[length + 1] << 8));
}
