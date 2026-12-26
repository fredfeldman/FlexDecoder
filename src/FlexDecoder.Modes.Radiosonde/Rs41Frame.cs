using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Radiosonde;

/// <summary>One block of an RS41 frame whose checksum passed: its type and data.</summary>
public sealed record Rs41Block(byte Type, byte[] Data);

/// <summary>
/// The Vaisala RS41 radiosonde's frame, from the published descriptions of it (Vaisala has not
/// published one): 8 header bytes, 48 of Reed-Solomon parity, a type byte, then blocks of type,
/// length, data and CRC-16. 320 bytes, or 518 when an extra instrument is attached. Everything is
/// XORed with a fixed 64-byte sequence and sent least significant bit first.
/// </summary>
public static class Rs41Frame
{
    public const int Length = 320;
    public const int ExtendedLength = 518;
    public const int BitRate = 4800;

    /// <summary>The header as sent, i.e. with the whitening on it.</summary>
    public static ReadOnlySpan<byte> Header => [0x10, 0xB6, 0xCA, 0x11, 0x22, 0x96, 0x12, 0xF8];

    /// <summary>Where the parity of the first codeword starts; that of the second follows it.</summary>
    private const int ParityStart = 8;

    /// <summary>Offset of the type byte, the first of the two interleaved messages.</summary>
    private const int TypeOffset = 56;

    private const int Parity = 24;

    private static readonly byte[] Mask = Convert.FromHexString(
        "96833E51B14908983205590EF944C6262160C2EA795D6DA15469470CDCE85CF1" +
        "F776827F0799A22C937C3063F5102E61D0BCB4B606AAF423786E3BAEBF7B4CC1");

    private static readonly ReedSolomonCode Code = new(0x11D, 0, Parity);

    /// <summary>Puts the whitening on, or takes it off.</summary>
    public static void Whiten(Span<byte> frame)
    {
        for (var i = 0; i < frame.Length; i++)
        {
            frame[i] ^= Mask[i % Mask.Length];
        }
    }

    /// <summary>Whether a frame (whitening off) says it is an extended one: 0xF0, not 0x0F, by majority of its bits.</summary>
    public static bool IsExtended(ReadOnlySpan<byte> frame)
    {
        var type = (uint)frame[TypeOffset];
        return System.Numerics.BitOperations.PopCount(type & 0xF0) > System.Numerics.BitOperations.PopCount(type & 0x0F);
    }

    /// <summary>CRC-16/CCITT-FALSE, sent low byte first.</summary>
    public static ushort Crc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var i = 0; i < 8; i++)
            {
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
            }
        }

        return crc;
    }

    /// <summary>
    /// Corrects a frame (whitening off) in place and returns its blocks, or null when the frame
    /// cannot be corrected to one whose every checksum passes.
    /// </summary>
    /// <param name="confidence">How certain each byte is; the least certain are tried as erasures.</param>
    /// <param name="corrected">Bytes changed.</param>
    public static IReadOnlyList<Rs41Block>? Decode(Span<byte> frame, ReadOnlySpan<float> confidence, out int corrected)
    {
        corrected = 0;
        var received = frame.ToArray();

        // Each codeword on its own, giving up none of its bytes, then more and more of the least
        // certain ones. The fewer checks are left, the easier a wrong correction: the checksums decide.
        ReadOnlySpan<int> levels = confidence.IsEmpty ? [0] : [0, 4, 8, 12, 16, 20];
        var tries = new List<(byte[] Frame, int Changed, int Level)>[2];
        for (var c = 0; c < 2; c++)
        {
            tries[c] = [];
            for (var l = 0; l < levels.Length; l++)
            {
                var copy = received.ToArray();
                if (Correct(copy, confidence, c, levels[l]) is var n and >= 0)
                {
                    tries[c].Add((copy, n, l));
                }
            }
        }

        foreach (var (a, b) in tries[0].SelectMany(_ => tries[1], (a, b) => (a, b)).OrderBy(x => x.a.Level + x.b.Level))
        {
            // The codewords share no bytes: take each one's from its own copy.
            for (var i = 0; i < frame.Length; i++)
            {
                var second = i < TypeOffset ? i >= ParityStart + Parity : (i - TypeOffset) % 2 == 1;
                frame[i] = second ? b.Frame[i] : a.Frame[i];
            }

            if (Blocks(frame) is { } blocks)
            {
                corrected = a.Changed + b.Changed;
                return blocks;
            }
        }

        received.CopyTo(frame);
        return null;
    }

    /// <summary>
    /// Corrects one codeword. Its bytes are stored lowest degree first: 24 of parity, then every
    /// second byte from the type byte on; what a short frame lacks counts as zeros.
    /// </summary>
    private static int Correct(Span<byte> frame, ReadOnlySpan<float> confidence, int which, int erasures)
    {
        Span<byte> word = stackalloc byte[ReedSolomonCode.N];
        var used = Parity + ((frame.Length - TypeOffset) / 2);
        int Place(int i) => i < Parity ? ParityStart + (which * Parity) + i : TypeOffset + which + (2 * (i - Parity));

        word.Clear();
        for (var i = 0; i < used; i++)
        {
            word[^(i + 1)] = frame[Place(i)];
        }

        int[] weakest = [];
        if (erasures > 0)
        {
            var c = new float[used];
            for (var i = 0; i < used; i++)
            {
                c[i] = confidence[Place(i)];
            }

            weakest = [.. Enumerable.Range(0, used).OrderBy(i => c[i]).Take(erasures).Select(i => ReedSolomonCode.N - 1 - i)];
        }

        if (Code.Decode(word, weakest) < 0 || word[..(ReedSolomonCode.N - used)].ContainsAnyExcept((byte)0))
        {
            return -1;
        }

        var changed = 0;
        for (var i = 0; i < used; i++)
        {
            var p = Place(i);
            if (frame[p] != word[^(i + 1)])
            {
                frame[p] = word[^(i + 1)];
                changed++;
            }
        }

        return changed;
    }

    /// <summary>The blocks of a frame, or null unless they fill it and all their checksums pass.</summary>
    internal static IReadOnlyList<Rs41Block>? Blocks(ReadOnlySpan<byte> frame)
    {
        var blocks = new List<Rs41Block>();
        var p = TypeOffset + 1;
        while (p < frame.Length)
        {
            if (p + 4 > frame.Length || p + 4 + frame[p + 1] > frame.Length)
            {
                return null;
            }

            var data = frame.Slice(p + 2, frame[p + 1]);
            var end = p + 2 + data.Length;
            if (Crc(data) != (frame[end] | (frame[end + 1] << 8)))
            {
                return null;
            }

            blocks.Add(new Rs41Block(frame[p], data.ToArray()));
            p = end + 2;
        }

        return blocks;
    }

    /// <summary>Builds a frame as it is sent, for tests and generated signals. Zeros fill it up.</summary>
    public static byte[] Encode(IEnumerable<Rs41Block> blocks, bool extended = false)
    {
        var frame = new byte[extended ? ExtendedLength : Length];
        Header.CopyTo(frame);
        Whiten(frame.AsSpan(0, Header.Length));
        frame[TypeOffset] = (byte)(extended ? 0xF0 : 0x0F);
        var p = TypeOffset + 1;
        void Put(byte type, ReadOnlySpan<byte> data)
        {
            frame[p] = type;
            frame[p + 1] = (byte)data.Length;
            data.CopyTo(frame.AsSpan(p + 2));
            var crc = Crc(data);
            p += 2 + data.Length;
            frame[p++] = (byte)crc;
            frame[p++] = (byte)(crc >> 8);
        }

        foreach (var b in blocks)
        {
            Put(b.Type, b.Data);
        }

        while (frame.Length - p >= 4)
        {
            // A block's length is one byte: long gaps take more than one, and leave none under 4 bytes.
            var size = frame.Length - p - 4;
            Put(0x76, new byte[size > 255 ? 200 : size]);
        }

        for (var which = 0; which < 2; which++)
        {
            var data = new byte[ReedSolomonCode.N - Parity];
            for (var i = 0; TypeOffset + which + (2 * i) < frame.Length; i++)
            {
                data[^(i + 1)] = frame[TypeOffset + which + (2 * i)];
            }

            var parity = Code.Encode(data);
            for (var i = 0; i < Parity; i++)
            {
                frame[ParityStart + (which * Parity) + i] = parity[^(i + 1)];
            }
        }

        Whiten(frame);
        return frame;
    }
}
