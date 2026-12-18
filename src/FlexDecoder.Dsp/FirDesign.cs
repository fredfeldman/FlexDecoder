namespace FlexDecoder.Dsp;

/// <summary>FIR filter design.</summary>
public static class FirDesign
{
    /// <summary>
    /// Windowed-sinc low-pass filter with a Blackman-Harris window (≈ 90 dB stopband) and
    /// unity gain at DC.
    /// </summary>
    /// <param name="taps">Number of taps (odd gives a filter centred on a sample).</param>
    /// <param name="cutoff">Cutoff (−6 dB point) as a fraction of the sample rate, 0 &lt; cutoff &lt; 0.5.</param>
    public static float[] LowPass(int taps, double cutoff)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(taps, 3);
        if (cutoff is <= 0 or >= 0.5)
        {
            throw new ArgumentOutOfRangeException(nameof(cutoff), cutoff, "Cutoff must be between 0 and 0.5 of the sample rate.");
        }

        var h = new double[taps];
        var mid = (taps - 1) / 2.0;
        for (var n = 0; n < taps; n++)
        {
            var x = n - mid;
            var sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            h[n] = sinc * BlackmanHarris(n, taps);
        }

        var sum = h.Sum();
        return [.. h.Select(v => (float)(v / sum))];
    }

    /// <summary>
    /// Number of taps for a Blackman-Harris low-pass with the given transition width
    /// (fraction of the sample rate). Rounded up to an odd number.
    /// </summary>
    public static int TapsForTransition(double transitionWidth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transitionWidth);
        var taps = (int)Math.Ceiling(4.0 / transitionWidth);
        return taps | 1;
    }

    /// <summary>
    /// Root-raised-cosine pulse (matched filter for RRC-shaped symbols), normalised to unit energy.
    /// </summary>
    /// <param name="samplesPerSymbol">Samples per symbol.</param>
    /// <param name="rollOff">Excess bandwidth β, 0 &lt; β ≤ 1.</param>
    /// <param name="spanSymbols">Filter length either side of the centre, in symbols.</param>
    public static float[] RootRaisedCosine(int samplesPerSymbol, double rollOff, int spanSymbols)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(samplesPerSymbol, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(spanSymbols, 1);
        if (rollOff is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(rollOff), rollOff, "Roll-off must be in (0, 1].");
        }

        var length = (2 * spanSymbols * samplesPerSymbol) + 1;
        var h = new double[length];
        for (var i = 0; i < length; i++)
        {
            var t = (i - (spanSymbols * samplesPerSymbol)) / (double)samplesPerSymbol; // in symbols
            if (Math.Abs(t) < 1e-9)
            {
                h[i] = 1 - rollOff + (4 * rollOff / Math.PI);
            }
            else if (Math.Abs(Math.Abs(t) - (1 / (4 * rollOff))) < 1e-9)
            {
                var a = Math.PI / (4 * rollOff);
                h[i] = rollOff / Math.Sqrt(2) * (((1 + (2 / Math.PI)) * Math.Sin(a)) + ((1 - (2 / Math.PI)) * Math.Cos(a)));
            }
            else
            {
                h[i] = (Math.Sin(Math.PI * t * (1 - rollOff)) + (4 * rollOff * t * Math.Cos(Math.PI * t * (1 + rollOff))))
                       / (Math.PI * t * (1 - Math.Pow(4 * rollOff * t, 2)));
            }
        }

        var norm = Math.Sqrt(h.Sum(v => v * v));
        return [.. h.Select(v => (float)(v / norm))];
    }

    private static double BlackmanHarris(int n, int length)
    {
        const double a0 = 0.35875, a1 = 0.48829, a2 = 0.14128, a3 = 0.01168;
        var x = 2 * Math.PI * n / (length - 1);
        return a0 - (a1 * Math.Cos(x)) + (a2 * Math.Cos(2 * x)) - (a3 * Math.Cos(3 * x));
    }
}
