namespace FlexDecoder.Modes.Wspr;

/// <summary>
/// Sequential (Fano) decoding of the WSPR K = 32 rate-½ code, from the textbook algorithm
/// (R. M. Fano, 1963, as described by Lin and Costello): walk the code tree, moving forward
/// while the path metric stays above a running threshold, backing up to try the second
/// branch, and lowering the threshold by <c>delta</c> when no path clears it. The Fano metric
/// of a code bit is log2(2·p(bit | received)) − R, so a correct path gains on average and a
/// wrong one falls away.
/// </summary>
public static class FanoDecoder
{
    private const double Rate = 0.5;

    /// <param name="llr">162 log-likelihood ratios in source (de-interleaved) order; positive favours 1.</param>
    /// <param name="maxCyclesPerBit">Effort limit: forward and backward moves per input bit.</param>
    /// <returns>The 50 message bits and the path metric, or null when the limit is reached.</returns>
    public static (byte[] Bits, double Metric)? Decode(ReadOnlySpan<double> llr, double delta = 4, int maxCyclesPerBit = 3000)
    {
        const int n = WsprCodec.InputBits;

        // Metric of each code bit taking 0 or 1.
        var m0 = new double[WsprCodec.Symbols];
        var m1 = new double[WsprCodec.Symbols];
        for (var i = 0; i < WsprCodec.Symbols; i++)
        {
            var l = Math.Clamp(llr[i], -40, 40);

            // log2(2·p) with p(1) = 1 / (1 + e^-l), computed stably.
            m1[i] = 1 - (Softplus(-l) / Math.Log(2)) - Rate;
            m0[i] = 1 - (Softplus(l) / Math.Log(2)) - Rate;
        }

        var reg = new uint[n + 1];
        var path = new byte[n];                 // input bit chosen at each depth
        var metric = new double[n + 1];
        var branch = new int[n + 1];            // 0: best branch taken, 1: second
        var best = new byte[n + 1];             // input bit of the best branch at each depth
        var bm = new double[n + 1, 2];          // [depth, 0 = best, 1 = second] branch metrics

        void Branches(int i)
        {
            var r0 = reg[i] << 1;
            var r1 = r0 | 1;
            var g0 = Metric(r0, i);
            if (i >= WsprCodec.MessageBits)
            {
                // Tail: only zeros.
                best[i] = 0;
                bm[i, 0] = g0;
                bm[i, 1] = double.NegativeInfinity;
                return;
            }

            var g1 = Metric(r1, i);
            if (g1 > g0)
            {
                best[i] = 1;
                bm[i, 0] = g1;
                bm[i, 1] = g0;
            }
            else
            {
                best[i] = 0;
                bm[i, 0] = g0;
                bm[i, 1] = g1;
            }
        }

        double Metric(uint r, int i)
        {
            var a = WsprCodec.Parity(r & WsprCodec.Poly0);
            var b = WsprCodec.Parity(r & WsprCodec.Poly1);
            return (a == 1 ? m1[2 * i] : m0[2 * i]) + (b == 1 ? m1[(2 * i) + 1] : m0[(2 * i) + 1]);
        }

        var depth = 0;
        double threshold = 0;
        metric[0] = 0;
        reg[0] = 0;
        branch[0] = 0;
        Branches(0);
        long cycles = 0;
        var limit = (long)maxCyclesPerBit * n;

        while (++cycles < limit)
        {
            var next = metric[depth] + bm[depth, branch[depth]];
            if (next >= threshold)
            {
                // Forward.
                var bit = branch[depth] == 0 ? best[depth] : (byte)(1 - best[depth]);
                var firstVisit = metric[depth] < threshold + delta;
                path[depth] = bit;
                reg[depth + 1] = (reg[depth] << 1) | bit;
                metric[depth + 1] = next;
                depth++;
                if (depth == n)
                {
                    return (path[..WsprCodec.MessageBits], metric[n]);
                }

                if (firstVisit)
                {
                    while (next >= threshold + delta)
                    {
                        threshold += delta;
                    }
                }

                branch[depth] = 0;
                Branches(depth);
                continue;
            }

            // Back: up the tree until a second branch can be tried, or lower the threshold.
            while (true)
            {
                if (depth == 0 || metric[depth - 1] < threshold)
                {
                    threshold -= delta;
                    branch[depth] = 0;
                    break;
                }

                depth--;
                if (branch[depth] == 0 && depth < WsprCodec.MessageBits)
                {
                    branch[depth] = 1;
                    break;
                }
            }
        }

        return null;
    }

    private static double Softplus(double x) => x > 30 ? x : Math.Log(1 + Math.Exp(x));
}
