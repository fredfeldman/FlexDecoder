using System.Numerics;

namespace FlexDecoder.Modes.Ale;

/// <summary>
/// Extended Golay (24,12) code in systematic form: a codeword is 12 data bits followed by
/// 12 check bits, check = data × P over GF(2). Corrects any 3 bit errors and detects 4.
/// </summary>
/// <remarks>Bit 11 of a 12-bit value is the first (most significant) bit; bit 23 of a codeword is its first bit.</remarks>
internal sealed class Golay24
{
    private readonly int[] _parityRows;   // _parityRows[i]: check bits contributed by data bit i (bit 11 = first)
    private readonly int[] _errorBySyndrome = new int[4096];

    /// <param name="parityRows">
    /// The 12 rows of P, first data bit first; each row is 12 bits with the first check bit in bit 11.
    /// </param>
    public Golay24(IReadOnlyList<int> parityRows)
    {
        if (parityRows.Count != 12 || parityRows.Any(r => r is < 0 or > 0xFFF))
        {
            throw new ArgumentException("P must have 12 rows of 12 bits.", nameof(parityRows));
        }

        _parityRows = [.. parityRows];
        Array.Fill(_errorBySyndrome, -1);

        // Syndrome table for every error pattern of weight 0..3. In a perfect-like code these
        // syndromes are all distinct; a collision would mean P is not a Golay matrix.
        foreach (var pattern in ErrorPatterns())
        {
            var syndrome = Syndrome(pattern);
            if (_errorBySyndrome[syndrome] != -1)
            {
                throw new ArgumentException("P does not give a 3-error-correcting code.", nameof(parityRows));
            }

            _errorBySyndrome[syndrome] = pattern;
        }
    }

    /// <summary>Encodes 12 data bits into a 24-bit codeword (data in bits 23..12, check in bits 11..0).</summary>
    public int Encode(int data)
    {
        data &= 0xFFF;
        return (data << 12) | Check(data);
    }

    /// <summary>Decodes a 24-bit codeword. Returns false when it has more errors than can be corrected.</summary>
    /// <param name="corrected">Number of bit errors corrected (0–3).</param>
    public bool TryDecode(int codeword, out int data, out int corrected)
    {
        codeword &= 0xFFFFFF;
        var error = _errorBySyndrome[Syndrome(codeword)];
        if (error < 0)
        {
            data = 0;
            corrected = 0;
            return false;
        }

        var fixedWord = codeword ^ error;
        data = fixedWord >> 12;
        corrected = BitOperations.PopCount((uint)error);
        return true;
    }

    private int Check(int data)
    {
        var check = 0;
        for (var i = 0; i < 12; i++)
        {
            if ((data & (1 << (11 - i))) != 0)
            {
                check ^= _parityRows[i];
            }
        }

        return check;
    }

    private int Syndrome(int codeword) => Check(codeword >> 12) ^ (codeword & 0xFFF);

    private static IEnumerable<int> ErrorPatterns()
    {
        yield return 0;
        for (var a = 0; a < 24; a++)
        {
            yield return 1 << a;
            for (var b = a + 1; b < 24; b++)
            {
                yield return (1 << a) | (1 << b);
                for (var c = b + 1; c < 24; c++)
                {
                    yield return (1 << a) | (1 << b) | (1 << c);
                }
            }
        }
    }
}
