namespace FlexDecoder.Modes.Ft8;

/// <summary>
/// FT8 channel coding: 77 message bits + CRC-14 (on the message zero-extended to 82 bits)
/// = 91 bits, LDPC (174,91) parity, then 58 data symbols of 3 Gray-coded bits between three
/// 7×7 Costas arrays, 79 tones of 6.25 Hz spacing.
/// </summary>
public static class Ft8Codec
{
    public const int Symbols = 79;
    public const int DataSymbols = 58;
    public const int CodeBits = 174;
    public const int PayloadBits = 91;
    public const int ParityBits = 83;
    public const double SymbolSeconds = 0.16;
    public const double ToneSpacingHz = 6.25;
    public const double SlotSeconds = 15;

    /// <summary>Signals start this long after the UTC slot boundary.</summary>
    public const double StartSeconds = 0.5;

    private const int CrcPolynomial = 0x2757;

    /// <summary>Symbol index of each of the three Costas arrays.</summary>
    public static readonly int[] SyncStarts = [0, 36, 72];

    private static readonly bool[][] GeneratorBits = [.. Ft8Tables.Generator.Select(row => Enumerable.Range(0, PayloadBits).Select(i => ((row[i / 8] >> (7 - (i % 8))) & 1) != 0).ToArray())];

    /// <summary>0-based codeword bits of each parity check.</summary>
    internal static readonly int[][] Checks = [.. Ft8Tables.Checks.Select(c => c.Select(i => i - 1).ToArray())];

    /// <summary>Checks each codeword bit takes part in.</summary>
    internal static readonly int[][] BitChecks = [.. Enumerable.Range(0, CodeBits).Select(n => Enumerable.Range(0, ParityBits).Where(m => Checks[m].Contains(n)).ToArray())];

    /// <summary>CRC-14 of the first <paramref name="count"/> bits (MSB first, initial 0).</summary>
    public static int Crc14(ReadOnlySpan<bool> bits, int count)
    {
        var remainder = 0;
        for (var i = 0; i < count; i++)
        {
            var top = ((remainder >> 13) & 1) ^ (i < bits.Length && bits[i] ? 1 : 0);
            remainder = (remainder << 1) & 0x3FFF;
            if (top != 0)
            {
                remainder ^= CrcPolynomial;
            }
        }

        return remainder;
    }

    /// <summary>The 91 payload bits: the message and its CRC.</summary>
    public static bool[] AddCrc(bool[] message77)
    {
        var a91 = new bool[PayloadBits];
        Array.Copy(message77, a91, Ft8Message.Bits);
        var crc = Crc14(a91, 82);
        for (var i = 0; i < 14; i++)
        {
            a91[77 + i] = ((crc >> (13 - i)) & 1) != 0;
        }

        return a91;
    }

    /// <summary>Whether the 91 decoded payload bits carry a correct CRC.</summary>
    public static bool CrcOk(ReadOnlySpan<bool> a91)
    {
        var zeroed = new bool[82];
        a91[..77].CopyTo(zeroed);
        var crc = 0;
        for (var i = 0; i < 14; i++)
        {
            crc = (crc << 1) | (a91[77 + i] ? 1 : 0);
        }

        return Crc14(zeroed, 82) == crc;
    }

    /// <summary>The 174-bit codeword of 91 payload bits.</summary>
    public static bool[] Encode174(bool[] a91)
    {
        var cw = new bool[CodeBits];
        Array.Copy(a91, cw, PayloadBits);
        for (var m = 0; m < ParityBits; m++)
        {
            var p = false;
            var row = GeneratorBits[m];
            for (var i = 0; i < PayloadBits; i++)
            {
                p ^= row[i] & a91[i];
            }

            cw[PayloadBits + m] = p;
        }

        return cw;
    }

    /// <summary>The 79 tones (0–7) of a 77-bit message.</summary>
    public static int[] Tones(bool[] message77) => FtxProtocol.Ft8.Tones(message77);

    /// <summary>Channel symbol index of data symbol <paramref name="d"/> (0–57).</summary>
    public static int DataSymbolIndex(int d) => FtxProtocol.Ft8.DataSymbolIndex(d);

    /// <summary>
    /// Belief-propagation (sum-product) decoding. <paramref name="llr"/>: log(P(bit = 1) / P(bit = 0))
    /// per codeword bit. Returns the number of parity checks that failed (0: a codeword).
    /// </summary>
    public static int DecodeLdpc(ReadOnlySpan<float> llr, bool[] codeword, int iterations = 50)
    {
        // Work with L = log(P0 / P1): positive means 0.
        var prior = new double[CodeBits];
        for (var n = 0; n < CodeBits; n++)
        {
            prior[n] = -llr[n];
        }

        // Messages check → bit, per (check, position in check).
        var toBit = new double[ParityBits][];
        for (var m = 0; m < ParityBits; m++)
        {
            toBit[m] = new double[Checks[m].Length];
        }

        var total = (double[])prior.Clone();
        var best = int.MaxValue;
        var bestAt = 0;
        var bestWord = new bool[CodeBits];
        for (var iteration = 0; iteration <= iterations; iteration++)
        {
            for (var n = 0; n < CodeBits; n++)
            {
                codeword[n] = total[n] < 0;
            }

            var errors = 0;
            for (var m = 0; m < ParityBits; m++)
            {
                var parity = false;
                foreach (var n in Checks[m])
                {
                    parity ^= codeword[n];
                }

                if (parity)
                {
                    errors++;
                }
            }

            if (errors < best)
            {
                best = errors;
                bestAt = iteration;
                Array.Copy(codeword, bestWord, CodeBits);
            }

            // Stop when it is no longer getting closer: most candidates are noise.
            if (errors == 0 || iteration == iterations || iteration - bestAt >= 10)
            {
                break;
            }

            // Check nodes: tanh rule on the bit totals less what each check sent last time.
            for (var m = 0; m < ParityBits; m++)
            {
                var bits = Checks[m];
                Span<double> t = stackalloc double[bits.Length];
                for (var k = 0; k < bits.Length; k++)
                {
                    t[k] = Math.Tanh(Math.Clamp(total[bits[k]] - toBit[m][k], -40, 40) / 2);
                }

                for (var k = 0; k < bits.Length; k++)
                {
                    var product = 1.0;
                    for (var j = 0; j < bits.Length; j++)
                    {
                        if (j != k)
                        {
                            product *= t[j];
                        }
                    }

                    product = Math.Clamp(product, -0.999999, 0.999999);
                    toBit[m][k] = 2 * Math.Atanh(product);
                }
            }

            // Bit nodes.
            Array.Copy(prior, total, CodeBits);
            for (var m = 0; m < ParityBits; m++)
            {
                var bits = Checks[m];
                for (var k = 0; k < bits.Length; k++)
                {
                    total[bits[k]] += toBit[m][k];
                }
            }
        }

        Array.Copy(bestWord, codeword, CodeBits);
        return best;
    }
}
