namespace FlexDecoder.Modes.Vdl2;

/// <summary>
/// The VDL Mode 2 outer code: RS(255,249) over GF(256), field polynomial 0x187, first
/// consecutive root α^120, primitive element α (the libfec convention). A codeword is 255
/// symbols, highest degree first: 249 data then 6 parity. Decodes errors and erasures
/// (2·errors + erasures ≤ 6).
/// </summary>
internal static class ReedSolomon
{
    public const int N = 255;
    public const int K = 249;
    public const int Parity = N - K;
    private const int Fcr = 120;

    private static readonly byte[] Exp = new byte[512];
    private static readonly int[] Log = new int[256];
    private static readonly byte[] Generator; // highest degree first, monic, Parity + 1 terms

    static ReedSolomon()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = i;
            x <<= 1;
            if ((x & 0x100) != 0)
            {
                x ^= 0x187;
            }
        }

        for (var i = 255; i < 512; i++)
        {
            Exp[i] = Exp[i - 255];
        }

        // g(x) = Π (x − α^(Fcr+i)), i = 0..Parity−1
        byte[] g = [1];
        for (var i = 0; i < Parity; i++)
        {
            var root = Exp[(Fcr + i) % 255];
            var next = new byte[g.Length + 1];
            for (var j = 0; j < g.Length; j++)
            {
                next[j] ^= g[j];
                next[j + 1] ^= Mul(g[j], root);
            }

            g = next;
        }

        Generator = g;
    }

    public static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

    private static byte Div(byte a, byte b) => a == 0 ? (byte)0 : Exp[(Log[a] - Log[b] + 255) % 255];

    private static byte Pow(byte a, int n) => a == 0 ? (byte)(n == 0 ? 1 : 0) : Exp[(int)((long)Log[a] * n % 255 + 255) % 255];

    /// <summary>The 6 parity symbols for 249 data symbols.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> data)
    {
        if (data.Length != K)
        {
            throw new ArgumentException($"RS(255,249) encodes {K} symbols.", nameof(data));
        }

        var reg = new byte[Parity];
        foreach (var d in data)
        {
            var feedback = (byte)(d ^ reg[0]);
            for (var j = 0; j < Parity - 1; j++)
            {
                reg[j] = (byte)(reg[j + 1] ^ Mul(feedback, Generator[j + 1]));
            }

            reg[Parity - 1] = Mul(feedback, Generator[Parity]);
        }

        return reg;
    }

    public static byte[] Syndromes(ReadOnlySpan<byte> codeword)
    {
        var s = new byte[Parity];
        for (var i = 0; i < Parity; i++)
        {
            var x = Exp[(Fcr + i) % 255];
            byte y = 0;
            foreach (var c in codeword)
            {
                y = (byte)(Mul(y, x) ^ c);
            }

            s[i] = y;
        }

        return s;
    }

    /// <summary>
    /// Corrects <paramref name="codeword"/> (255 symbols) in place. Returns the number of symbols
    /// changed, or −1 if it cannot be corrected.
    /// </summary>
    /// <param name="erasures">Positions known to be unreliable (set to 0 before decoding).</param>
    public static int Decode(Span<byte> codeword, ReadOnlySpan<int> erasures = default)
    {
        if (codeword.Length != N)
        {
            throw new ArgumentException($"RS(255,249) decodes {N} symbols.", nameof(codeword));
        }

        if (erasures.Length > Parity)
        {
            return -1;
        }

        foreach (var p in erasures)
        {
            codeword[p] = 0;
        }

        var s = Syndromes(codeword);
        if (s.All(v => v == 0))
        {
            return 0;
        }

        // Erasure locator Λ(x) = Π (1 + X x), X = α^(N−1−p); polynomials here are lowest degree first.
        var lambda = new List<byte> { 1 };
        foreach (var p in erasures)
        {
            lambda = PolyMul(lambda, [1, Exp[(N - 1 - p) % 255]]);
        }

        // Berlekamp–Massey, started from the erasure locator.
        var e = erasures.Length;
        var b = new List<byte>(lambda);
        var l = e;
        for (var r = e; r < Parity; r++)
        {
            byte d = 0;
            for (var j = 0; j < lambda.Count; j++)
            {
                if (r - j >= 0)
                {
                    d ^= Mul(lambda[j], s[r - j]);
                }
            }

            b.Insert(0, 0);
            if (d != 0)
            {
                var t = new List<byte>(lambda);
                while (t.Count < b.Count)
                {
                    t.Add(0);
                }

                for (var j = 0; j < b.Count; j++)
                {
                    t[j] ^= Mul(d, b[j]);
                }

                if (2 * l <= r + e)
                {
                    l = r + 1 - l + e;
                    b = [.. lambda.Select(c => Div(c, d))];
                }

                lambda = t;
            }
        }

        while (lambda.Count > 1 && lambda[^1] == 0)
        {
            lambda.RemoveAt(lambda.Count - 1);
        }

        var errors = lambda.Count - 1;
        if ((2 * (errors - e)) + e > Parity)
        {
            return -1;
        }

        // Chien search: Λ(X⁻¹) = 0 at each error position.
        var positions = new List<int>();
        for (var i = 0; i < N; i++)
        {
            var xInv = Exp[(255 - ((N - 1 - i) % 255)) % 255];
            if (Eval(lambda, xInv) == 0)
            {
                positions.Add(i);
            }
        }

        if (positions.Count != errors)
        {
            return -1;
        }

        // Forney: Ω = S·Λ mod x^Parity; e = X^(1−Fcr) Ω(X⁻¹) / Λ'(X⁻¹).
        var omega = new byte[Parity];
        for (var i = 0; i < Parity; i++)
        {
            for (var j = 0; j < lambda.Count && j <= i; j++)
            {
                omega[i] ^= Mul(lambda[j], s[i - j]);
            }
        }

        var derivative = new List<byte>();
        for (var j = 1; j < lambda.Count; j++)
        {
            derivative.Add(j % 2 == 1 ? lambda[j] : (byte)0);
        }

        foreach (var p in positions)
        {
            var x = Exp[(N - 1 - p) % 255];
            var xInv = Div(1, x);
            var num = Eval(omega, xInv);
            var den = Eval(derivative, xInv);
            if (den == 0)
            {
                return -1;
            }

            codeword[p] ^= Mul(Pow(x, 1 - Fcr), Div(num, den));
        }

        return Syndromes(codeword).All(v => v == 0) ? positions.Count : -1;
    }

    private static byte Eval(IReadOnlyList<byte> lowFirst, byte x)
    {
        byte y = 0;
        for (var i = lowFirst.Count - 1; i >= 0; i--)
        {
            y = (byte)(Mul(y, x) ^ lowFirst[i]);
        }

        return y;
    }

    private static List<byte> PolyMul(List<byte> p, byte[] q)
    {
        var r = new List<byte>(new byte[p.Count + q.Length - 1]);
        for (var i = 0; i < p.Count; i++)
        {
            for (var j = 0; j < q.Length; j++)
            {
                r[i + j] ^= Mul(p[i], q[j]);
            }
        }

        return r;
    }
}
