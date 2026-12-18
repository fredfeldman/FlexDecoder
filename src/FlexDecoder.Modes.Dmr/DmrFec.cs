using System.Numerics;

namespace FlexDecoder.Modes.Dmr;

/// <summary>
/// A short systematic binary block code given by its generator matrix (ETSI TS 102 361-1
/// annex B.3): the first k bits of a codeword are the data, the last n−k the parity. Codewords
/// are held in the low n bits of an int, first bit transmitted most significant.
/// </summary>
internal sealed class BlockCode
{
    private readonly int[] _parityOfRow;
    private readonly Dictionary<int, int> _errorOfSyndrome = [];
    private readonly int[]? _codewords;

    /// <param name="rows">The k rows of the generator matrix, each n characters of 0 and 1.</param>
    /// <param name="nearest">Decode by nearest codeword up to this many errors (Golay, QR); 0 means one error by syndrome (Hamming).</param>
    public BlockCode(string[] rows, int nearest = 0)
    {
        K = rows.Length;
        N = rows[0].Length;
        _parityOfRow = new int[K];
        for (var r = 0; r < K; r++)
        {
            for (var c = K; c < N; c++)
            {
                if (rows[r][c] == '1')
                {
                    _parityOfRow[r] |= 1 << (N - 1 - c);
                }
            }
        }

        Nearest = nearest;
        if (nearest > 0)
        {
            _codewords = new int[1 << K];
            for (var d = 0; d < _codewords.Length; d++)
            {
                _codewords[d] = Encode(d);
            }
        }
        else
        {
            // A single error in data bit r leaves that row's parity as the syndrome; in parity bit j, bit j.
            for (var r = 0; r < K; r++)
            {
                _errorOfSyndrome.TryAdd(_parityOfRow[r], 1 << (N - 1 - r));
            }

            for (var j = 0; j < N - K; j++)
            {
                _errorOfSyndrome.TryAdd(1 << j, 1 << j);
            }
        }
    }

    public int N { get; }

    public int K { get; }

    public int Nearest { get; }

    /// <summary>Parity bits for <paramref name="data"/> (k bits, first data bit most significant).</summary>
    public int Parity(int data)
    {
        var p = 0;
        for (var r = 0; r < K; r++)
        {
            if (((data >> (K - 1 - r)) & 1) != 0)
            {
                p ^= _parityOfRow[r];
            }
        }

        return p;
    }

    public int Encode(int data) => (data << (N - K)) | Parity(data);

    public int Syndrome(int word) => Parity(word >> (N - K)) ^ (word & ((1 << (N - K)) - 1));

    /// <summary>Corrects <paramref name="word"/> in place; false when it cannot be corrected (errors then left as received).</summary>
    public bool TryCorrect(ref int word, out int errors)
    {
        errors = 0;
        if (_codewords is not null)
        {
            var best = -1;
            var bestDistance = int.MaxValue;
            foreach (var c in _codewords)
            {
                var d = BitOperations.PopCount((uint)(c ^ word));
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = c;
                }
            }

            if (bestDistance > Nearest)
            {
                return false;
            }

            errors = bestDistance;
            word = best;
            return true;
        }

        var s = Syndrome(word);
        if (s == 0)
        {
            return true;
        }

        if (!_errorOfSyndrome.TryGetValue(s, out var e))
        {
            return false;
        }

        word ^= e;
        errors = 1;
        return true;
    }
}

/// <summary>The FEC codes and checks of ETSI TS 102 361-1 annex B.</summary>
public static class DmrFec
{
    /// <summary>Golay (20,8) for the slot type (table B.11); up to three errors corrected.</summary>
    internal static readonly BlockCode Golay2008 = new(
    [
        "10000000001111011010", "01000000110110011001", "00100000011011001101", "00010000001101100111",
        "00001000110111000110", "00000100101010010111", "00000010100100111110", "00000001100011101011",
    ], nearest: 3);

    /// <summary>Quadratic residue (16,7,6) for the EMB field (table B.12); up to two errors corrected.</summary>
    internal static readonly BlockCode Qr1676 = new(
    [
        "1000000001001111", "0100000100011110", "0010000110110111", "0001000111100010",
        "0000100111001001", "0000010011100101", "0000001001110011",
    ], nearest: 2);

    /// <summary>Hamming (17,12,3) for short LC rows in the CACH (table B.13).</summary>
    internal static readonly BlockCode Hamming17123 = new(
    [
        "10000000000011011", "01000000000011111", "00100000000011101", "00010000000011100",
        "00001000000001110", "00000100000000111", "00000010000010001", "00000001000011010",
        "00000000100001101", "00000000010010100", "00000000001001010", "00000000000100101",
    ]);

    /// <summary>Hamming (13,9,3) for BPTC(196,96) columns (table B.14).</summary>
    internal static readonly BlockCode Hamming1393 = new(
    [
        "1000000001111", "0100000001110", "0010000000111", "0001000001010", "0000100000101",
        "0000010001011", "0000001001100", "0000000100110", "0000000010011",
    ]);

    /// <summary>Hamming (15,11,3) for BPTC(196,96) rows (table B.15).</summary>
    internal static readonly BlockCode Hamming15113 = new(
    [
        "100000000001001", "010000000001101", "001000000001111", "000100000001110", "000010000000111",
        "000001000001010", "000000100000101", "000000010001011", "000000001001100", "000000000100110",
        "000000000010011",
    ]);

    /// <summary>Hamming (16,11,4) for embedded LC rows (table B.16): one error corrected, two detected.</summary>
    internal static readonly BlockCode Hamming16114 = new(
    [
        "1000000000010011", "0100000000011010", "0010000000011111", "0001000000011100", "0000100000001110",
        "0000010000010101", "0000001000001011", "0000000100010110", "0000000010011001", "0000000001001101",
        "0000000000100111",
    ]);

    /// <summary>Hamming (7,4,3) for the CACH TACT bits (table B.17).</summary>
    internal static readonly BlockCode Hamming743 = new(["1000101", "0100111", "0010110", "0001011"], nearest: 1);

    // ---- BPTC (196,96), clause B.1.1 ----

    /// <summary>
    /// Decodes the 196 transmitted info bits of a general data burst (first transmitted first) into
    /// 96 bits I(95)..I(0). Rows (Hamming 15,11) and columns (Hamming 13,9) are corrected in turn.
    /// </summary>
    /// <returns>True when every row and column checks after correction.</returns>
    public static bool DecodeBptc19696(ReadOnlySpan<byte> rx, Span<byte> info, out int corrected)
    {
        Span<byte> m = stackalloc byte[196];
        for (var i = 0; i < 196; i++)
        {
            m[i] = rx[i * 181 % 196];
        }

        corrected = 0;
        var clean = false;
        for (var pass = 0; pass < 4 && !clean; pass++)
        {
            clean = true;
            for (var c = 0; c < 15; c++)
            {
                var w = 0;
                for (var r = 0; r < 13; r++)
                {
                    w = (w << 1) | m[1 + (r * 15) + c];
                }

                var before = w;
                if (!Hamming1393.TryCorrect(ref w, out var e))
                {
                    clean = false;
                    continue;
                }

                if (e > 0)
                {
                    corrected += e;
                    clean = false;
                    for (var r = 0; r < 13; r++)
                    {
                        m[1 + (r * 15) + c] = (byte)((w >> (12 - r)) & 1);
                    }
                }

                _ = before;
            }

            for (var r = 0; r < 9; r++)
            {
                var w = 0;
                for (var c = 0; c < 15; c++)
                {
                    w = (w << 1) | m[1 + (r * 15) + c];
                }

                if (!Hamming15113.TryCorrect(ref w, out var e))
                {
                    clean = false;
                    continue;
                }

                if (e > 0)
                {
                    corrected += e;
                    clean = false;
                    for (var c = 0; c < 15; c++)
                    {
                        m[1 + (r * 15) + c] = (byte)((w >> (14 - c)) & 1);
                    }
                }
            }
        }

        // A last check of everything as it now stands.
        var ok = true;
        for (var r = 0; r < 9 && ok; r++)
        {
            var w = 0;
            for (var c = 0; c < 15; c++)
            {
                w = (w << 1) | m[1 + (r * 15) + c];
            }

            ok = Hamming15113.Syndrome(w) == 0;
        }

        for (var c = 0; c < 15 && ok; c++)
        {
            var w = 0;
            for (var r = 0; r < 13; r++)
            {
                w = (w << 1) | m[1 + (r * 15) + c];
            }

            ok = Hamming1393.Syndrome(w) == 0;
        }

        var k = 0;
        for (var r = 0; r < 9; r++)
        {
            for (var c = r == 0 ? 3 : 0; c < 11; c++)
            {
                info[k++] = m[1 + (r * 15) + c];
            }
        }

        return ok;
    }

    /// <summary>Encodes 96 bits I(95)..I(0) into the 196 bits to transmit.</summary>
    public static void EncodeBptc19696(ReadOnlySpan<byte> info, Span<byte> tx)
    {
        Span<byte> m = stackalloc byte[196];
        m.Clear();
        var k = 0;
        for (var r = 0; r < 9; r++)
        {
            for (var c = r == 0 ? 3 : 0; c < 11; c++)
            {
                m[1 + (r * 15) + c] = info[k++];
            }

            var d = 0;
            for (var c = 0; c < 11; c++)
            {
                d = (d << 1) | m[1 + (r * 15) + c];
            }

            var p = Hamming15113.Parity(d);
            for (var j = 0; j < 4; j++)
            {
                m[1 + (r * 15) + 11 + j] = (byte)((p >> (3 - j)) & 1);
            }
        }

        for (var c = 0; c < 15; c++)
        {
            var d = 0;
            for (var r = 0; r < 9; r++)
            {
                d = (d << 1) | m[1 + (r * 15) + c];
            }

            var p = Hamming1393.Parity(d);
            for (var j = 0; j < 4; j++)
            {
                m[1 + ((9 + j) * 15) + c] = (byte)((p >> (3 - j)) & 1);
            }
        }

        for (var i = 0; i < 196; i++)
        {
            tx[i * 181 % 196] = m[i];
        }
    }

    // ---- Embedded LC BPTC, clause B.2.1 ----

    /// <summary>
    /// Decodes the 128 embedded-signalling bits of one LC (bursts B to E in order) into the 72-bit
    /// LC; checks the Hamming (16,11,4) rows, the column parity and the 5-bit checksum.
    /// </summary>
    public static bool DecodeEmbeddedLc(ReadOnlySpan<byte> rx, Span<byte> lc72)
    {
        Span<byte> m = stackalloc byte[128];
        for (var t = 0; t < 128; t++)
        {
            m[((t % 8) * 16) + (t / 8)] = rx[t];
        }

        for (var r = 0; r < 7; r++)
        {
            var w = 0;
            for (var c = 0; c < 16; c++)
            {
                w = (w << 1) | m[(r * 16) + c];
            }

            if (!Hamming16114.TryCorrect(ref w, out _))
            {
                return false;
            }

            for (var c = 0; c < 16; c++)
            {
                m[(r * 16) + c] = (byte)((w >> (15 - c)) & 1);
            }
        }

        for (var c = 0; c < 16; c++)
        {
            var p = 0;
            for (var r = 0; r < 8; r++)
            {
                p ^= m[(r * 16) + c];
            }

            if (p != 0)
            {
                return false;
            }
        }

        var k = 0;
        var cs = 0;
        for (var r = 0; r < 7; r++)
        {
            var width = r < 2 ? 11 : 10;
            for (var c = 0; c < width; c++)
            {
                lc72[k++] = m[(r * 16) + c];
            }

            if (r >= 2)
            {
                cs = (cs << 1) | m[(r * 16) + 10];
            }
        }

        return cs == EmbeddedChecksum(lc72);
    }

    /// <summary>Encodes a 72-bit LC into the 128 embedded bits for bursts B to E.</summary>
    public static void EncodeEmbeddedLc(ReadOnlySpan<byte> lc72, Span<byte> tx)
    {
        Span<byte> m = stackalloc byte[128];
        m.Clear();
        var cs = EmbeddedChecksum(lc72);
        var k = 0;
        for (var r = 0; r < 7; r++)
        {
            var width = r < 2 ? 11 : 10;
            for (var c = 0; c < width; c++)
            {
                m[(r * 16) + c] = lc72[k++];
            }

            if (r >= 2)
            {
                m[(r * 16) + 10] = (byte)((cs >> (6 - r)) & 1);
            }

            var d = 0;
            for (var c = 0; c < 11; c++)
            {
                d = (d << 1) | m[(r * 16) + c];
            }

            var p = Hamming16114.Parity(d);
            for (var j = 0; j < 5; j++)
            {
                m[(r * 16) + 11 + j] = (byte)((p >> (4 - j)) & 1);
            }
        }

        for (var c = 0; c < 16; c++)
        {
            var p = 0;
            for (var r = 0; r < 7; r++)
            {
                p ^= m[(r * 16) + c];
            }

            m[(7 * 16) + c] = (byte)p;
        }

        for (var t = 0; t < 128; t++)
        {
            tx[t] = m[((t % 8) * 16) + (t / 8)];
        }
    }

    /// <summary>The 5-bit checksum of an embedded LC (B.3.11): the nine octets summed, modulo 31.</summary>
    public static int EmbeddedChecksum(ReadOnlySpan<byte> lc72)
    {
        var sum = 0;
        for (var o = 0; o < 9; o++)
        {
            sum += DmrBits.Value(lc72.Slice(o * 8, 8));
        }

        return sum % 31;
    }

    // ---- Short LC in the CACH, clause B.2.3 ----

    /// <summary>Decodes the 68 CACH payload bits of four bursts into the 28-bit short LC; checks Hamming (17,12,3) rows, column parity and the 8-bit CRC.</summary>
    public static bool DecodeShortLc(ReadOnlySpan<byte> rx, Span<byte> slc28)
    {
        Span<byte> m = stackalloc byte[68];
        for (var t = 0; t < 68; t++)
        {
            m[((t % 4) * 17) + (t / 4)] = rx[t];
        }

        for (var r = 0; r < 3; r++)
        {
            var w = 0;
            for (var c = 0; c < 17; c++)
            {
                w = (w << 1) | m[(r * 17) + c];
            }

            if (!Hamming17123.TryCorrect(ref w, out _))
            {
                return false;
            }

            for (var c = 0; c < 17; c++)
            {
                m[(r * 17) + c] = (byte)((w >> (16 - c)) & 1);
            }
        }

        for (var c = 0; c < 17; c++)
        {
            if ((m[c] ^ m[17 + c] ^ m[34 + c] ^ m[51 + c]) != 0)
            {
                return false;
            }
        }

        Span<byte> all = stackalloc byte[36];
        for (var r = 0; r < 3; r++)
        {
            m.Slice(r * 17, 12).CopyTo(all[(r * 12)..]);
        }

        all[..28].CopyTo(slc28);
        return Crc8(all[..28]) == DmrBits.Value(all.Slice(28, 8));
    }

    /// <summary>Encodes a 28-bit short LC into the 68 CACH payload bits of four bursts.</summary>
    public static void EncodeShortLc(ReadOnlySpan<byte> slc28, Span<byte> tx)
    {
        Span<byte> all = stackalloc byte[36];
        slc28.CopyTo(all);
        DmrBits.Put(all.Slice(28, 8), Crc8(slc28[..28]));
        Span<byte> m = stackalloc byte[68];
        for (var r = 0; r < 3; r++)
        {
            all.Slice(r * 12, 12).CopyTo(m[(r * 17)..]);
            var p = Hamming17123.Parity(DmrBits.Value(all.Slice(r * 12, 12)));
            for (var j = 0; j < 5; j++)
            {
                m[(r * 17) + 12 + j] = (byte)((p >> (4 - j)) & 1);
            }
        }

        for (var c = 0; c < 17; c++)
        {
            m[51 + c] = (byte)(m[c] ^ m[17 + c] ^ m[34 + c]);
        }

        for (var t = 0; t < 68; t++)
        {
            tx[t] = m[((t % 4) * 17) + (t / 4)];
        }
    }

    // ---- Rate 3/4 trellis, clause B.2.4 ----

    /// <summary>Trellis state transitions (table B.7): constellation point for [state, input tribit].</summary>
    private static readonly int[,] TrellisPoint =
    {
        { 0, 8, 4, 12, 2, 10, 6, 14 },
        { 4, 12, 2, 10, 6, 14, 0, 8 },
        { 1, 9, 5, 13, 3, 11, 7, 15 },
        { 5, 13, 3, 11, 7, 15, 1, 9 },
        { 3, 11, 7, 15, 1, 9, 5, 13 },
        { 7, 15, 1, 9, 5, 13, 3, 11 },
        { 2, 10, 6, 14, 0, 8, 4, 12 },
        { 6, 14, 0, 8, 4, 12, 2, 10 },
    };

    /// <summary>Constellation point to its two symbols (table B.8).</summary>
    private static readonly (int, int)[] PointSymbols =
    [
        (1, -1), (-1, -1), (3, -3), (-3, -3), (-3, -1), (3, -1), (-1, -3), (1, -3),
        (-3, 3), (3, 3), (-1, 1), (1, 1), (1, 3), (-1, 3), (3, 1), (-3, 1),
    ];

    /// <summary>Transmitted dibit position k carries encoder dibit TrellisOrder[k] (table B.10).</summary>
    internal static readonly int[] TrellisOrder = BuildTrellisOrder();

    private static int[] BuildTrellisOrder()
    {
        var order = new List<int>(98);
        for (var g = 0; g < 4; g++)
        {
            for (var pair = g; pair < 49; pair += 4)
            {
                order.Add(2 * pair);
                order.Add((2 * pair) + 1);
            }
        }

        return [.. order];
    }

    /// <summary>Encodes 144 bits into 98 symbols (±1, ±3) in transmitted order.</summary>
    public static int[] EncodeTrellis34(ReadOnlySpan<byte> bits144)
    {
        var enc = new int[98];
        var state = 0;
        for (var t = 0; t < 49; t++)
        {
            var tribit = t < 48 ? (bits144[3 * t] << 2) | (bits144[(3 * t) + 1] << 1) | bits144[(3 * t) + 2] : 0;
            var (a, b) = PointSymbols[TrellisPoint[state, tribit]];
            enc[2 * t] = a;
            enc[(2 * t) + 1] = b;
            state = tribit;
        }

        var tx = new int[98];
        for (var k = 0; k < 98; k++)
        {
            tx[k] = enc[TrellisOrder[k]];
        }

        return tx;
    }

    /// <summary>
    /// Viterbi decoding of the rate 3/4 trellis from 98 received symbols (transmitted order, nominal
    /// ±1/±3 levels, soft) into 144 bits. Returns the path metric per symbol (0 for a clean block).
    /// </summary>
    public static double DecodeTrellis34(ReadOnlySpan<double> rxSymbols, Span<byte> bits144)
    {
        Span<double> enc = stackalloc double[98];
        for (var k = 0; k < 98; k++)
        {
            enc[TrellisOrder[k]] = rxSymbols[k];
        }

        const double Inf = double.MaxValue / 4;
        var metric = new double[8];
        Array.Fill(metric, Inf);
        metric[0] = 0;
        var from = new int[49, 8];
        for (var t = 0; t < 49; t++)
        {
            var next = new double[8];
            Array.Fill(next, Inf);
            for (var s = 0; s < 8; s++)
            {
                if (metric[s] >= Inf)
                {
                    continue;
                }

                for (var input = 0; input < 8; input++)
                {
                    if (t == 48 && input != 0)
                    {
                        continue;
                    }

                    var (a, b) = PointSymbols[TrellisPoint[s, input]];
                    var da = enc[2 * t] - a;
                    var db = enc[(2 * t) + 1] - b;
                    var mtr = metric[s] + (da * da) + (db * db);
                    if (mtr < next[input])
                    {
                        next[input] = mtr;
                        from[t, input] = s;
                    }
                }
            }

            metric = next;
        }

        // The flushing tribit leaves the encoder in state 0; the state is the last input.
        var state = 0;
        Span<int> inputs = stackalloc int[49];
        for (var t = 48; t >= 0; t--)
        {
            inputs[t] = state;
            state = from[t, state];
        }

        for (var t = 0; t < 48; t++)
        {
            bits144[3 * t] = (byte)((inputs[t] >> 2) & 1);
            bits144[(3 * t) + 1] = (byte)((inputs[t] >> 1) & 1);
            bits144[(3 * t) + 2] = (byte)(inputs[t] & 1);
        }

        return metric[0] / 98;
    }

    // ---- Rate 1 coded data, clause B.2.5 ----

    /// <summary>The 192 data bits of a rate 1 block from its 196 transmitted bits (four zero pad bits in the middle).</summary>
    public static void DecodeRate1(ReadOnlySpan<byte> rx196, Span<byte> bits192)
    {
        rx196[..96].CopyTo(bits192);
        rx196.Slice(100, 96).CopyTo(bits192[96..]);
    }

    public static void EncodeRate1(ReadOnlySpan<byte> bits192, Span<byte> tx196)
    {
        bits192[..96].CopyTo(tx196);
        tx196.Slice(96, 4).Clear();
        bits192[96..].CopyTo(tx196[100..]);
    }

    // ---- Reed-Solomon (12,9), clause B.3.6 ----

    private static readonly byte[] Exp = new byte[512];
    private static readonly int[] Log = new int[256];

    static DmrFec()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = i;
            x <<= 1;
            if (x > 0xFF)
            {
                x ^= 0x11D;
            }
        }

        for (var i = 255; i < 512; i++)
        {
            Exp[i] = Exp[i - 255];
        }
    }

    private static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

    private static byte Div(byte a, byte b) => a == 0 ? (byte)0 : Exp[Log[a] + 255 - Log[b]];

    /// <summary>The three RS(12,9) parity octets for nine LC octets (g(x) = x³ + 0E x² + 38 x + 40).</summary>
    public static byte[] ReedSolomonParity(ReadOnlySpan<byte> lc9)
    {
        ReadOnlySpan<byte> g = [0x0E, 0x38, 0x40];
        var r = new byte[3];
        for (var i = 0; i < 9; i++)
        {
            var feedback = (byte)(lc9[i] ^ r[0]);
            r[0] = (byte)(r[1] ^ Mul(feedback, g[0]));
            r[1] = (byte)(r[2] ^ Mul(feedback, g[1]));
            r[2] = Mul(feedback, g[2]);
        }

        return r;
    }

    /// <summary>
    /// Checks and, for one octet in error, corrects a 12-octet RS(12,9) codeword (CRC mask already
    /// removed). Returns the octets corrected (0 or 1), or −1 when it cannot be corrected.
    /// </summary>
    public static int ReedSolomonCheck(Span<byte> cw12)
    {
        Span<byte> s = stackalloc byte[3];
        for (var j = 1; j <= 3; j++)
        {
            byte acc = 0;
            for (var i = 0; i < 12; i++)
            {
                acc = (byte)(Mul(acc, Exp[j]) ^ cw12[i]);
            }

            s[j - 1] = acc;
        }

        if (s[0] == 0 && s[1] == 0 && s[2] == 0)
        {
            return 0;
        }

        if (s[0] == 0 || s[1] == 0)
        {
            return -1;
        }

        // One error of value e at power p: S1 = e·α^p, S2 = e·α^2p, S3 = e·α^3p.
        var ap = Div(s[1], s[0]);
        if (Mul(s[1], ap) != s[2])
        {
            return -1;
        }

        var p = Log[ap];
        if (p > 11)
        {
            return -1;
        }

        var e = Div(s[0], ap);
        cw12[11 - p] ^= e;
        return 1;
    }

    // ---- CRCs and masks, clauses B.3.7 to B.3.12 ----

    public const int MaskPiHeader = 0x6969;
    public const int MaskVoiceHeader = 0x969696;
    public const int MaskTerminator = 0x999999;
    public const int MaskCsbk = 0xA5A5;
    public const int MaskMbcHeader = 0xAAAA;
    public const int MaskDataHeader = 0xCCCC;
    public const int MaskUsbd = 0x3333;
    public const int MaskRate12 = 0x0F0;
    public const int MaskRate34 = 0x1FF;
    public const int MaskRate1 = 0x10F;

    /// <summary>CRC-CCITT of B.3.8 over bits: x¹⁶ + x¹² + x⁵ + 1, initial 0, inverted.</summary>
    public static int CrcCcitt(ReadOnlySpan<byte> bits)
    {
        var crc = 0;
        foreach (var b in bits)
        {
            var top = ((crc >> 15) & 1) ^ b;
            crc = (crc << 1) & 0xFFFF;
            if (top != 0)
            {
                crc ^= 0x1021;
            }
        }

        return crc ^ 0xFFFF;
    }

    /// <summary>The 8-bit CRC of B.3.7: x⁸ + x² + x + 1, initial 0, not inverted.</summary>
    public static int Crc8(ReadOnlySpan<byte> bits)
    {
        var crc = 0;
        foreach (var b in bits)
        {
            var top = ((crc >> 7) & 1) ^ b;
            crc = (crc << 1) & 0xFF;
            if (top != 0)
            {
                crc ^= 0x07;
            }
        }

        return crc;
    }

    /// <summary>CRC-9 of B.3.10 over the block data then the 7-bit serial number: x⁹ + x⁶ + x⁴ + x³ + 1, inverted.</summary>
    public static int Crc9(ReadOnlySpan<byte> dataBits, int serial)
    {
        var crc = 0;
        void Add(int b)
        {
            var top = ((crc >> 8) & 1) ^ b;
            crc = (crc << 1) & 0x1FF;
            if (top != 0)
            {
                crc ^= 0x059;
            }
        }

        foreach (var b in dataBits)
        {
            Add(b);
        }

        for (var i = 6; i >= 0; i--)
        {
            Add((serial >> i) & 1);
        }

        return crc ^ 0x1FF;
    }

    /// <summary>
    /// The 32-bit message CRC of B.3.9 over user data and pad octets: the octets of each 16-bit
    /// word are taken least significant (second) first; x³² + x²⁶ + … + 1, initial 0, not inverted.
    /// </summary>
    public static uint Crc32(ReadOnlySpan<byte> octets)
    {
        uint crc = 0;
        for (var i = 0; i < octets.Length; i++)
        {
            var o = (i ^ 1) < octets.Length ? octets[i ^ 1] : octets[i];
            for (var bit = 7; bit >= 0; bit--)
            {
                var top = ((crc >> 31) & 1) ^ (uint)((o >> bit) & 1);
                crc <<= 1;
                if (top != 0)
                {
                    crc ^= 0x04C11DB7;
                }
            }
        }

        return crc;
    }
}

/// <summary>Bit helpers: bits held one per byte, first transmitted first.</summary>
public static class DmrBits
{
    public static int Value(ReadOnlySpan<byte> bits)
    {
        var v = 0;
        foreach (var b in bits)
        {
            v = (v << 1) | (b & 1);
        }

        return v;
    }

    public static long LongValue(ReadOnlySpan<byte> bits)
    {
        long v = 0;
        foreach (var b in bits)
        {
            v = (v << 1) | (long)(b & 1);
        }

        return v;
    }

    public static void Put(Span<byte> bits, long value)
    {
        for (var i = 0; i < bits.Length; i++)
        {
            bits[i] = (byte)((value >> (bits.Length - 1 - i)) & 1);
        }
    }

    public static byte[] ToBytes(ReadOnlySpan<byte> bits)
    {
        var bytes = new byte[bits.Length / 8];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)Value(bits.Slice(i * 8, 8));
        }

        return bytes;
    }

    public static byte[] FromBytes(ReadOnlySpan<byte> bytes)
    {
        var bits = new byte[bytes.Length * 8];
        for (var i = 0; i < bytes.Length; i++)
        {
            Put(bits.AsSpan(i * 8, 8), bytes[i]);
        }

        return bits;
    }

    public static byte[] FromHex(string hex)
    {
        var bits = new byte[hex.Length * 4];
        for (var i = 0; i < hex.Length; i++)
        {
            Put(bits.AsSpan(i * 4, 4), Convert.ToInt32(hex[i].ToString(), 16));
        }

        return bits;
    }
}
