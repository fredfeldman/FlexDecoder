using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// STANAG 4285's rate-½, K=7 code: T1 = x⁶+x⁴+x³+x+1 (133 octal), T2 = x⁶+x⁵+x⁴+x³+1 (171
/// octal), T1 first; the encoder starts in state 0. The same code as HFDL's.
/// </summary>
internal static class ConvolutionalCode
{
    // Newest bit in the LSB of a 7-bit register: 133 and 171 octal bit-reversed.
    internal const int G1 = 0x6D;
    internal const int G2 = 0x4F;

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

    internal static byte Parity(int v) => (byte)(BitOperations.PopCount((uint)v) & 1);
}

/// <summary>
/// Soft-decision Viterbi for <see cref="ConvolutionalCode"/> that runs without end: each pair of
/// soft chips (positive = 0, 0 = erased) in gives the bit decided <see cref="Depth"/> pairs
/// earlier out. It also re-encodes what it decided and counts how often the chips' signs
/// disagree: low for the right code, rate and interleaver, near 50 % (well above 20 %) for noise
/// or a wrong guess.
/// </summary>
internal sealed class StreamingViterbi
{
    public const int Depth = 96;
    private const int States = 64;

    private readonly float[] _metric = new float[States];
    private readonly float[] _next = new float[States];
    private readonly byte[][] _decisions = new byte[Depth + 1][];
    private readonly (float A, float B)[] _chips = new (float, float)[Depth + 1];
    private long _t;
    private int _encoder;

    public StreamingViterbi()
    {
        for (var i = 0; i < _decisions.Length; i++)
        {
            _decisions[i] = new byte[States];
        }

        Array.Fill(_metric, float.NegativeInfinity);
        _metric[0] = 0;
    }

    /// <summary>Non-erased chips compared with the re-encoded decisions.</summary>
    public long Compared { get; private set; }

    /// <summary>Of <see cref="Compared"/>, how many disagreed.</summary>
    public long Disagreed { get; private set; }

    /// <summary>Starts counting disagreement afresh.</summary>
    public void ResetCounts() => (Compared, Disagreed) = (0, 0);

    /// <summary>Adds a pair of soft chips; returns the bit decided <see cref="Depth"/> pairs ago (−1 until then).</summary>
    public int Push(float a, float b)
    {
        var slot = (int)(_t % _decisions.Length);
        var decisions = _decisions[slot];
        _chips[slot] = (a, b);
        Array.Fill(_next, float.NegativeInfinity);
        for (var ns = 0; ns < States; ns++)
        {
            var bit = ns & 1;
            for (var top = 0; top < 2; top++)
            {
                var old = (ns >> 1) | (top << 5);
                var m0 = _metric[old];
                if (float.IsNegativeInfinity(m0))
                {
                    continue;
                }

                var reg = (old << 1) | bit;
                var m = m0 + (ConvolutionalCode.Parity(reg & ConvolutionalCode.G1) == 1 ? -a : a)
                    + (ConvolutionalCode.Parity(reg & ConvolutionalCode.G2) == 1 ? -b : b);
                if (m > _next[ns])
                {
                    _next[ns] = m;
                    decisions[ns] = (byte)top;
                }
            }
        }

        // Keep the metrics bounded.
        var best = 0;
        for (var s = 1; s < States; s++)
        {
            if (_next[s] > _next[best])
            {
                best = s;
            }
        }

        var max = _next[best];
        for (var s = 0; s < States; s++)
        {
            _metric[s] = _next[s] - max;
        }

        _t++;
        if (_t <= Depth)
        {
            return -1;
        }

        // Trace back from the best state to the pair Depth steps ago.
        var state = best;
        for (var k = 0; k < Depth; k++)
        {
            var at = (int)((_t - 1 - k) % _decisions.Length);
            state = (state >> 1) | (_decisions[at][state] << 5);
        }

        var outSlot = (int)((_t - 1 - Depth) % _decisions.Length);
        var decided = state & 1;
        _encoder = ((_encoder << 1) | decided) & 0x7F;
        var (ca, cb) = _chips[outSlot];
        Count(ca, ConvolutionalCode.Parity(_encoder & ConvolutionalCode.G1));
        Count(cb, ConvolutionalCode.Parity(_encoder & ConvolutionalCode.G2));
        return decided;
    }

    private void Count(float soft, int chip)
    {
        if (soft == 0)
        {
            return;
        }

        Compared++;
        if ((soft < 0) != (chip == 1))
        {
            Disagreed++;
        }
    }
}
