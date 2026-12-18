namespace FlexDecoder.Dsp;

/// <summary>
/// Spectrum analyser measurements on one frame: level at a frequency, peak search, noise floor,
/// band power and occupied bandwidth. Levels are dBFS as in <see cref="SpectrumFrame"/>, where a
/// full-scale tone reads 0.
/// </summary>
public static class SpectrumMeasure
{
    /// <summary>The bin holding <paramref name="hz"/>, clamped to the frame.</summary>
    public static int BinAt(SpectrumFrame frame, double hz) =>
        Math.Clamp((int)Math.Floor((hz - frame.LowHz) / frame.BinWidthHz), 0, frame.PowerDb.Length - 1);

    /// <summary>Level of the bin holding <paramref name="hz"/>, dBFS.</summary>
    public static double LevelAt(SpectrumFrame frame, double hz) => frame.PowerDb[BinAt(frame, hz)];

    /// <summary>Resolution bandwidth: the window's noise bandwidth, Hz.</summary>
    public static double ResolutionBandwidthHz(SpectrumFrame frame) => frame.BinWidthHz * frame.NoiseBandwidthBins;

    /// <summary>Turns a per-bin noise level into a density, dBFS/Hz.</summary>
    public static double DensityDbPerHz(SpectrumFrame frame, double binLevelDb) =>
        binLevelDb - (10 * Math.Log10(ResolutionBandwidthHz(frame)));

    /// <summary>The strongest bin in [<paramref name="lowHz"/>, <paramref name="highHz"/>].</summary>
    public static int PeakBin(SpectrumFrame frame, double lowHz, double highHz)
    {
        var (first, last) = BinsCovering(frame, lowHz, highHz);
        var best = first;
        for (var i = first + 1; i <= last; i++)
        {
            if (frame.PowerDb[i] > frame.PowerDb[best])
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>
    /// The strongest peak in the range lower than <paramref name="belowDb"/>, as a spectrum
    /// analyser's "next peak" does: a peak is a bin no lower than any within a few bins of it
    /// (a two-hundredth of the range, at least one), so noise ripple on a signal's skirt is not
    /// one. Null when there is none.
    /// </summary>
    public static int? NextPeakBin(SpectrumFrame frame, double lowHz, double highHz, double belowDb)
    {
        var (first, last) = BinsCovering(frame, lowHz, highHz);
        var halfWidth = Math.Max(1, (last - first) / 200);
        var p = frame.PowerDb;
        int? best = null;
        for (var i = first; i <= last; i++)
        {
            if (p[i] >= belowDb - 0.01 || (best is { } b && p[i] <= p[b]))
            {
                continue;
            }

            var isPeak = true;
            for (var k = Math.Max(first, i - halfWidth); k <= Math.Min(last, i + halfWidth) && isPeak; k++)
            {
                isPeak = p[k] <= p[i];
            }

            if (isPeak)
            {
                best = i;
            }
        }

        return best;
    }

    /// <summary>Median bin level in the range, dBFS per bin: the noise floor when most of it is empty.</summary>
    public static double NoiseFloorDb(SpectrumFrame frame, double lowHz, double highHz)
    {
        var (first, last) = BinsCovering(frame, lowHz, highHz);
        var levels = frame.PowerDb[first..(last + 1)];
        Array.Sort(levels);
        return levels[levels.Length / 2];
    }

    /// <summary>
    /// Total power in the bins whose centres lie in the range (at least one), dBFS, corrected for
    /// the window's noise bandwidth so a tone and the same power spread as noise read alike.
    /// </summary>
    public static double BandPowerDb(SpectrumFrame frame, double lowHz, double highHz)
    {
        var (first, last) = BinsCentredIn(frame, lowHz, highHz);
        var sum = 0.0;
        for (var i = first; i <= last; i++)
        {
            sum += Math.Pow(10, frame.PowerDb[i] / 10.0);
        }

        return 10 * Math.Log10(Math.Max(sum / frame.NoiseBandwidthBins, 1e-20));
    }

    /// <summary>
    /// Occupied bandwidth: the band holding <paramref name="fraction"/> of the power in the range,
    /// with an equal share left out above and below, as edges of whole bins.
    /// </summary>
    public static (double LowHz, double HighHz) OccupiedBandwidth(SpectrumFrame frame, double lowHz, double highHz, double fraction = 0.99)
    {
        var (first, last) = BinsCentredIn(frame, lowHz, highHz);
        var power = new double[last - first + 1];
        var total = 0.0;
        for (var i = 0; i < power.Length; i++)
        {
            power[i] = Math.Pow(10, frame.PowerDb[first + i] / 10.0);
            total += power[i];
        }

        var tail = total * (1 - Math.Clamp(fraction, 0, 1)) / 2;
        var low = 0;
        for (var below = 0.0; low < power.Length - 1 && below + power[low] <= tail; low++)
        {
            below += power[low];
        }

        var high = power.Length - 1;
        for (var above = 0.0; high > low && above + power[high] <= tail; high--)
        {
            above += power[high];
        }

        var bin = frame.BinWidthHz;
        return (frame.LowHz + ((first + low) * bin), frame.LowHz + ((first + high + 1) * bin));
    }

    /// <summary>First and last bin touching the range.</summary>
    private static (int First, int Last) BinsCovering(SpectrumFrame frame, double lowHz, double highHz)
    {
        var first = BinAt(frame, Math.Min(lowHz, highHz));
        var last = BinAt(frame, Math.Max(lowHz, highHz));
        return (first, last);
    }

    /// <summary>First and last bin centred in the range; the one bin under its middle when none is.</summary>
    private static (int First, int Last) BinsCentredIn(SpectrumFrame frame, double lowHz, double highHz)
    {
        var (lo, hi) = (Math.Min(lowHz, highHz), Math.Max(lowHz, highHz));
        var n = frame.PowerDb.Length;
        var first = Math.Max(0, (int)Math.Ceiling(((lo - frame.LowHz) / frame.BinWidthHz) - 0.5));
        var last = Math.Min(n - 1, (int)Math.Floor(((hi - frame.LowHz) / frame.BinWidthHz) - 0.5));
        if (first > last)
        {
            first = last = BinAt(frame, (lo + hi) / 2);
        }

        return (first, last);
    }
}
