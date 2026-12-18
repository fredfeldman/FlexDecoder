using System.Collections.Concurrent;
using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The LDPC codes of A/322 §6.1.3 (Annex A): N_inner 16200 or 64800 bits, code rates 2/15 to 13/15,
/// Type A or Type B (Table 6.4). Bits are held in codeword order λ, information first. L1 signalling
/// uses rate 3/15 Type A for L1-Basic and L1-Detail modes 1–2, rate 6/15 Type B for modes 3–7.
/// </summary>
public sealed class LdpcCode
{
    /// <summary>Tables 6.5 and 6.6: M1 and M2 of the Type A codes, by (N, rate numerator).</summary>
    private static readonly Dictionary<(int, int), (int M1, int M2)> TypeAParameters = new()
    {
        [(64800, 2)] = (1800, 54360), [(64800, 3)] = (1800, 50040), [(64800, 4)] = (1800, 45720),
        [(64800, 5)] = (1440, 41760), [(64800, 7)] = (1080, 33480),
        [(16200, 2)] = (3240, 10800), [(16200, 3)] = (1080, 11880), [(16200, 4)] = (1080, 10800),
        [(16200, 5)] = (720, 10080),
    };

    /// <summary>Table 6.7: Q_ldpc of the Type B codes, by (N, rate numerator).</summary>
    private static readonly Dictionary<(int, int), int> TypeBQ = new()
    {
        [(64800, 6)] = 108, [(64800, 8)] = 84, [(64800, 9)] = 72, [(64800, 10)] = 60, [(64800, 11)] = 48,
        [(64800, 12)] = 36, [(64800, 13)] = 24,
        [(16200, 6)] = 27, [(16200, 7)] = 24, [(16200, 8)] = 21, [(16200, 9)] = 18, [(16200, 10)] = 15,
        [(16200, 11)] = 12, [(16200, 12)] = 9, [(16200, 13)] = 6,
    };

    private static readonly Lazy<Dictionary<(int, int), int[][]>> Tables = new(LoadTables);
    private static readonly ConcurrentDictionary<(int, int), Lazy<LdpcCode>> Codes = new();

    /// <summary>Rate 3/15, N 16200, Type A.</summary>
    public static LdpcCode Rate3Of15 => For(16200, 3);

    /// <summary>Rate 6/15, N 16200, Type B.</summary>
    public static LdpcCode Rate6Of15 => For(16200, 6);

    /// <summary>The code of length <paramref name="n"/> (16200 or 64800) and rate <paramref name="rate"/>/15 (2–13).</summary>
    public static LdpcCode For(int n, int rate)
    {
        if (n is not (16200 or 64800) || rate is < 2 or > 13)
            throw new ArgumentOutOfRangeException(nameof(rate));
        return Codes.GetOrAdd((n, rate), key => new Lazy<LdpcCode>(() =>
        {
            var table = Tables.Value[key];
            int k = key.Item1 / 15 * key.Item2;
            return TypeAParameters.TryGetValue(key, out var a)
                ? TypeA(table, key.Item1, k, a.M1, a.M2)
                : TypeB(table, key.Item1, k, TypeBQ[key]);
        })).Value;
    }

    /// <summary>True for the Type A codes (Table 6.4).</summary>
    public static bool IsTypeA(int n, int rate) => TypeAParameters.ContainsKey((n, rate));

    /// <summary>Annex A, from the embedded table: rows of parity accumulator addresses by (N, rate numerator).</summary>
    private static Dictionary<(int, int), int[][]> LoadTables()
    {
        var tables = new Dictionary<(int, int), int[][]>();
        (int, int) key = default;
        var rows = new List<int[]>();
        foreach (var line in Atsc3Tables.Lines("ldpc.txt"))
        {
            if (line[0] == '=')
            {
                if (rows.Count > 0)
                    tables[key] = [.. rows];
                var f = Atsc3Tables.Integers(line[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[..2]);
                key = (f[0], f[1]);
                rows = [];
            }
            else
                rows.Add(Atsc3Tables.Integers(line));
        }
        tables[key] = [.. rows];
        return tables;
    }

    private readonly Func<byte[], byte[]> _encode;

    private LdpcCode(int n, int k, int[][] checks, Func<byte[], byte[]> encode)
    {
        N = n;
        K = k;
        Checks = checks;
        _encode = encode;
    }

    /// <summary>Codeword length, N_inner.</summary>
    public int N { get; }

    /// <summary>Information bits.</summary>
    public int K { get; }

    public int ParityBits => N - K;

    /// <summary>For each parity check, the codeword (λ) positions it covers.</summary>
    public int[][] Checks { get; }

    /// <summary>Type B only: Q_ldpc of the parity interleaver (A/322 §6.2.1), else 0.</summary>
    public int ParityInterleaverQ { get; private init; }

    /// <summary>Systematic encoding of <see cref="K"/> bits into an <see cref="N"/>-bit codeword λ.</summary>
    public byte[] Encode(byte[] info) => info.Length == K ? _encode(info) : throw new ArgumentException("Wrong length.", nameof(info));

    /// <summary>True when every check is satisfied.</summary>
    public bool IsCodeword(IReadOnlyList<byte> c)
    {
        foreach (var row in Checks)
        {
            int parity = 0;
            foreach (int v in row)
                parity ^= c[v];
            if (parity != 0)
                return false;
        }
        return true;
    }

    private static LdpcCode TypeA(int[][] table, int n, int k, int m1, int m2)
    {
        int q1 = m1 / 360, q2 = m2 / 360;
        if (table.Length != (k + m1) / 360)
            throw new InvalidOperationException("Type A table has the wrong number of rows.");
        int Address(int x, int m) => x < m1 ? (x + (m * q1)) % m1 : m1 + ((x - m1 + (m * q2)) % m2);
        int AccPosition(int j) => j < m1 ? k + (360 * (j % q1)) + (j / q1) : k + m1 + (360 * ((j - m1) % q2)) + ((j - m1) / q2);

        var rows = Enumerable.Range(0, m1 + m2).Select(_ => new List<int>()).ToArray();
        for (int i = 0; i < k + m1; i++)
        {
            int group = i / 360, m = i % 360;
            foreach (int x in table[group])
            {
                int a = Address(x, m);
                if (i >= k && a < m1)
                    throw new InvalidOperationException("Type A table puts M1 parity into the dual-diagonal part.");
                rows[a].Add(i);
            }
        }
        for (int j = 0; j < m1 + m2; j++)
        {
            rows[j].Add(AccPosition(j));
            if (j > 0 && j < m1)
                rows[j].Add(AccPosition(j - 1));
        }

        byte[] Encode(byte[] info)
        {
            // A/322 §6.1.3.1, steps i–viii.
            var p = new byte[m1 + m2];
            var c = new byte[n];
            info.CopyTo(c, 0);
            for (int i = 0; i < k; i++)
            {
                if (info[i] == 0) continue;
                foreach (int x in table[i / 360])
                    p[Address(x, i % 360)] ^= 1;
            }
            for (int i = 1; i < m1; i++)
                p[i] ^= p[i - 1];
            for (int j = 0; j < m1; j++)
                c[AccPosition(j)] = p[j];
            for (int i = k; i < k + m1; i++)
            {
                if (c[i] == 0) continue;
                foreach (int x in table[i / 360])
                    p[Address(x, i % 360)] ^= 1;
            }
            for (int j = m1; j < m1 + m2; j++)
                c[AccPosition(j)] = p[j];
            return c;
        }

        return new LdpcCode(n, k, rows.Select(r => r.ToArray()).ToArray(), Encode);
    }

    private static LdpcCode TypeB(int[][] table, int n, int k, int q)
    {
        int m = n - k;
        if (table.Length != k / 360)
            throw new InvalidOperationException("Type B table has the wrong number of rows.");
        var rows = Enumerable.Range(0, m).Select(_ => new List<int>()).ToArray();
        for (int i = 0; i < k; i++)
            foreach (int x in table[i / 360])
                rows[(x + (q * (i % 360))) % m].Add(i);
        for (int j = 0; j < m; j++)
        {
            rows[j].Add(k + j);
            if (j > 0)
                rows[j].Add(k + j - 1);
        }

        byte[] Encode(byte[] info)
        {
            // A/322 §6.1.3.2.
            var c = new byte[n];
            info.CopyTo(c, 0);
            for (int i = 0; i < k; i++)
            {
                if (info[i] == 0) continue;
                foreach (int x in table[i / 360])
                    c[k + ((x + (q * (i % 360))) % m)] ^= 1;
            }
            for (int j = 1; j < m; j++)
                c[k + j] ^= c[k + j - 1];
            return c;
        }

        return new LdpcCode(n, k, rows.Select(r => r.ToArray()).ToArray(), Encode) { ParityInterleaverQ = q };
    }

    /// <summary>
    /// Layered normalised min-sum decoding. <paramref name="llr"/> is per codeword bit, positive
    /// for 0. Returns the hard decisions and whether every check is met.
    /// </summary>
    public (byte[] Bits, bool Converged, int Iterations) Decode(float[] llr, int maxIterations = 50)
    {
        var l = (float[])llr.Clone();
        var edges = new float[Checks.Sum(c => c.Length)];
        const float scale = 0.75f;
        int iteration = 0;
        for (; iteration < maxIterations; iteration++)
        {
            int e = 0;
            foreach (var row in Checks)
            {
                float min1 = float.MaxValue, min2 = float.MaxValue;
                int minIndex = -1, sign = 0;
                for (int i = 0; i < row.Length; i++)
                {
                    float t = l[row[i]] - edges[e + i];
                    l[row[i]] = t;
                    float a = Math.Abs(t);
                    if (t < 0) sign ^= 1;
                    if (a < min1) { min2 = min1; min1 = a; minIndex = i; }
                    else if (a < min2) min2 = a;
                }
                for (int i = 0; i < row.Length; i++)
                {
                    float t = l[row[i]];
                    float magnitude = scale * (i == minIndex ? min2 : min1);
                    int s = sign ^ (t < 0 ? 1 : 0);
                    float r = s != 0 ? -magnitude : magnitude;
                    edges[e + i] = r;
                    l[row[i]] = t + r;
                }
                e += row.Length;
            }

            var hard = Hard(l);
            if (IsCodeword(hard))
                return (hard, true, iteration + 1);
        }
        return (Hard(l), false, iteration);
    }

    private static byte[] Hard(float[] l)
    {
        var b = new byte[l.Length];
        for (int i = 0; i < l.Length; i++)
            b[i] = (byte)(l[i] < 0 ? 1 : 0);
        return b;
    }
}

/// <summary>
/// The BCH outer codes, t = 12 (A/322 §6.1.2.1, Table 6.3): 168 parity bits over GF(2^14) for
/// N_inner 16200, 192 over GF(2^16) for 64800. Shortened: any message length up to the field size.
/// </summary>
public sealed class BchCode
{
    /// <summary>Table 6.3, N_inner 16200: exponents of g1 … g12.</summary>
    private static readonly int[][] ShortFactors =
    [
        [14, 5, 3, 1, 0],
        [14, 11, 8, 6, 0],
        [14, 10, 9, 6, 2, 1, 0],
        [14, 12, 10, 8, 7, 4, 0],
        [14, 13, 11, 9, 8, 6, 4, 2, 0],
        [14, 13, 9, 8, 7, 3, 0],
        [14, 13, 11, 10, 7, 6, 5, 2, 0],
        [14, 11, 10, 9, 8, 5, 0],
        [14, 10, 9, 3, 2, 1, 0],
        [14, 12, 11, 9, 6, 3, 0],
        [14, 12, 11, 4, 0],
        [14, 13, 10, 8, 7, 6, 5, 3, 2, 1, 0],
    ];

    /// <summary>Table 6.3, N_inner 64800: exponents of g1 … g12.</summary>
    private static readonly int[][] NormalFactors =
    [
        [16, 5, 3, 2, 0],
        [16, 8, 6, 5, 4, 1, 0],
        [16, 11, 10, 9, 8, 7, 5, 4, 3, 2, 0],
        [16, 14, 12, 11, 9, 6, 4, 2, 0],
        [16, 12, 11, 10, 9, 8, 5, 3, 2, 1, 0],
        [16, 15, 14, 13, 12, 10, 9, 8, 7, 5, 4, 2, 0],
        [16, 15, 13, 11, 10, 9, 8, 6, 5, 2, 0],
        [16, 14, 13, 12, 9, 8, 6, 5, 2, 1, 0],
        [16, 11, 10, 9, 7, 5, 0],
        [16, 14, 13, 12, 10, 8, 7, 5, 2, 1, 0],
        [16, 13, 12, 11, 9, 5, 3, 2, 0],
        [16, 12, 11, 9, 7, 6, 5, 1, 0],
    ];

    private static readonly Lazy<BchCode> ShortCode = new(() => new BchCode(14, ShortFactors));
    private static readonly Lazy<BchCode> NormalCode = new(() => new BchCode(16, NormalFactors));

    /// <summary>The code for N_inner 16200.</summary>
    public static BchCode Short => ShortCode.Value;

    /// <summary>The code for N_inner 64800.</summary>
    public static BchCode Normal => NormalCode.Value;

    public static BchCode For(int nInner) => nInner == 64800 ? Normal : Short;

    private readonly int _order;
    private readonly int[] _exp;
    private readonly int[] _log;
    private readonly ulong[] _generatorWords;

    private BchCode(int m, int[][] factors)
    {
        _order = (1 << m) - 1;
        ParityBits = 12 * m;

        // GF(2^m) with g1 as the field polynomial.
        int poly = factors[0].Aggregate(0, (a, e) => a | (1 << e));
        _exp = new int[2 * _order];
        _log = new int[_order + 1];
        int x = 1;
        for (int i = 0; i < _order; i++)
        {
            _exp[i] = x;
            _log[x] = i;
            x <<= 1;
            if ((x & (1 << m)) != 0)
                x ^= poly;
        }
        for (int i = _order; i < 2 * _order; i++)
            _exp[i] = _exp[i - _order];

        var g = new byte[] { 1 };
        foreach (var f in factors)
        {
            var p = new byte[m + 1];
            foreach (int e in f) p[e] = 1;
            var r = new byte[g.Length + m];
            for (int i = 0; i < g.Length; i++)
                if (g[i] != 0)
                    for (int j = 0; j <= m; j++)
                        r[i + j] ^= p[j];
            g = r;
        }
        Generator = g;

        // g without its top term, as register words: bit i of the register is the coefficient of x^i.
        _generatorWords = new ulong[(ParityBits + 63) / 64];
        for (int i = 0; i < ParityBits; i++)
            if (g[i] != 0)
                _generatorWords[i / 64] |= 1UL << (i % 64);
    }

    /// <summary>12 × m: 168 or 192.</summary>
    public int ParityBits { get; }

    /// <summary>g(x), coefficient of x^i at [i].</summary>
    public byte[] Generator { get; }

    /// <summary>The message followed by its parity bits (message bit 0 is the highest power).</summary>
    public byte[] Encode(IReadOnlyList<byte> message)
    {
        int words = _generatorWords.Length, top = ParityBits - 1;
        var reg = new ulong[words];
        foreach (byte bit in message)
        {
            int feedback = bit ^ (int)((reg[top / 64] >> (top % 64)) & 1);
            for (int w = words - 1; w > 0; w--)
                reg[w] = (reg[w] << 1) | (reg[w - 1] >> 63);
            reg[0] <<= 1;
            if (feedback != 0)
                for (int w = 0; w < words; w++)
                    reg[w] ^= _generatorWords[w];
        }
        var output = new byte[message.Count + ParityBits];
        for (int i = 0; i < message.Count; i++)
            output[i] = message[i];
        for (int i = 0; i < ParityBits; i++)
        {
            int b = top - i;
            output[message.Count + i] = (byte)((reg[b / 64] >> (b % 64)) & 1);
        }
        return output;
    }

    /// <summary>g evaluated at α^j, for checking the field and the factors.</summary>
    internal int GeneratorAt(int j)
    {
        int s = 0;
        for (int i = 0; i < Generator.Length; i++)
            if (Generator[i] != 0)
                s ^= _exp[(int)((long)i * j % _order)];
        return s;
    }

    private int Multiply(int a, int b) => a == 0 || b == 0 ? 0 : _exp[_log[a] + _log[b]];

    /// <summary>
    /// Corrects up to 12 bit errors in place (Berlekamp–Massey and Chien search). Returns the number
    /// corrected, or −1 when the word cannot be corrected.
    /// </summary>
    public int Correct(byte[] word)
    {
        int n = word.Length;
        var s = new int[25];
        bool clean = true;
        for (int j = 1; j <= 24; j++)
        {
            // Horner: s_j = Σ c_i α^(j(n−1−i)).
            int alpha = _exp[j % _order], v = 0;
            for (int i = 0; i < n; i++)
                v = Multiply(v, alpha) ^ word[i];
            s[j] = v;
            if (v != 0) clean = false;
        }
        if (clean)
            return 0;

        // Berlekamp–Massey over GF(2^m).
        var c = new int[26];
        var b = new int[26];
        c[0] = b[0] = 1;
        int l = 0, shift = 1, bd = 1;
        for (int r = 1; r <= 24; r++)
        {
            int d = s[r];
            for (int i = 1; i <= l; i++)
                d ^= Multiply(c[i], s[r - i]);
            if (d == 0)
            {
                shift++;
                continue;
            }
            var t = (int[])c.Clone();
            int coef = _exp[(_log[d] - _log[bd] + _order) % _order];
            for (int i = 0; i + shift < c.Length; i++)
                c[i + shift] ^= Multiply(coef, b[i]);
            if (2 * l < r)
            {
                l = r - l;
                b = t;
                bd = d;
                shift = 1;
            }
            else
                shift++;
        }
        if (l > 12)
            return -1;

        // Chien search: position i (power n−1−i) is in error when Λ(α^−(n−1−i)) = 0.
        int found = 0;
        for (int i = 0; i < n; i++)
        {
            int power = n - 1 - i;
            int v = 0;
            for (int k = 0; k <= l; k++)
                if (c[k] != 0)
                    v ^= _exp[(_log[c[k]] + (_order - (int)((long)k * power % _order))) % _order];
            if (v == 0)
            {
                word[i] ^= 1;
                found++;
            }
        }
        return found == l ? found : -1;
    }
}

/// <summary>The 16200-bit BCH outer code L1 signalling uses, 168 parity bits.</summary>
public static class Bch16200
{
    public const int ParityBits = 168;

    /// <summary>g(x), coefficient of x^i at [i], degree 168.</summary>
    public static byte[] Generator => BchCode.Short.Generator;

    public static byte[] Encode(IReadOnlyList<byte> message) => BchCode.Short.Encode(message);

    internal static int GeneratorAt(int j) => BchCode.Short.GeneratorAt(j);

    public static int Correct(byte[] word) => BchCode.Short.Correct(word);
}

/// <summary>
/// L1-Basic and L1-Detail protection (A/322 §6.5): scrambling, BCH, shortening, LDPC, parity
/// permutation, repetition, puncturing, bit demultiplexing and constellation mapping. Every step
/// is folded into one map from transmitted bits to codeword bits, so decoding runs the encoder's
/// map backwards.
/// </summary>
public sealed class L1Fec
{
    /// <summary>A/322 Table 6.25: largest L1-Detail segment per mode.</summary>
    public static readonly int[] DetailSegment = [0, 2352, 3072, 6312, 6312, 6312, 6312, 6312];

    private static readonly int[][] Shortening =
    [
        [4, 1, 5, 2, 8, 6, 0, 7, 3],
        [7, 8, 5, 4, 1, 2, 6, 3, 0],
        [6, 1, 7, 8, 0, 2, 4, 3, 5],
        [0, 12, 15, 13, 2, 5, 7, 9, 8, 6, 16, 10, 14, 1, 17, 11, 4, 3],
        [0, 15, 5, 16, 17, 1, 6, 13, 11, 4, 7, 12, 8, 14, 2, 3, 9, 10],
        [2, 4, 5, 17, 9, 7, 1, 6, 15, 8, 10, 14, 16, 0, 11, 13, 12, 3],
        [0, 15, 5, 16, 17, 1, 6, 13, 11, 4, 7, 12, 8, 14, 2, 3, 9, 10],
        [15, 7, 8, 11, 5, 10, 16, 4, 12, 3, 0, 6, 9, 1, 14, 17, 2, 13],
    ];

    /// <summary>Tables 6.21 and 6.22: π_P(j) for the parity groups, from j = K/360.</summary>
    private static readonly int[][] Permutation =
    [
        [20, 23, 25, 32, 38, 41, 18, 9, 10, 11, 31, 24, 14, 15, 26, 40, 33, 19, 28, 34, 16, 39, 27, 30, 21, 44, 43, 35, 42, 36, 12, 13, 29, 22, 37, 17],
        [16, 22, 27, 30, 37, 44, 20, 23, 25, 32, 38, 41, 9, 10, 17, 18, 21, 33, 35, 14, 28, 12, 15, 19, 11, 24, 29, 34, 36, 13, 40, 43, 31, 26, 39, 42],
        [9, 31, 23, 10, 11, 25, 43, 29, 36, 16, 27, 34, 26, 18, 37, 15, 13, 17, 35, 21, 20, 24, 44, 12, 22, 40, 19, 32, 38, 41, 30, 33, 14, 28, 39, 42],
        [19, 37, 30, 42, 23, 44, 27, 40, 21, 34, 25, 32, 29, 24, 26, 35, 39, 20, 18, 43, 31, 36, 38, 22, 33, 28, 41],
        [20, 35, 42, 39, 26, 23, 30, 18, 28, 37, 32, 27, 44, 43, 41, 40, 38, 36, 34, 33, 31, 29, 25, 24, 22, 21, 19],
        [19, 37, 33, 26, 40, 43, 22, 29, 24, 35, 44, 31, 27, 20, 21, 39, 25, 42, 34, 18, 32, 38, 23, 30, 28, 36, 41],
        [20, 35, 42, 39, 26, 23, 30, 18, 28, 37, 32, 27, 44, 43, 41, 40, 38, 36, 34, 33, 31, 29, 25, 24, 22, 21, 19],
        [44, 23, 29, 33, 24, 28, 21, 27, 42, 18, 22, 31, 32, 37, 43, 30, 25, 35, 20, 34, 39, 36, 19, 41, 40, 26, 38],
    ];

    /// <summary>Table 6.24 puncturing A (as a fraction) and B, and η_MOD, for L1-Basic modes 1–7.</summary>
    private static readonly (int Num, int Den, int B, int Eta)[] BasicPuncture =
    [
        (0, 1, 9360, 2), (0, 1, 11460, 2), (0, 1, 12360, 2), (0, 1, 12292, 4), (0, 1, 12350, 6), (0, 1, 12432, 8), (0, 1, 12776, 8),
    ];

    private static readonly (int Num, int Den, int B, int Eta)[] DetailPuncture =
    [
        (7, 2, 0, 2), (2, 1, 6036, 2), (11, 16, 4653, 2), (29, 32, 3200, 4), (3, 4, 4284, 6), (11, 16, 4900, 8), (49, 256, 8246, 8),
    ];

    private static readonly ConcurrentDictionary<(bool, int, int), L1Fec> Cache = new();

    private readonly int[] _map;        // transmitted bit → codeword bit
    private readonly bool[] _padded;    // codeword information bits fixed at zero

    private L1Fec(bool detail, int mode, int ksig)
    {
        Detail = detail;
        Mode = mode;
        Ksig = ksig;
        Code = !detail || mode <= 2 ? LdpcCode.Rate3Of15 : LdpcCode.Rate6Of15;
        int k = Code.K, parity = Code.ParityBits, nOuter = ksig + Bch16200.ParityBits;
        if (nOuter > k)
            throw new ArgumentOutOfRangeException(nameof(ksig));
        var punct = (detail ? DetailPuncture : BasicPuncture)[mode - 1];
        Eta = punct.Eta;
        Repeat = !detail && mode == 1 ? 3672 : detail && mode == 1 ? (2 * (61 * nOuter / 16)) - 508 : 0;
        int puncTemp = (int)((long)punct.Num * (k - nOuter) / punct.Den) + punct.B;
        int fecTemp = nOuter + parity - puncTemp;
        Nfec = (fecTemp + Eta - 1) / Eta * Eta;
        Punctured = puncTemp - (Nfec - fecTemp);

        // Shortening (§6.5.2.4).
        int table = detail ? mode : 0;
        _padded = new bool[k];
        int pad = k - nOuter, full = pad / 360;
        for (int j = 0; j < full; j++)
            Array.Fill(_padded, true, Shortening[table][j] * 360, 360);
        if (full < k / 360)
            Array.Fill(_padded, true, Shortening[table][full] * 360, pad - (360 * full));

        // Parity interleaving (Type B, §6.5.2.6) then group-wise permutation: u → λ, Y → u.
        int q = Code.ParityInterleaverQ;
        int UToLambda(int u)
        {
            if (u < k || q == 0) return u;
            int t = (u - k) / 360, s = (u - k) % 360;
            return k + (q * s) + t;
        }
        var perm = Permutation[table];
        int YToLambda(int y)
        {
            if (y < k) return y;
            int j = y / 360;
            return UToLambda((perm[j - (k / 360)] * 360) + (y % 360));
        }

        // Information, repetition, parity (§6.5.2.7); puncture the tail (§6.5.2.8); drop padding (§6.5.2.9).
        var v = new List<int>(k + Repeat + parity);
        for (int i = 0; i < k; i++) v.Add(i);
        for (int r = 0; r < Repeat; r++) v.Add(YToLambda(k + (r % parity)));
        for (int p = 0; p < parity; p++) v.Add(YToLambda(k + p));
        v.RemoveRange(v.Count - Punctured, Punctured);
        _map = v.Where(i => i >= k || !_padded[i]).ToArray();
        if (_map.Length != Nfec + Repeat)
            throw new InvalidOperationException("L1 FEC length mismatch.");
    }

    /// <summary>A/322 §6.5.3.1: FEC frames, information bits per frame and padding bits for an L1-Detail of <paramref name="sizeBytes"/>.</summary>
    public static (int Frames, int Ksig, int Padding) DetailSegmentation(int sizeBytes, int mode)
    {
        int bits = sizeBytes * 8;
        int frames = (bits + DetailSegment[mode] - 1) / DetailSegment[mode];
        int padding = ((bits + (frames * 8) - 1) / (frames * 8) * 8 * frames) - bits;
        return (frames, (bits + padding) / frames, padding);
    }

    /// <summary>Segments, pads and encodes L1-Detail (CRC included), all segments' cells in order.</summary>
    public static Complex[] EncodeDetail(byte[] bits, int mode)
    {
        if (bits.Length % 8 != 0 || bits.Length == 0)
            throw new ArgumentException("L1-Detail is a whole number of bytes.", nameof(bits));
        var (frames, ksig, padding) = DetailSegmentation(bits.Length / 8, mode);
        var padded = bits.Concat(new byte[padding]).ToArray();
        var fec = For(true, mode, ksig);
        return Enumerable.Range(0, frames).SelectMany(f => fec.Encode(padded.AsSpan(f * ksig, ksig).ToArray())).ToArray();
    }

    /// <summary>Decodes the cells <see cref="EncodeDetail"/> made; null when any segment fails.</summary>
    public static byte[]? DecodeDetail(IReadOnlyList<Complex> cells, IReadOnlyList<float> weights, int sizeBytes, int mode)
    {
        if (sizeBytes <= 0)
            return null;
        var (frames, ksig, _) = DetailSegmentation(sizeBytes, mode);
        var fec = For(true, mode, ksig);
        if (cells.Count < frames * fec.Cells)
            return null;
        var c = cells.ToArray();
        var w = weights.ToArray();
        var bits = new List<byte>(frames * ksig);
        for (int f = 0; f < frames; f++)
        {
            var result = fec.Decode(c.AsSpan(f * fec.Cells, fec.Cells), w.AsSpan(f * fec.Cells, fec.Cells));
            if (result is null)
                return null;
            bits.AddRange(result.Bits);
        }
        return [.. bits.Take(sizeBytes * 8)];
    }

    /// <summary>The FEC for one L1 block: L1-Basic (<paramref name="detail"/> false) or one L1-Detail segment of <paramref name="ksig"/> bits.</summary>
    public static L1Fec For(bool detail, int mode, int ksig = L1Basic.Bits)
    {
        if (mode is < 1 or > 7)
            throw new ArgumentOutOfRangeException(nameof(mode));
        return Cache.GetOrAdd((detail, mode, ksig), key => new L1Fec(key.Item1, key.Item2, key.Item3));
    }

    public bool Detail { get; }
    public int Mode { get; }
    public int Ksig { get; }
    public LdpcCode Code { get; }
    public int Eta { get; }
    public int Repeat { get; }
    public int Nfec { get; }
    public int Punctured { get; }

    /// <summary>Transmitted bits, N_FEC + N_repeat.</summary>
    public int TransmittedBits => _map.Length;

    public int Cells => _map.Length / Eta;

    /// <summary>Scrambles, encodes and maps <see cref="Ksig"/> information bits to cells.</summary>
    public Complex[] Encode(IReadOnlyList<byte> information)
    {
        if (information.Count != Ksig)
            throw new ArgumentException($"Need {Ksig} bits.", nameof(information));
        var scrambled = L1Scrambler.Apply(information);
        var outer = Bch16200.Encode(scrambled);
        var info = new byte[Code.K];
        int n = 0;
        for (int i = 0; i < Code.K; i++)
            if (!_padded[i])
                info[i] = outer[n++];
        var codeword = Code.Encode(info);
        var bits = new byte[_map.Length];
        for (int i = 0; i < bits.Length; i++)
            bits[i] = codeword[_map[i]];
        return L1Mapper.Map(bits, Eta, Mode);
    }

    /// <summary>
    /// Decodes equalised cells with per-cell reliabilities (|H|² over noise, any common scale).
    /// Null when LDPC and BCH between them cannot produce a valid word.
    /// </summary>
    public L1DecodeResult? Decode(ReadOnlySpan<Complex> cells, ReadOnlySpan<float> weights)
    {
        if (cells.Length < Cells)
            return null;
        var llr = L1Mapper.Demap(cells[..Cells], weights[..Cells], Eta, Mode);
        var cw = new float[Code.N];
        for (int i = 0; i < Code.K; i++)
            if (_padded[i])
                cw[i] = 1e4f;
        for (int i = 0; i < _map.Length; i++)
            cw[_map[i]] += llr[i];
        var (bits, converged, iterations) = Code.Decode(cw);

        var outer = new byte[Ksig + Bch16200.ParityBits];
        int n = 0;
        for (int i = 0; i < Code.K; i++)
            if (!_padded[i])
                outer[n++] = bits[i];
        int corrected = Bch16200.Correct(outer);
        if (corrected < 0)
            return null;
        var info = L1Scrambler.Apply(outer.AsSpan(0, Ksig).ToArray());
        return new L1DecodeResult(info, converged, iterations, corrected);
    }
}

/// <summary>What came out of one L1 FEC block.</summary>
public sealed record L1DecodeResult(byte[] Bits, bool LdpcConverged, int LdpcIterations, int BchCorrected);

/// <summary>The Baseband Packet / L1 scrambler (A/322 §5.2.3, Figure 5.6), restarted for every block.</summary>
public static class L1Scrambler
{
    /// <summary>The first <paramref name="count"/> bits of the sequence, D7 first in each step.</summary>
    public static byte[] Sequence(int count)
    {
        // Register x1..x16 at state[0..15], loaded with 0xF180 as Figure 5.6 shows.
        var x = new byte[] { 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 1 };
        int[] taps = [1, 3, 6, 7, 11, 12, 13]; // zero-based: x2, x4, x7, x8, x12, x13, x14 take the feedback
        int[] outputs = [13, 12, 11, 10, 6, 3, 2, 0]; // D7..D0 = x14 x13 x12 x11 x7 x4 x3 x1
        var output = new byte[count];
        for (int n = 0; n < count;)
        {
            for (int b = 0; b < 8 && n < count; b++)
                output[n++] = x[outputs[b]];
            byte feedback = x[15];
            for (int i = 15; i > 0; i--)
                x[i] = (byte)(x[i - 1] ^ (Array.IndexOf(taps, i) >= 0 ? feedback : 0));
            x[0] = feedback;
        }
        return output;
    }

    public static byte[] Apply(IReadOnlyList<byte> bits)
    {
        var s = Sequence(bits.Count);
        var output = new byte[bits.Count];
        for (int i = 0; i < output.Length; i++)
            output[i] = (byte)(bits[i] ^ s[i]);
        return output;
    }
}

/// <summary>Bit demultiplexing (A/322 §6.5.2.10) and the L1 constellations (§6.3.4, Annex C.1).</summary>
public static class L1Mapper
{
    // Annex C.1: first-quadrant position vectors w for the four L1 NUCs (Tables C.1.3, C.1.5, C.1.7).
    private static readonly double[] Nuc16Rate8 = [0.2535, 0.4923, 0.4923, 0.2535, 0.4927, 1.2044, 1.2044, 0.4927];
    private static readonly double[] Nuc64Rate9 = [0.1305, 0.3311, 0.1633, 0.3162, 0.1622, 0.7113, 0.3905, 0.6163, 0.3311, 0.1305, 0.3162, 0.1633, 0.7113, 0.1622, 0.6163, 0.3905, 0.2909, 1.4626, 0.8285, 1.2399, 0.2062, 1.0367, 0.5872, 0.8789, 1.4626, 0.2909, 1.2399, 0.8285, 1.0367, 0.2062, 0.8789, 0.5872];
    private static readonly double[] Nuc256Rate9 = [0.0899, 0.1337, 0.091, 0.1377, 0.0873, 0.3862, 0.0883, 0.3873, 0.1115, 0.1442, 0.1135, 0.1472, 0.2067, 0.3591, 0.1975, 0.3621, 0.1048, 0.7533, 0.177, 0.7412, 0.1022, 0.5904, 0.1191, 0.589, 0.4264, 0.623, 0.365, 0.6689, 0.3254, 0.5153, 0.2959, 0.5302, 0.3256, 0.0768, 0.3266, 0.087, 0.4721, 0.0994, 0.4721, 0.1206, 0.2927, 0.1267, 0.2947, 0.1296, 0.3823, 0.2592, 0.3944, 0.2521, 0.7755, 0.1118, 0.7513, 0.2154, 0.6591, 0.1033, 0.6446, 0.1737, 0.5906, 0.493, 0.6538, 0.4155, 0.4981, 0.3921, 0.5373, 0.3586, 0.163, 1.6621, 0.472, 1.5898, 0.1268, 1.3488, 0.3752, 1.2961, 1.0398, 1.2991, 0.7733, 1.4772, 0.838, 1.0552, 0.6242, 1.2081, 0.1103, 0.9397, 0.2415, 0.9155, 0.1118, 1.1163, 0.3079, 1.0866, 0.5647, 0.7638, 0.4385, 0.8433, 0.6846, 0.8841, 0.5165, 1.0034, 1.6489, 0.163, 1.5848, 0.4983, 1.3437, 0.1389, 1.285, 0.4025, 1.2728, 1.0661, 1.4509, 0.7925, 1.0249, 0.8794, 1.1758, 0.6545, 0.9629, 0.1113, 0.9226, 0.2849, 1.1062, 0.1118, 1.0674, 0.3393, 0.7234, 0.6223, 0.8211, 0.486, 0.8457, 0.726, 0.964, 0.5518];
    private static readonly double[] Nuc256Rate13 = [1.2412, 1.0688, 1.2668, 0.8034, 0.986, 1.1758, 1.0365, 0.9065, 1.2111, 0.5135, 1.4187, 0.6066, 1.0103, 0.4879, 1.038, 0.6906, 0.6963, 1.3442, 0.7089, 1.1122, 0.1256, 1.4745, 0.8331, 0.9455, 0.6615, 0.6012, 0.6894, 0.7594, 0.8373, 0.5633, 0.8552, 0.741, 1.2666, 0.1027, 1.4915, 0.1198, 1.0766, 0.0945, 0.9007, 0.0848, 1.2454, 0.3064, 1.4646, 0.36, 1.057, 0.2995, 0.914, 0.253, 0.5461, 0.0679, 0.5681, 0.1947, 0.6874, 0.0537, 0.7375, 0.1492, 0.629, 0.4553, 0.6007, 0.3177, 0.7885, 0.4231, 0.7627, 0.2849, 0.0816, 1.1632, 0.083, 0.9813, 0.2528, 1.2315, 0.2502, 1.01, 0.0732, 0.6827, 0.0811, 0.8293, 0.2159, 0.6673, 0.2359, 0.8283, 0.4302, 1.4458, 0.5852, 0.968, 0.4528, 1.2074, 0.4167, 1.0099, 0.5035, 0.6307, 0.5359, 0.7954, 0.358, 0.6532, 0.3841, 0.8207, 0.0576, 0.0745, 0.0581, 0.2241, 0.172, 0.0742, 0.1753, 0.2222, 0.0652, 0.5269, 0.0611, 0.3767, 0.1972, 0.5178, 0.1836, 0.3695, 0.4145, 0.0709, 0.4266, 0.21, 0.2912, 0.073, 0.2982, 0.2177, 0.4766, 0.4821, 0.4497, 0.3448, 0.3334, 0.5025, 0.3125, 0.3601];

    private static readonly ConcurrentDictionary<int, Complex[]> Constellations = new();

    /// <summary>The constellation for an L1 FEC mode, indexed by the cell's bits read MSB first.</summary>
    public static Complex[] Constellation(int mode) => Constellations.GetOrAdd(mode, m =>
    {
        if (m <= 3)
        {
            double a = 1 / Math.Sqrt(2);
            return [new(a, a), new(-a, a), new(a, -a), new(-a, -a)];
        }
        var w = m switch { 4 => Nuc16Rate8, 5 => Nuc64Rate9, 6 => Nuc256Rate9, _ => Nuc256Rate13 };
        int b = w.Length / 2;
        var x = new Complex[4 * b];
        for (int i = 0; i < b; i++)
        {
            var p = new Complex(w[2 * i], w[(2 * i) + 1]);
            x[i] = p;
            x[b + i] = -Complex.Conjugate(p);
            x[(2 * b) + i] = Complex.Conjugate(p);
            x[(3 * b) + i] = -p;
        }
        return x;
    });

    /// <summary>Block interleave into η columns, read row by row, rotate (η &gt; 2) and map.</summary>
    public static Complex[] Map(byte[] bits, int eta, int mode)
    {
        var points = Constellation(mode);
        int rows = bits.Length / eta;
        var cells = new Complex[rows];
        for (int r = 0; r < rows; r++)
        {
            int label = 0;
            for (int k = 0; k < eta; k++)
            {
                int column = eta > 2 ? (r + k) % eta : k;
                label = (label << 1) | bits[(column * rows) + r];
            }
            cells[r] = points[label];
        }
        return cells;
    }

    /// <summary>Max-log LLRs (positive for 0) of the transmitted bits, in transmitted order.</summary>
    public static float[] Demap(ReadOnlySpan<Complex> cells, ReadOnlySpan<float> weights, int eta, int mode)
    {
        var points = Constellation(mode);
        int rows = cells.Length;
        var llr = new float[rows * eta];
        var distance = new double[points.Length];
        for (int r = 0; r < rows; r++)
        {
            for (int p = 0; p < points.Length; p++)
            {
                var d = cells[r] - points[p];
                distance[p] = (d.Real * d.Real) + (d.Imaginary * d.Imaginary);
            }
            for (int k = 0; k < eta; k++)
            {
                double zero = double.MaxValue, one = double.MaxValue;
                int bit = eta - 1 - k;
                for (int p = 0; p < points.Length; p++)
                {
                    if (((p >> bit) & 1) == 0) zero = Math.Min(zero, distance[p]);
                    else one = Math.Min(one, distance[p]);
                }
                int column = eta > 2 ? (r + k) % eta : k;
                llr[(column * rows) + r] = (float)(weights[r] * (one - zero));
            }
        }
        return llr;
    }
}
