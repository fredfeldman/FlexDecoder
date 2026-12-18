using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// The 3G burst waveforms' convolutional codes (C.5.1.3.3, C.5.1.4.3, C.5.1.6.3): each output's
/// taps as a mask over the register, newest bit in the LSB.
/// </summary>
internal static class Ale3GCodes
{
    /// <summary>Tail-biting encoding: the register starts holding the payload's last K−1 bits.</summary>
    public static byte[] EncodeTailBiting(ReadOnlySpan<byte> payload, IReadOnlyList<int> masks)
    {
        var k = Constraint(masks);
        var n = payload.Length;
        var state = 0;
        for (var i = n - (k - 1); i < n; i++)
        {
            state = (state << 1) | payload[i];
        }

        var chips = new byte[masks.Count * n];
        for (var i = 0; i < n; i++)
        {
            state = ((state << 1) | payload[i]) & ((1 << k) - 1);
            for (var j = 0; j < masks.Count; j++)
            {
                chips[(masks.Count * i) + j] = Parity(state & masks[j]);
            }
        }

        return chips;
    }

    /// <summary>Encoding from the zero state (BW3), every output in turn per bit.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> bits, IReadOnlyList<int> masks)
    {
        var k = Constraint(masks);
        var chips = new byte[masks.Count * bits.Length];
        var state = 0;
        for (var i = 0; i < bits.Length; i++)
        {
            state = ((state << 1) | bits[i]) & ((1 << k) - 1);
            for (var j = 0; j < masks.Count; j++)
            {
                chips[(masks.Count * i) + j] = Parity(state & masks[j]);
            }
        }

        return chips;
    }

    /// <summary>
    /// Soft Viterbi decoding of a tail-biting block (chips positive = 0): run through three
    /// times from every state at once, the middle pass read back.
    /// </summary>
    public static byte[] DecodeTailBiting(ReadOnlySpan<float> soft, IReadOnlyList<int> masks)
    {
        var k = Constraint(masks);
        var rate = masks.Count;
        var states = 1 << (k - 1);
        var n = soft.Length / rate;
        var steps = 3 * n;
        var metric = new float[states];
        var next = new float[states];
        var decisions = new byte[steps][];
        var expected = new float[1 << k];
        for (var t = 0; t < steps; t++)
        {
            var at = rate * (t % n);
            for (var reg = 0; reg < expected.Length; reg++)
            {
                var m = 0f;
                for (var j = 0; j < rate; j++)
                {
                    m += Parity(reg & masks[j]) == 0 ? soft[at + j] : -soft[at + j];
                }

                expected[reg] = m;
            }

            var d = decisions[t] = new byte[states];
            for (var ns = 0; ns < states; ns++)
            {
                var bit = ns & 1;
                var best = float.NegativeInfinity;
                for (var oldest = 0; oldest < 2; oldest++)
                {
                    var ps = (ns >> 1) | (oldest << (k - 2));
                    var m = metric[ps] + expected[(ps << 1) | bit];
                    if (m > best)
                    {
                        best = m;
                        d[ns] = (byte)oldest;
                    }
                }

                next[ns] = best;
            }

            (metric, next) = (next, metric);
        }

        var state = 0;
        for (var s = 1; s < states; s++)
        {
            if (metric[s] > metric[state])
            {
                state = s;
            }
        }

        var bits = new byte[steps];
        for (var t = steps - 1; t >= 0; t--)
        {
            bits[t] = (byte)(state & 1);
            state = (state >> 1) | (decisions[t][state] << (k - 2));
        }

        return bits[n..(2 * n)];
    }

    /// <summary>
    /// The input of one output stream alone (rate 1: BW3 sends one encoded block per forward
    /// transmission), from the zero state: each bit is the chip with the older taps' bits added
    /// back. One wrong chip spoils everything after it, which the packet's CRC then catches.
    /// </summary>
    public static byte[] Invert(ReadOnlySpan<byte> chips, int mask)
    {
        var bits = new byte[chips.Length];
        var history = 0; // previous bits, newest in bit 0
        for (var i = 0; i < chips.Length; i++)
        {
            var b = chips[i] ^ Parity((history << 1) & mask);
            bits[i] = (byte)b;
            history = (history << 1) | b;
        }

        return bits;
    }

    public static byte Parity(int v) => (byte)(BitOperations.PopCount((uint)v) & 1);

    private static int Constraint(IReadOnlyList<int> masks) => 32 - BitOperations.LeadingZeroCount((uint)masks.Max());
}
