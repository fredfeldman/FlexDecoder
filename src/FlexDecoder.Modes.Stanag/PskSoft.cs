using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>Soft decisions for the serial-tone modems' PSK symbols (symbol number n at n·45°).</summary>
internal static class PskSoft
{
    /// <summary>
    /// Max-log LLRs of a symbol's bits (oldest first; positive = 0) for an n-bit mapping:
    /// (distance to the nearest point with the bit 1 − nearest with it 0) / variance.
    /// </summary>
    public static void Llr(Complex z, double variance, int bits, int[][] demap, Span<float> output)
    {
        Span<double> d0 = stackalloc double[3];
        Span<double> d1 = stackalloc double[3];
        d0.Fill(double.MaxValue);
        d1.Fill(double.MaxValue);
        var step = 8 >> bits;
        for (var s = 0; s < 8; s += step)
        {
            var e = z - Stanag4285.Point(s);
            var dist = (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
            var b = demap[s];
            for (var k = 0; k < bits; k++)
            {
                if (b[k] == 0)
                {
                    d0[k] = Math.Min(d0[k], dist);
                }
                else
                {
                    d1[k] = Math.Min(d1[k], dist);
                }
            }
        }

        for (var k = 0; k < bits; k++)
        {
            output[k] = (float)Math.Clamp((d1[k] - d0[k]) / Math.Max(variance, 1e-3), -50, 50);
        }
    }
}
