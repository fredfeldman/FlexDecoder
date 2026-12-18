using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>Small dense complex linear algebra for the channel estimate and equaliser.</summary>
internal static class ComplexSolver
{
    /// <summary>Inverts a square matrix by Gauss–Jordan with partial pivoting; null if singular.</summary>
    public static Complex[,]? Invert(Complex[,] a)
    {
        var n = a.GetLength(0);
        var m = (Complex[,])a.Clone();
        var inv = new Complex[n, n];
        for (var i = 0; i < n; i++)
        {
            inv[i, i] = 1;
        }

        for (var c = 0; c < n; c++)
        {
            var pivot = c;
            for (var r = c + 1; r < n; r++)
            {
                if (m[r, c].Magnitude > m[pivot, c].Magnitude)
                {
                    pivot = r;
                }
            }

            if (m[pivot, c].Magnitude < 1e-12)
            {
                return null;
            }

            if (pivot != c)
            {
                for (var k = 0; k < n; k++)
                {
                    (m[c, k], m[pivot, k]) = (m[pivot, k], m[c, k]);
                    (inv[c, k], inv[pivot, k]) = (inv[pivot, k], inv[c, k]);
                }
            }

            var p = 1 / m[c, c];
            for (var k = 0; k < n; k++)
            {
                m[c, k] *= p;
                inv[c, k] *= p;
            }

            for (var r = 0; r < n; r++)
            {
                if (r == c || m[r, c] == Complex.Zero)
                {
                    continue;
                }

                var f = m[r, c];
                for (var k = 0; k < n; k++)
                {
                    m[r, k] -= f * m[c, k];
                    inv[r, k] -= f * inv[c, k];
                }
            }
        }

        return inv;
    }

    /// <summary>
    /// Least squares: x minimising |A x − y|² (+ ridge·|x|²), with the residual energy. Null if the
    /// normal equations are singular.
    /// </summary>
    public static (Complex[] X, double Residual)? LeastSquares(IReadOnlyList<Complex[]> rows, IReadOnlyList<Complex> y, double ridge = 1e-6)
    {
        var u = rows[0].Length;
        var aha = new Complex[u, u];
        var ahy = new Complex[u];
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var i = 0; i < u; i++)
            {
                var ci = Complex.Conjugate(row[i]);
                ahy[i] += ci * y[r];
                for (var j = 0; j < u; j++)
                {
                    aha[i, j] += ci * row[j];
                }
            }
        }

        var scale = 0.0;
        for (var i = 0; i < u; i++)
        {
            scale += aha[i, i].Real;
        }

        for (var i = 0; i < u; i++)
        {
            aha[i, i] += ridge * Math.Max(scale / u, 1e-12);
        }

        var inv = Invert(aha);
        if (inv is null)
        {
            return null;
        }

        var x = new Complex[u];
        for (var i = 0; i < u; i++)
        {
            for (var j = 0; j < u; j++)
            {
                x[i] += inv[i, j] * ahy[j];
            }
        }

        var residual = 0.0;
        for (var r = 0; r < rows.Count; r++)
        {
            var e = y[r];
            for (var i = 0; i < u; i++)
            {
                e -= rows[r][i] * x[i];
            }

            residual += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
        }

        return (x, residual);
    }
}
