using FlexDecoder.Dsp;

namespace FlexDecoder.Identify;

/// <summary>An occupied part of the spectrum.</summary>
public sealed record DetectedSignal(double LowHz, double HighHz, double PeakHz, double SnrDb)
{
    public double CentreHz => (LowHz + HighHz) / 2;

    public double WidthHz => HighHz - LowHz;
}

/// <summary>
/// Finds signals in a capture: an averaged spectrum, a local noise floor (low percentile over a
/// sliding window) and bins standing clear of it, grouped into regions (a CFAR detector).
/// </summary>
public static class SignalDetector
{
    /// <param name="thresholdDb">How far over the local floor a bin must be.</param>
    /// <param name="minSnrDb">How far over the floor a region's peak must be.</param>
    public static IReadOnlyList<DetectedSignal> Detect(SignalCapture capture, double thresholdDb = 4, double minSnrDb = 10)
    {
        var size = Math.Clamp(FeatureExtractor.NextPow2((int)(capture.Rate / 8)), 512, 32768);
        while (size > 512 && size * 4 > capture.Samples.Length / 2)
        {
            size /= 2;
        }

        var spectrum = Spectrum(capture.Samples, size);
        var smooth = FeatureExtractor.MovingAverage(spectrum, 5);
        var binHz = capture.Rate / size;
        double Hz(int bin) => capture.CentreHz + ((bin - (size / 2)) * binHz);

        // Local floor: 20th percentile over ±2.5 kHz, sampled every 64 bins and interpolated.
        var reach = Math.Max(16, (int)(2500 / binHz));
        var step = Math.Max(1, reach / 8);
        var points = new List<(int Bin, double Floor)>();
        for (var k = 0; k < size; k += step)
        {
            var a = Math.Max(0, k - reach);
            var b = Math.Min(size, k + reach);
            points.Add((k, FeatureExtractor.Percentile(spectrum.AsSpan(a, b - a), 0.2)));
        }

        // A signal wider than the window (DRM) would raise its own floor: never let the local
        // floor sit more than 1.5 dB over the floor of the whole span.
        var spanFloor = 1.4 * FeatureExtractor.Percentile(spectrum.AsSpan((int)(0.05 * size), (int)(0.9 * size)), 0.2);
        var floor = new double[size];
        for (var i = 0; i < points.Count; i++)
        {
            var (k0, f0) = points[i];
            var (k1, f1) = i + 1 < points.Count ? points[i + 1] : (size, f0);
            for (var k = k0; k < Math.Min(k1, size); k++)
            {
                floor[k] = Math.Min(spanFloor, f0 + ((f1 - f0) * (k - k0) / Math.Max(1, k1 - k0)));
            }
        }

        // The edges of the stream are filtered away: ignore the outer 4 %.
        var edge = (int)(0.04 * size);
        var over = Math.Pow(10, thresholdDb / 10);
        var regions = new List<(int Low, int High)>();
        var gap = Math.Max(2, (int)(60 / binHz));
        int? start = null;
        var lastOn = -1;
        for (var k = edge; k < size - edge; k++)
        {
            if (smooth[k] > over * floor[k])
            {
                if (start is null || k - lastOn > gap)
                {
                    if (start is { } s)
                    {
                        regions.Add((s, lastOn));
                    }

                    start = k;
                }

                lastOn = k;
            }
        }

        if (start is { } last)
        {
            regions.Add((last, lastOn));
        }

        var found = regions.Select(r =>
        {
            var peak = r.Low;
            for (var k = r.Low; k <= r.High; k++)
            {
                if (smooth[k] > smooth[peak])
                {
                    peak = k;
                }
            }

            double excess = 0;
            for (var k = r.Low; k <= r.High; k++)
            {
                excess += smooth[k] / Math.Max(1e-30, floor[k]);
            }

            var meanDb = 10 * Math.Log10(excess / (r.High - r.Low + 1));
            var wide = (r.High - r.Low + 1) * binHz >= 1000;
            return (r.Low, r.High, Peak: peak, Snr: 10 * Math.Log10(smooth[peak] / Math.Max(1e-30, floor[peak])), Keep: wide && meanDb >= 3);
        }).Where(r => r.Snr >= minSnrDb || r.Keep).Select(r => (r.Low, r.High, r.Peak, r.Snr)).ToList();

        // A wide flat-topped signal (DRM) only a few dB over the noise, its floor capped at the
        // span's, crosses the threshold bin by bin only here and there, more so in a selective
        // fade: it is left as fragments, or as nothing. On a spectrum averaged over 200 Hz it stands
        // clear as one plateau. A plateau at least 2 kHz wide that no one region already covers
        // replaces whatever was found inside it.
        var averaged = FeatureExtractor.MovingAverage(spectrum, (int)(200 / binHz) | 1);
        var plateauOver = Math.Pow(10, 2.0 / 10);
        for (var k = edge; k < size - edge;)
        {
            if (averaged[k] <= plateauOver * floor[k])
            {
                k++;
                continue;
            }

            var pLow = k;
            while (k < size - edge && averaged[k] > plateauOver * floor[k])
            {
                k++;
            }

            var pHigh = k - 1;
            if ((pHigh - pLow + 1) * binHz < 2000)
            {
                continue;
            }

            double pExcess = 0;
            var pPeak = pLow;
            for (var j = pLow; j <= pHigh; j++)
            {
                pExcess += smooth[j] / Math.Max(1e-30, floor[j]);
                pPeak = smooth[j] > smooth[pPeak] ? j : pPeak;
            }

            var inside = found.Where(r => r.High >= pLow && r.Low <= pHigh).ToList();
            var covered = inside.Count == 1 && inside[0].High - inside[0].Low >= 0.8 * (pHigh - pLow);
            if (covered || 10 * Math.Log10(pExcess / (pHigh - pLow + 1)) < 2.5)
            {
                continue;
            }

            found.RemoveAll(r => r.High >= pLow && r.Low <= pHigh);
            var outer = inside.Count == 0 ? (pLow, pHigh) : (Math.Min(pLow, inside.Min(r => r.Low)), Math.Max(pHigh, inside.Max(r => r.High)));
            found.Add((outer.Item1, outer.Item2, pPeak, 10 * Math.Log10(smooth[pPeak] / Math.Max(1e-30, floor[pPeak]))));
            found.Sort((a, b) => a.Low.CompareTo(b.Low));
        }

        // Two narrow regions of about equal strength a few hundred hertz apart are one FSK signal.
        // So are two that nearly touch, each no wider than the spacing of their peaks: in a deep
        // selective fade the keying spreads each tone (±2 baud) and only a dip is left between them.
        for (var i = 0; i + 1 < found.Count; i++)
        {
            var a = found[i];
            var b = found[i + 1];
            var separation = (b.Peak - a.Peak) * binHz;
            var narrow = (a.High - a.Low) * binHz < 0.6 * separation && (b.High - b.Low) * binHz < 0.6 * separation;
            var touching = (b.Low - a.High) * binHz <= 100
                && (a.High - a.Low) * binHz <= separation && (b.High - b.Low) * binHz <= separation;
            if (separation is >= 150 and <= 1000 && Math.Abs(a.Snr - b.Snr) <= 4 && (narrow || touching))
            {
                found[i] = (a.Low, b.High, a.Snr >= b.Snr ? a.Peak : b.Peak, Math.Max(a.Snr, b.Snr));
                found.RemoveAt(i + 1);
            }
        }

        // Regions whose reported bands would overlap are one signal: a row of keyed tones leaves
        // dips between them only a little wider than the gap rule, and measuring either half
        // would take in part of the other anyway.
        double Margin(int low, int high) => Math.Max(10, 0.1 * (high - low + 1) * binHz);
        for (var i = 0; i + 1 < found.Count;)
        {
            var a = found[i];
            var b = found[i + 1];
            if ((b.Low - a.High - 1) * binHz < Margin(a.Low, a.High) + Margin(b.Low, b.High))
            {
                found[i] = (a.Low, b.High, a.Snr >= b.Snr ? a.Peak : b.Peak, Math.Max(a.Snr, b.Snr));
                found.RemoveAt(i + 1);
            }
            else
            {
                i++;
            }
        }

        return [.. found.Select(r =>
        {
            var margin = Margin(r.Low, r.High);
            return new DetectedSignal(Hz(r.Low) - margin, Hz(r.High) + binHz + margin, Hz(r.Peak), r.Snr);
        })];
    }

    /// <summary>Averaged power spectrum, fftshifted (bin size/2 is the centre).</summary>
    internal static double[] Spectrum(float[] iq, int size)
    {
        var fft = new Fft(size);
        var window = Fft.BlackmanHarris(size);
        var sum = new double[size];
        var buffer = new float[2 * size];
        var count = 0;
        for (var start = 0; start + size <= iq.Length / 2; start += size)
        {
            for (var i = 0; i < size; i++)
            {
                buffer[2 * i] = iq[2 * (start + i)] * window[i];
                buffer[(2 * i) + 1] = iq[(2 * (start + i)) + 1] * window[i];
            }

            fft.Forward(buffer);
            for (var k = 0; k < size; k++)
            {
                sum[(k + (size / 2)) % size] += ((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
            }

            count++;
        }

        for (var k = 0; k < size; k++)
        {
            sum[k] /= Math.Max(1, count);
        }

        return sum;
    }
}
