namespace FlexDecoder.Identify;

/// <summary>A Link-11 CLEW net found by its preamble.</summary>
/// <param name="DopplerToneHz">Absolute frequency of the 605 Hz Doppler tone (the dial is 605 Hz below).</param>
/// <param name="FrameRate">75 (fast) or 45.45 (slow) frames/s, from the 2915 Hz tone's sidebands.</param>
/// <param name="ToneDb">The Doppler tone over the floor, dB (averaged spectrum).</param>
/// <param name="SidebandDb">The weaker of the 2915 Hz tone's two sidebands over the floor, dB.</param>
/// <param name="Coincidence">Correlation of the two tones' power frame by frame (−1 to 1).</param>
public sealed record Link11Preamble(double DopplerToneHz, double FrameRate, double ToneDb, double SidebandDb, double Coincidence)
{
    public double DialHz => DopplerToneHz - Link11.DopplerToneOffsetHz;

    public bool Fast => FrameRate > 60;

    /// <summary>The whole waveform, the Doppler tone to the 2915 Hz tone's sidebands, with a little to spare.</summary>
    public double LowHz => DopplerToneHz - 60;

    public double HighHz => DopplerToneHz + Link11.ToneSpacingHz + (FrameRate / 2) + 60;

    public string Describe() =>
        $"605 Hz tone {ToneDb:0} dB and 2915 Hz tone ±{FrameRate / 2:0.#} Hz {SidebandDb:0} dB keyed together (r = {Coincidence:0.00}): " +
        $"{(Fast ? "fast" : "slow")}, {FrameRate:0.##} frames/s, dial {DialHz / 1e3:0.000} kHz USB";
}

/// <summary>
/// Link-11 CLEW (MIL-STD-188-203-1A) by its preamble. Every transmission opens with five frames of
/// two tones only: the 605 Hz Doppler tone, steady, and the 2915 Hz tone, its phase turned 180° each
/// frame, which puts its power in two lines half the frame rate either side and none at 2915 Hz.
/// The Doppler tone carries on under the 16-tone data block that follows, the 2915 Hz tone does not.
/// A net of short polls and replies is on only a fraction of the time, so the data tones barely
/// stand over the noise in an averaged spectrum while the two preamble tones, louder and narrow, are
/// found as signals of their own: a tone 2310 Hz below a pair of lines 75 (or 45.45) Hz apart, both
/// keyed on and off together, is Link-11 and nothing else.
/// </summary>
public static class Link11
{
    public const double DopplerToneOffsetHz = 605;

    /// <summary>From the Doppler tone to the 2915 Hz tone.</summary>
    public const double ToneSpacingHz = 2310;

    public static readonly double[] FrameRates = [75, 45.45];

    private const double MinToneDb = 10;
    private const double MinSidebandDb = 6;
    private const double MinCoincidence = 0.4;
    private const double ToleranceHz = 4;
    private const double FrameSeconds = 0.02;

    /// <summary>
    /// The Link-11 net whose Doppler tone or 2915 Hz tone lies between the two frequencies, or null.
    /// The band may be either tone alone or the whole waveform.
    /// </summary>
    public static Link11Preamble? Find(SignalCapture capture, double lowHz, double highHz)
    {
        if (highHz - lowHz > 6000 || capture.Seconds < 1)
        {
            return null;
        }

        // The Doppler tone is in the band, or 2310 Hz below it.
        // Kept clear of the capture's filtered edges (a narrow capture may not hold the whole search).
        var edge = 0.05 * capture.Rate;
        var searchLow = Math.Max(capture.LowHz + edge + 100, lowHz - ToneSpacingHz - 30);
        var searchHigh = highHz + 30;
        var spanLow = searchLow - 100;
        var spanHigh = Math.Min(capture.HighHz - edge, searchHigh + ToneSpacingHz + 100);
        if (spanHigh - spanLow < ToneSpacingHz)
        {
            return null;
        }

        var centre = (spanLow + spanHigh) / 2;
        var half = (spanHigh - spanLow) / 2;
        // A whole decimation that keeps at least 2.5 × half (the extractor rounds the ratio, which could fall short).
        var decimation = Math.Max(1, (int)Math.Floor(capture.Rate / (2.5 * half)));
        var (iq, rate) = capture.Extract(centre, half, capture.Rate / decimation);

        var size = FeatureExtractor.NextPow2((int)(rate / 1.5));
        while (size > 256 && size * 4 > iq.Length / 2)
        {
            size /= 2;
        }

        var spectrum = SignalDetector.Spectrum(iq, size);
        var binHz = rate / size;
        int Bin(double hz) => (int)Math.Round(((hz - centre) / binHz) + (size / 2));
        var inner = spectrum.AsSpan((int)(0.05 * size), (int)(0.9 * size));
        var floor = Math.Max(1e-30, FeatureExtractor.Percentile(inner, 0.5));
        double Db(double p) => 10 * Math.Log10(Math.Max(1e-30, p) / floor);

        // The strongest within a few hertz of a frequency.
        double Near(double hz)
        {
            var reach = Math.Max(1, (int)Math.Ceiling(ToleranceHz / binHz));
            var k0 = Bin(hz);
            var best = 0.0;
            for (var k = Math.Max(0, k0 - reach); k <= Math.Min(size - 1, k0 + reach); k++)
            {
                best = Math.Max(best, spectrum[k]);
            }

            return best;
        }

        double PeakAt(double hz)
        {
            var reach = Math.Max(1, (int)Math.Ceiling(ToleranceHz / binHz));
            var k0 = Bin(hz);
            var best = k0;
            for (var k = Math.Max(0, k0 - reach); k <= Math.Min(size - 1, k0 + reach); k++)
            {
                best = spectrum[k] > spectrum[best] ? k : best;
            }

            return centre + ((best - (size / 2)) * binHz);
        }

        // Doppler-tone candidates: local maxima well over the floor whose tone, or whose partner, is in the band.
        var tones = new List<(int Bin, double Power)>();
        for (var k = Math.Max(1, Bin(searchLow)); k < Math.Min(size - 1, Bin(searchHigh)); k++)
        {
            var hz = centre + ((k - (size / 2)) * binHz);
            var inBand = (hz >= lowHz - 30 && hz <= highHz + 30) || (hz + ToneSpacingHz >= lowHz - 60 && hz + ToneSpacingHz <= highHz + 60);
            if (inBand && spectrum[k] >= spectrum[k - 1] && spectrum[k] > spectrum[k + 1] && Db(spectrum[k]) >= MinToneDb)
            {
                tones.Add((k, spectrum[k]));
            }
        }

        Link11Preamble? found = null;
        foreach (var (k, power) in tones.OrderByDescending(t => t.Power).Take(6))
        {
            var tone = centre + ((k - (size / 2)) * binHz);
            var upper = tone + ToneSpacingHz;
            foreach (var frameRate in FrameRates)
            {
                var below = Near(upper - (frameRate / 2));
                var above = Near(upper + (frameRate / 2));
                var sideband = Db(Math.Min(below, above));
                // The phase turns cancel the 2915 Hz carrier: the lines stand clear of it.
                if (sideband < MinSidebandDb || Db(Near(upper)) > sideband - 3)
                {
                    continue;
                }

                var r = Coincidence(iq, rate, centre, tone, [PeakAt(upper - (frameRate / 2)), PeakAt(upper + (frameRate / 2))]);
                if (r >= MinCoincidence && (found is null || sideband > found.SidebandDb))
                {
                    found = new Link11Preamble(tone, frameRate, Db(power), sideband, r);
                }
            }
        }

        return found;
    }

    /// <summary>Correlation, frame by frame, of the power at one frequency with the summed power at the others (dB).</summary>
    private static double Coincidence(float[] iq, double rate, double centreHz, double toneHz, double[] otherHz)
    {
        var n = (int)(FrameSeconds * rate);
        var frames = (iq.Length / 2) / n;
        if (frames < 20)
        {
            return 0;
        }

        var a = FramePowers(iq, rate, toneHz - centreHz, n, frames);
        var b = new double[frames];
        foreach (var hz in otherHz)
        {
            var p = FramePowers(iq, rate, hz - centreHz, n, frames);
            for (var f = 0; f < frames; f++)
            {
                b[f] += p[f];
            }
        }

        // In dB, clamped near the noise so the empty frames' scatter weighs little.
        static double[] Log(double[] p)
        {
            var floor = Math.Max(1e-30, FeatureExtractor.Percentile(p, 0.2));
            return [.. p.Select(x => 10 * Math.Log10(Math.Max(x, floor)))];
        }

        return Pearson(Log(a), Log(b));
    }

    /// <summary>Power at one offset in consecutive frames of <paramref name="n"/> samples.</summary>
    private static double[] FramePowers(float[] iq, double rate, double offsetHz, int n, int frames)
    {
        var result = new double[frames];
        var step = -2 * Math.PI * offsetHz / rate;
        var (cs, sn) = (Math.Cos(step), Math.Sin(step));
        double c = 1, s = 0;
        for (var f = 0; f < frames; f++)
        {
            double re = 0, im = 0;
            for (var i = 0; i < n; i++)
            {
                var j = 2 * ((f * n) + i);
                double x = iq[j], y = iq[j + 1];
                re += (x * c) - (y * s);
                im += (x * s) + (y * c);
                (c, s) = ((c * cs) - (s * sn), (c * sn) + (s * cs));
            }

            // Keep the phasor on the unit circle.
            var m = Math.Sqrt((c * c) + (s * s));
            (c, s) = (c / m, s / m);
            result[f] = ((re * re) + (im * im)) / ((double)n * n);
        }

        return result;
    }

    private static double Pearson(double[] a, double[] b)
    {
        var ma = a.Average();
        var mb = b.Average();
        double sab = 0, saa = 0, sbb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sab += (a[i] - ma) * (b[i] - mb);
            saa += (a[i] - ma) * (a[i] - ma);
            sbb += (b[i] - mb) * (b[i] - mb);
        }

        return saa <= 0 || sbb <= 0 ? 0 : sab / Math.Sqrt(saa * sbb);
    }
}
