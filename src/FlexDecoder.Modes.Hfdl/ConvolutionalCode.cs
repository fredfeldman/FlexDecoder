using System.Numerics;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Rate-1/2, K=7 convolutional code with generators 133 and 171 (octal), G1's chip first,
/// encoder starting in state 0. Decoded with a soft-decision Viterbi.
/// </summary>
internal static class ConvolutionalCode
{
    // Newest bit in the LSB of a 7-bit register; these are 133 and 171 octal bit-reversed.
    private const int G1 = 0x6D;
    private const int G2 = 0x4F;

    public static byte[] Encode(ReadOnlySpan<byte> bits)
    {
        var chips = new byte[bits.Length * 2];
        var state = 0;
        for (var i = 0; i < bits.Length; i++)
        {
            state = ((state << 1) | bits[i]) & 0x7F;
            chips[2 * i] = Parity(state & G1);
            chips[(2 * i) + 1] = Parity(state & G2);
        }

        return chips;
    }

    /// <summary>Decodes soft chips (positive = 0, larger = surer) into <paramref name="bitCount"/> bits.</summary>
    public static byte[] Decode(ReadOnlySpan<float> soft, int bitCount)
    {
        if (soft.Length < 2 * bitCount)
        {
            throw new ArgumentException("Not enough soft chips.", nameof(soft));
        }

        const int states = 64;
        var metric = new float[states];
        var next = new float[states];
        Array.Fill(metric, float.NegativeInfinity);
        metric[0] = 0;
        var decisions = new byte[bitCount * states]; // previous state's top bit per new state

        for (var t = 0; t < bitCount; t++)
        {
            var y1 = soft[2 * t];
            var y2 = soft[(2 * t) + 1];
            Array.Fill(next, float.NegativeInfinity);
            for (var ns = 0; ns < states; ns++)
            {
                // New state ns = (old << 1 | bit) & 63: bit = ns & 1, old = (ns >> 1) | (top << 5).
                var bit = ns & 1;
                for (var top = 0; top < 2; top++)
                {
                    var old = (ns >> 1) | (top << 5);
                    var m0 = metric[old];
                    if (float.IsNegativeInfinity(m0))
                    {
                        continue;
                    }

                    var reg = (old << 1) | bit;
                    var m = m0 + (Parity(reg & G1) == 1 ? -y1 : y1) + (Parity(reg & G2) == 1 ? -y2 : y2);
                    if (m > next[ns])
                    {
                        next[ns] = m;
                        decisions[(t * states) + ns] = (byte)top;
                    }
                }
            }

            (metric, next) = (next, metric);
        }

        var best = 0;
        for (var s = 1; s < states; s++)
        {
            if (metric[s] > metric[best])
            {
                best = s;
            }
        }

        var bits = new byte[bitCount];
        var state = best;
        for (var t = bitCount - 1; t >= 0; t--)
        {
            bits[t] = (byte)(state & 1);
            state = (state >> 1) | (decisions[(t * states) + state] << 5);
        }

        return bits;
    }

    private static byte Parity(int v) => (byte)(BitOperations.PopCount((uint)v) & 1);
}
