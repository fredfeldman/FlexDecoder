using System.Numerics;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Equaliser for multipath: a symbol-spaced channel impulse response (CIR) estimated by least
/// squares from the known symbols, and a block MMSE estimate of each 30-symbol data block between
/// its two known probe blocks.
/// <para>
/// The CIR's span comes from the preamble, which is known end to end once the mode is (A, A, M1,
/// M2, T×9: 531 symbols). Each data block is then equalised with a CIR interpolated between
/// estimates centred on the probe blocks, each taken over several probe blocks (a probe block
/// gives only 16 − taps rows that see nothing but known symbols). Given the data symbols of an
/// earlier decode (re-encoded), every symbol is known and the CIR is estimated from all of them.
/// </para>
/// <para>
/// The soft output follows the flat decoder's scaling: the MMSE estimate d̂ = μ·d + w (var w = μ(1−μ))
/// is weighted by μ/var w, which for one tap is y·h*/σ².
/// </para>
/// </summary>
internal static class HfdlEqualiser
{
    private const int Sps = 4;

    /// <summary>Most taps the CIR may have: a probe block then gives 6 rows of known symbols.</summary>
    internal const int MaxTaps = 10;

    /// <summary>Taps either side of the sync point searched for energy in the preamble.</summary>
    private const int Reach = 7;

    /// <summary>Taps weaker than this fraction of the strongest are left out of the span.</summary>
    private const double TapFloor = 0.02;

    /// <summary>
    /// Soft chips for <paramref name="mode"/>'s data symbols (as <see cref="HfdlBurstDecoder"/>'s
    /// flat path makes them, descrambled), or null if the channel could not be estimated.
    /// <paramref name="data"/>: the transmitted data symbols from an earlier decode, to estimate
    /// the CIR from every symbol rather than just the probes.
    /// </summary>
    public static float[]? Soft(Complex[] z, int a1, HfdlMode mode, Complex[]? data, int probeBlocks = 5)
    {
        var count = HfdlPhy.PreambleSymbols + (mode.Frames * HfdlPhy.SymbolsPerFrame);
        var r = new Complex[count];
        for (var i = 0; i < count; i++)
        {
            var k = a1 + (Sps * i);
            r[i] = k >= 0 && k < z.Length ? z[k] : Complex.Zero;
        }

        var (x, known) = Reference(mode, data);
        if (Support(r, x, known) is not (var kMin, var length))
        {
            return null;
        }

        // CIR estimates, centred on the T×9 block and on each frame's probe block.
        var centres = new List<int>();
        var cirs = new List<Complex[]>();
        double residual = 0;
        var dof = 0;
        void Add(int centre, int half)
        {
            if (Estimate(r, x, known, kMin, length, centre, half) is (var h, var e, var rows) && rows > length)
            {
                centres.Add(centre);
                cirs.Add(h);
                residual += e;
                dof += rows - length;
            }
        }

        var tStart = HfdlPhy.PreambleSymbols - (HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols);
        Add((tStart + HfdlPhy.PreambleSymbols - 1) / 2, (HfdlPhy.PreambleSymbols - tStart) / 2);
        var half = data is null
            ? ((probeBlocks / 2) * HfdlPhy.SymbolsPerFrame) + (HfdlPhy.ProbeSymbols / 2)
            : HfdlPhy.SymbolsPerFrame;
        for (var f = 0; f < mode.Frames; f++)
        {
            Add(ProbeCentre(f), half);
        }

        if (centres.Count < 2 || dof <= 0)
        {
            return null;
        }

        var noise = Math.Max(residual / dof, 1e-12);
        var soft = new float[mode.Chips];
        var chip = 0;
        var dataIndex = 0;
        const int n = HfdlPhy.DataSymbolsPerFrame;
        var cir = new Complex[length];
        var segment = 0;
        for (var f = 0; f < mode.Frames; f++)
        {
            var s0 = HfdlPhy.PreambleSymbols + (f * HfdlPhy.SymbolsPerFrame);
            var lo = s0 + kMin;
            var rowsCount = n + length - 1;
            var hm = new Complex[rowsCount, n];
            var y = new Complex[rowsCount];
            for (var i = 0; i < rowsCount; i++)
            {
                var row = lo + i;
                segment = Interpolate(centres, cirs, row, segment, cir);
                var yv = row >= 0 && row < count ? r[row] : Complex.Zero;
                for (var t = 0; t < length; t++)
                {
                    var m = row - (kMin + t);
                    if (m >= s0 && m < s0 + n)
                    {
                        hm[i, m - s0] = cir[t];
                    }
                    else if (m >= 0 && m < count)
                    {
                        yv -= cir[t] * x[m]; // a known probe symbol either side
                    }
                }

                y[i] = yv;
            }

            var a = new Complex[n, n];
            var b = new Complex[n];
            for (var i = 0; i < n; i++)
            {
                for (var j = i; j < n; j++)
                {
                    var sum = Complex.Zero;
                    for (var k = 0; k < rowsCount; k++)
                    {
                        sum += Complex.Conjugate(hm[k, i]) * hm[k, j];
                    }

                    a[i, j] = sum;
                    a[j, i] = Complex.Conjugate(sum);
                }

                a[i, i] += noise;
                var rhs = Complex.Zero;
                for (var k = 0; k < rowsCount; k++)
                {
                    rhs += Complex.Conjugate(hm[k, i]) * y[k];
                }

                b[i] = rhs;
            }

            if (!Cholesky(a, n))
            {
                return null;
            }

            var d = Solve(a, b, n);
            var inverseDiagonal = InverseDiagonal(a, n);
            for (var i = 0; i < n; i++)
            {
                var mu = Math.Clamp(1 - (noise * inverseDiagonal[i]), 1e-6, 1 - 1e-6);
                var weighted = d[i] / (1 - mu);
                if (HfdlPhy.Scrambler[dataIndex % HfdlPhy.Scrambler.Length] == 1)
                {
                    weighted = -weighted;
                }

                HfdlBurstDecoder.Demap(weighted, mode.BitsPerSymbol, soft.AsSpan(chip, mode.BitsPerSymbol));
                chip += mode.BitsPerSymbol;
                dataIndex++;
            }
        }

        return soft;
    }

    private static int ProbeCentre(int frame) =>
        HfdlPhy.PreambleSymbols + (frame * HfdlPhy.SymbolsPerFrame) + HfdlPhy.DataSymbolsPerFrame + (HfdlPhy.ProbeSymbols / 2);

    /// <summary>The burst's symbols from the first A on, and which of them are known.</summary>
    private static (Complex[] X, bool[] Known) Reference(HfdlMode mode, Complex[]? data)
    {
        var count = HfdlPhy.PreambleSymbols + (mode.Frames * HfdlPhy.SymbolsPerFrame);
        var x = new Complex[count];
        var known = new bool[count];
        var shift = HfdlPhy.ShiftOf(mode);
        var s = 0;
        void Put(byte bit)
        {
            x[s] = HfdlPhy.Bpsk(bit);
            known[s++] = true;
        }

        for (var j = 0; j < HfdlPhy.SequenceLength; j++)
        {
            Put(HfdlPhy.A[j]);
        }

        for (var j = 0; j < HfdlPhy.SequenceLength; j++)
        {
            Put(HfdlPhy.A[j]);
        }

        for (var j = 0; j < HfdlPhy.SequenceLength + HfdlPhy.M2Length; j++)
        {
            Put(HfdlPhy.MShifted(shift, j % HfdlPhy.SequenceLength));
        }

        for (var j = 0; j < HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols; j++)
        {
            Put(HfdlPhy.T[j % HfdlPhy.ProbeSymbols]);
        }

        var dataIndex = 0;
        for (var f = 0; f < mode.Frames; f++)
        {
            for (var i = 0; i < HfdlPhy.DataSymbolsPerFrame; i++)
            {
                if (data is not null)
                {
                    x[s] = data[dataIndex];
                    known[s] = true;
                }

                s++;
                dataIndex++;
            }

            for (var j = 0; j < HfdlPhy.ProbeSymbols; j++)
            {
                Put(HfdlPhy.T[j]);
            }
        }

        return (x, known);
    }

    /// <summary>
    /// The CIR's span (first tap, number of taps) from a wide estimate over the preamble: from the
    /// first to the last tap above <see cref="TapFloor"/> of the strongest and clear of the
    /// estimate's own noise, at most <see cref="MaxTaps"/> (the strongest window of that many).
    /// </summary>
    private static (int KMin, int Length)? Support(Complex[] r, Complex[] x, bool[] known)
    {
        const int wide = (2 * Reach) + 1;
        var half = (HfdlPhy.PreambleSymbols / 2) - Reach;
        if (Estimate(r, x, known, -Reach, wide, HfdlPhy.PreambleSymbols / 2, half) is not (var h, var residual, var rows) || rows <= wide)
        {
            return null;
        }

        var power = h.Select(c => (c.Real * c.Real) + (c.Imaginary * c.Imaginary)).ToArray();
        var floor = Math.Max(TapFloor * power.Max(), 10 * residual / (rows - wide) / rows);
        var first = Array.FindIndex(power, p => p > floor);
        var last = Array.FindLastIndex(power, p => p > floor);
        if (first < 0)
        {
            return null;
        }

        if (last - first + 1 > MaxTaps)
        {
            var best = double.NegativeInfinity;
            for (var start = first; start + MaxTaps - 1 <= last; start++)
            {
                var energy = power.Skip(start).Take(MaxTaps).Sum();
                if (energy > best)
                {
                    best = energy;
                    first = start;
                }
            }

            last = first + MaxTaps - 1;
        }

        return (first - Reach, last - first + 1);
    }

    /// <summary>
    /// Least-squares CIR (taps kMin … kMin+length−1, y[n] = Σ h[t]·x[n − kMin − t]) over the rows
    /// within <paramref name="half"/> of <paramref name="centre"/> that see only known symbols;
    /// with the residual energy and the number of rows.
    /// </summary>
    private static (Complex[] H, double Residual, int Rows)? Estimate(
        Complex[] r, Complex[] x, bool[] known, int kMin, int length, int centre, int half)
    {
        var a = new Complex[length, length];
        var b = new Complex[length];
        var rows = new List<int>();
        var v = new Complex[length];
        for (var row = Math.Max(0, centre - half); row <= Math.Min(r.Length - 1, centre + half); row++)
        {
            var usable = true;
            for (var t = 0; t < length && usable; t++)
            {
                var m = row - (kMin + t);
                usable = m >= 0 && m < x.Length && known[m];
                if (usable)
                {
                    v[t] = x[m];
                }
            }

            if (!usable)
            {
                continue;
            }

            rows.Add(row);
            for (var i = 0; i < length; i++)
            {
                var vi = Complex.Conjugate(v[i]);
                for (var j = 0; j < length; j++)
                {
                    a[i, j] += vi * v[j];
                }

                b[i] += vi * r[row];
            }
        }

        if (rows.Count == 0)
        {
            return null;
        }

        for (var i = 0; i < length; i++)
        {
            a[i, i] += 1e-3; // a touch of ridge for rows that hardly tell two taps apart
        }

        if (!Cholesky(a, length))
        {
            return null;
        }

        var h = Solve(a, b, length);
        double residual = 0;
        foreach (var row in rows)
        {
            var e = r[row];
            for (var t = 0; t < length; t++)
            {
                e -= h[t] * x[row - (kMin + t)];
            }

            residual += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
        }

        return (h, residual, rows.Count);
    }

    /// <summary>The CIR at <paramref name="row"/>, linear between the estimates either side (held beyond the ends).</summary>
    private static int Interpolate(List<int> centres, List<Complex[]> cirs, int row, int segment, Complex[] cir)
    {
        while (segment < centres.Count - 2 && row > centres[segment + 1])
        {
            segment++;
        }

        var (c0, c1) = (centres[segment], centres[segment + 1]);
        var w = Math.Clamp((row - c0) / (double)(c1 - c0), 0, 1);
        for (var t = 0; t < cir.Length; t++)
        {
            cir[t] = (cirs[segment][t] * (1 - w)) + (cirs[segment + 1][t] * w);
        }

        return segment;
    }

    /// <summary>In-place Cholesky factor (lower triangle) of a Hermitian positive-definite matrix.</summary>
    private static bool Cholesky(Complex[,] a, int n)
    {
        for (var j = 0; j < n; j++)
        {
            var s = a[j, j].Real;
            for (var k = 0; k < j; k++)
            {
                s -= (a[j, k].Real * a[j, k].Real) + (a[j, k].Imaginary * a[j, k].Imaginary);
            }

            if (!(s > 0))
            {
                return false;
            }

            var d = Math.Sqrt(s);
            a[j, j] = d;
            for (var i = j + 1; i < n; i++)
            {
                var sum = a[i, j];
                for (var k = 0; k < j; k++)
                {
                    sum -= a[i, k] * Complex.Conjugate(a[j, k]);
                }

                a[i, j] = sum / d;
            }
        }

        return true;
    }

    /// <summary>Solves L·Lᴴ·x = b given the Cholesky factor.</summary>
    private static Complex[] Solve(Complex[,] l, Complex[] b, int n)
    {
        var y = new Complex[n];
        for (var i = 0; i < n; i++)
        {
            var sum = b[i];
            for (var k = 0; k < i; k++)
            {
                sum -= l[i, k] * y[k];
            }

            y[i] = sum / l[i, i].Real;
        }

        var x = new Complex[n];
        for (var i = n - 1; i >= 0; i--)
        {
            var sum = y[i];
            for (var k = i + 1; k < n; k++)
            {
                sum -= Complex.Conjugate(l[k, i]) * x[k];
            }

            x[i] = sum / l[i, i].Real;
        }

        return x;
    }

    /// <summary>Diagonal of (L·Lᴴ)⁻¹: the squared column norms of L⁻¹.</summary>
    private static double[] InverseDiagonal(Complex[,] l, int n)
    {
        var diagonal = new double[n];
        var u = new Complex[n];
        for (var c = 0; c < n; c++)
        {
            // Column c of L⁻¹: solve L·u = e_c (zero above c).
            for (var i = c; i < n; i++)
            {
                var sum = i == c ? Complex.One : Complex.Zero;
                for (var k = c; k < i; k++)
                {
                    sum -= l[i, k] * u[k];
                }

                u[i] = sum / l[i, i].Real;
                diagonal[c] += (u[i].Real * u[i].Real) + (u[i].Imaginary * u[i].Imaginary);
            }
        }

        return diagonal;
    }
}
