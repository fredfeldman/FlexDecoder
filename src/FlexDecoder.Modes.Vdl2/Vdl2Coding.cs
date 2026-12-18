namespace FlexDecoder.Modes.Vdl2;

/// <summary>
/// The VDL Mode 2 burst above the modem: everything after the training sequence is scrambled;
/// then a 25-bit header (3 reserved zeros, the transmission length in bits, LSB first, and 5 FEC
/// bits), then the data octets (LSB first) and their Reed–Solomon parity, which carry one or more
/// HDLC-framed AVLC frames.
/// </summary>
internal static class Vdl2Coding
{
    public const int HeaderBits = 25;

    /// <summary>Data octets per RS block.</summary>
    public const int BlockData = ReedSolomon.K;

    /// <summary>Longest transmission accepted, octets (the length field allows far more than is sent).</summary>
    public const int MaxOctets = 4096;

    /// <summary>
    /// XORs the VDL2 scrambler sequence into <paramref name="bits"/> (one bit per element): a
    /// 15-bit LFSR, seed 0x6959, feedback bit 0 ⊕ bit 14. The same call unscrambles.
    /// </summary>
    public static void Scramble(Span<byte> bits)
    {
        var state = 0x6959;
        for (var i = 0; i < bits.Length; i++)
        {
            var fb = (state ^ (state >> 14)) & 1;
            state = (state >> 1) | (fb << 14);
            bits[i] ^= (byte)fb;
        }
    }

    /// <summary>Parity octets sent for a (last) block of <paramref name="octets"/> data octets.</summary>
    public static int ParityFor(int octets) => octets switch
    {
        <= 0 => 0,
        < 3 => 0,
        < 31 => 2,
        < 68 => 4,
        _ => 6,
    };

    /// <summary>Data octets in each RS block of a transmission of <paramref name="octets"/>.</summary>
    public static int[] BlockLengths(int octets)
    {
        var full = octets / BlockData;
        var last = octets % BlockData;
        var lengths = new List<int>(full + 1);
        for (var i = 0; i < full; i++)
        {
            lengths.Add(BlockData);
        }

        if (last > 0)
        {
            lengths.Add(last);
        }

        return [.. lengths];
    }

    /// <summary>Parity octets sent with each RS block.</summary>
    public static int[] ParityLengths(int octets) => [.. BlockLengths(octets).Select(ParityFor)];

    /// <summary>Data plus parity octets for a transmission of <paramref name="lengthBits"/> bits.</summary>
    public static int TotalOctets(int lengthBits)
    {
        var octets = (lengthBits + 7) / 8;
        return octets + ParityLengths(octets).Sum();
    }

    /// <summary>
    /// Parity checks of the header code, one row per FEC bit (first row = most significant
    /// syndrome bit), over the 25 header bits taken first-received-most-significant: the 3
    /// reserved bits, the 17 length bits, then the 5 FEC bits, which form the identity at the end.
    /// As used by dumpvdl2 (decode.c).
    /// </summary>
    private static readonly int[] HeaderChecks =
    [
        0b0000000011111111111110000,
        0b0011111100001111111101000,
        0b1100011100110000111100100,
        0b1101101101010011001100010,
        0b0110100111100101010100001,
    ];

    /// <summary>Longest transmission accepted from a corrected header, bits (dumpvdl2's limit).</summary>
    private const int MaxCorrectedBits = 0x1FFF;

    /// <summary>Reads the header (unscrambled bits). Null if a reserved bit is set, the length is implausible or the FEC finds more than one bit wrong.</summary>
    public static int? ReadHeader(ReadOnlySpan<byte> bits) => ReadHeader(bits, out _);

    /// <summary>
    /// Reads the header, correcting a single bit in error with its 5 FEC bits.
    /// <paramref name="correctedBit"/> is the header bit (0–24, in received order) that was
    /// flipped, or −1 if none was.
    /// </summary>
    public static int? ReadHeader(ReadOnlySpan<byte> bits, out int correctedBit)
    {
        correctedBit = -1;
        if (bits.Length < HeaderBits)
        {
            return null;
        }

        var word = HeaderWord(bits);
        var syndrome = Syndrome(word);
        if (syndrome != 0)
        {
            // A single error gives the syndrome of its column; anything else is not corrected.
            for (var k = 0; k < HeaderBits && correctedBit < 0; k++)
            {
                if (Syndrome(1 << k) == syndrome)
                {
                    word ^= 1 << k;
                    correctedBit = HeaderBits - 1 - k;
                }
            }

            if (correctedBit < 0)
            {
                return null;
            }
        }

        if ((word >> 22) != 0)
        {
            return null; // reserved bits
        }

        var length = 0;
        for (var i = 0; i < 17; i++)
        {
            length |= ((word >> (21 - i)) & 1) << i;
        }

        // An AVLC frame is at least 11 octets between its flags.
        var limit = correctedBit >= 0 ? MaxCorrectedBits : MaxOctets * 8;
        return length >= 104 && length <= limit ? length : null;
    }

    /// <summary>The 25 header bits for a transmission of <paramref name="lengthBits"/>, FEC included.</summary>
    public static byte[] WriteHeader(int lengthBits)
    {
        var h = new byte[HeaderBits];
        for (var i = 0; i < 17; i++)
        {
            h[3 + i] = (byte)((lengthBits >> i) & 1);
        }

        // The FEC bits carry the identity part of the checks: set each to its check's parity.
        var syndrome = Syndrome(HeaderWord(h));
        for (var k = 0; k < 5; k++)
        {
            h[HeaderBits - 1 - k] = (byte)((syndrome >> k) & 1);
        }

        return h;
    }

    private static int HeaderWord(ReadOnlySpan<byte> bits)
    {
        var word = 0;
        for (var i = 0; i < HeaderBits; i++)
        {
            word = (word << 1) | (bits[i] & 1);
        }

        return word;
    }

    private static int Syndrome(int word)
    {
        var syndrome = 0;
        foreach (var row in HeaderChecks)
        {
            syndrome = (syndrome << 1) | (System.Numerics.BitOperations.PopCount((uint)(word & row)) & 1);
        }

        return syndrome;
    }

    /// <summary>
    /// Splits the received octets (data then parity, as sent) into RS blocks, corrects each and
    /// returns the data octets. A block with a missing parity octet treats it as an erasure; a
    /// block that cannot be corrected is passed on as received (the AVLC CRC has the last word).
    /// </summary>
    /// <remarks>
    /// Several blocks are interleaved octet by octet (column-wise: octet 0 of each block, then
    /// octet 1 of each, the short last block dropping out when it runs out), and so is their
    /// parity after all the data. Verified on air with two-block transmissions.
    /// </remarks>
    public static byte[] Correct(ReadOnlySpan<byte> sent, int dataOctets, out int corrected, out int failedBlocks)
    {
        var lengths = BlockLengths(dataOctets);
        var parity = ParityLengths(dataOctets);
        var data = Deinterleave(sent[..dataOctets], lengths);
        var fec = Deinterleave(sent.Slice(dataOctets, parity.Sum()), parity);
        corrected = 0;
        failedBlocks = 0;
        var result = new byte[dataOctets];
        var at = 0;
        for (var b = 0; b < lengths.Length; b++)
        {
            var k = lengths[b];
            if (parity[b] > 0)
            {
                // Data first, zero-filled to 249, then the parity sent; the parity not sent is erased.
                var cw = new byte[ReedSolomon.N];
                data[b].CopyTo(cw, 0);
                fec[b].CopyTo(cw, BlockData);
                var erasures = Enumerable.Range(BlockData + parity[b], ReedSolomon.Parity - parity[b]).ToArray();
                var n = ReedSolomon.Decode(cw, erasures);
                if (n >= 0)
                {
                    corrected += n;
                    cw.AsSpan(0, k).CopyTo(result.AsSpan(at));
                    at += k;
                    continue;
                }

                failedBlocks++;
            }

            data[b].CopyTo(result, at);
            at += k;
        }

        return result;
    }

    /// <summary>Encodes data octets into the octets sent: interleaved data, then interleaved parity.</summary>
    public static byte[] Protect(ReadOnlySpan<byte> data)
    {
        var lengths = BlockLengths(data.Length);
        var parity = ParityLengths(data.Length);
        var blocks = new byte[lengths.Length][];
        var fec = new byte[lengths.Length][];
        var at = 0;
        for (var b = 0; b < lengths.Length; b++)
        {
            blocks[b] = data.Slice(at, lengths[b]).ToArray();
            at += lengths[b];
            var cw = new byte[BlockData];
            blocks[b].CopyTo(cw, 0);
            fec[b] = ReedSolomon.Encode(cw)[..parity[b]];
        }

        return [.. Interleave(blocks), .. Interleave(fec)];
    }

    private static byte[][] Deinterleave(ReadOnlySpan<byte> octets, int[] lengths)
    {
        var blocks = lengths.Select(l => new byte[l]).ToArray();
        var k = 0;
        for (var r = 0; k < octets.Length; r++)
        {
            for (var j = 0; j < blocks.Length && k < octets.Length; j++)
            {
                if (r < lengths[j])
                {
                    blocks[j][r] = octets[k++];
                }
            }
        }

        return blocks;
    }

    private static byte[] Interleave(byte[][] blocks)
    {
        var output = new List<byte>(blocks.Sum(b => b.Length));
        var rows = blocks.Length == 0 ? 0 : blocks.Max(b => b.Length);
        for (var r = 0; r < rows; r++)
        {
            foreach (var b in blocks)
            {
                if (r < b.Length)
                {
                    output.Add(b[r]);
                }
            }
        }

        return [.. output];
    }

    /// <summary>Octets to bits, least significant first.</summary>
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

    /// <summary>Bits (least significant first) to octets; a short last octet is zero-filled.</summary>
    public static byte[] ToOctets(ReadOnlySpan<byte> bits)
    {
        var octets = new byte[(bits.Length + 7) / 8];
        for (var i = 0; i < bits.Length; i++)
        {
            octets[i / 8] |= (byte)(bits[i] << (i % 8));
        }

        return octets;
    }
}

/// <summary>HDLC framing of AVLC frames: flags, zero-bit stuffing and the CRC-16 (X.25) frame check.</summary>
internal static class Hdlc
{
    /// <summary>The frames between flags, as octets including the 2-octet FCS. Frames of a wrong length are dropped.</summary>
    public static List<byte[]> Frames(ReadOnlySpan<byte> bits)
    {
        var frames = new List<byte[]>();
        var buffer = new List<byte>();
        var ones = 0;
        var raw = 0;
        var inFrame = false;
        foreach (var b in bits)
        {
            // Flags are recognised on the line bits: unstuffed data can hold 01111110 too.
            raw = ((raw << 1) | b) & 0xFF;
            if (b != 0)
            {
                ones++;
            }
            else
            {
                if (ones == 5)
                {
                    ones = 0;
                    continue; // stuffed zero
                }

                ones = 0;
            }

            buffer.Add(b);
            if (raw == 0b0111_1110 && buffer.Count >= 8)
            {
                var length = buffer.Count - 8;
                if (inFrame && length >= 88 && length % 8 == 0)
                {
                    var octets = new byte[length / 8];
                    for (var i = 0; i < length; i++)
                    {
                        octets[i / 8] |= (byte)(buffer[i] << (i % 8));
                    }

                    frames.Add(octets);
                }

                buffer.Clear();
                inFrame = true;
            }

            if (ones > 6)
            {
                buffer.Clear();
                inFrame = false;
            }
        }

        return frames;
    }

    /// <summary>One frame (octets without FCS) with its FCS appended, stuffed, between flags.</summary>
    public static List<byte> Encode(ReadOnlySpan<byte> frame)
    {
        var crc = Crc(frame);
        byte[] all = [.. frame, (byte)(crc & 0xFF), (byte)(crc >> 8)];
        byte[] flag = [0, 1, 1, 1, 1, 1, 1, 0];
        var bits = new List<byte>(flag);
        var ones = 0;
        foreach (var b in Vdl2Coding.ToBits(all))
        {
            bits.Add(b);
            ones = b != 0 ? ones + 1 : 0;
            if (ones == 5)
            {
                bits.Add(0);
                ones = 0;
            }
        }

        bits.AddRange(flag);
        return bits;
    }

    /// <summary>CRC-16/X.25: reflected 0x1021, initial 0xFFFF, final XOR 0xFFFF; sent low octet first.</summary>
    public static ushort Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF;
        foreach (var x in data)
        {
            crc ^= x;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
        }

        return (ushort)(crc ^ 0xFFFF);
    }

    /// <summary>The frame's FCS (last two octets) matches its contents.</summary>
    public static bool CheckFcs(ReadOnlySpan<byte> frame) =>
        frame.Length >= 3 && Crc(frame[..^2]) == (frame[^2] | (frame[^1] << 8));
}
