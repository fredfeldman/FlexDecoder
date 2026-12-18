using FlexDecoder.Dsp;

namespace FlexDecoder.Identify;

/// <summary>
/// Measures <see cref="SignalFeatures"/> on complex baseband that holds one signal near its
/// centre, with some noise either side (for the noise floor).
/// </summary>
public static class FeatureExtractor
{
    private const double FrameSeconds = 0.010;

    /// <param name="iq">Interleaved I/Q at <paramref name="rate"/>.</param>
    /// <param name="rate">Complex samples per second.</param>
    /// <param name="centreHz">Absolute frequency of 0 Hz in <paramref name="iq"/>.</param>
    /// <param name="halfWidthHz">The signal lies within ± this of 0 Hz.</param>
    /// <param name="passbandHz">
    /// Where the noise is still flat, ± this of 0 Hz, when the samples were filtered narrower than
    /// their rate: the floor is taken inside it, not from the filter's roll-off.
    /// </param>
    public static SignalFeatures Measure(ReadOnlySpan<float> iq, double rate, double centreHz, double halfWidthHz, double? passbandHz = null)
    {
        var n = iq.Length / 2;
        var seconds = n / rate;

        // 1. Averaged spectrum: floor, occupied band, centre, peaks.
        var size = Math.Clamp(NextPow2((int)(rate / 1.5)), 256, 16384);
        while (size > 256 && size * 4 > n)
        {
            size /= 2;
        }

        var spectrum = Welch(iq, size);
        var binHz = rate / size;
        int Bin(double hz) => Math.Clamp((int)Math.Round((hz / binHz) + (size / 2)), 0, size - 1);
        double Hz(double bin) => (bin - (size / 2)) * binHz;

        // From the flat part only: bins in a filter's roll-off would pull the 20th percentile far
        // under the noise, and every noise bin near the signal would then count as signal.
        var flat = Math.Min(0.45 * rate, passbandHz ?? double.MaxValue);
        var floor = Percentile(spectrum.AsSpan(Bin(-flat), Bin(flat) - Bin(-flat)), 0.2);
        var lo = Bin(-halfWidthHz);
        var hi = Bin(halfWidthHz);
        // The floor is a low percentile of the averaged spectrum, below the noise's mean by an
        // amount set by how many spectra were averaged.
        var segments = n >= size ? ((n - size) / (size / 2)) + 1 : 1;
        var noiseMean = floor / GammaQuantileOverMean(segments, 0.2);

        // Only bins clearly over the noise count: summed over a wide window, the noise's own
        // scatter would otherwise widen a weak narrow signal. A bin's scatter is about the mean
        // over √segments; three times that leaves about 1 noise bin in 700.
        var excess = new double[size];
        var early = MovingAverage(spectrum, 3);
        var clear = noiseMean * (1 + (3 / Math.Sqrt(segments)));
        double total = 0;
        for (var k = lo; k <= hi; k++)
        {
            excess[k] = early[k] > clear ? Math.Max(0, spectrum[k] - noiseMean) : 0;
            total += excess[k];
        }

        double centreBin = size / 2.0, low99 = lo, high99 = hi;
        if (total > 0)
        {
            double cumulative = 0, weighted = 0;
            var lowFound = false;
            for (var k = lo; k <= hi; k++)
            {
                cumulative += excess[k];
                weighted += excess[k] * k;
                if (!lowFound && cumulative >= 0.005 * total)
                {
                    low99 = k;
                    lowFound = true;
                }

                if (cumulative <= 0.995 * total)
                {
                    high99 = k + 1;
                }
            }

            centreBin = weighted / total;
        }

        var bandwidth = Math.Max(binHz, (high99 - low99 + 1) * binHz);
        var signalBins = Math.Max(1, high99 - low99 + 1);
        var snrDb = 10 * Math.Log10(Math.Max(1e-6, total / (floor * signalBins)));

        var smooth = MovingAverage(spectrum, 3);
        var peakBin = lo;
        for (var k = lo; k <= hi; k++)
        {
            if (smooth[k] > smooth[peakBin])
            {
                peakBin = k;
            }
        }

        int low20 = peakBin, high20 = peakBin;
        var limit20 = Math.Max(smooth[peakBin] / 100, floor * 2);
        for (var k = lo; k <= hi; k++)
        {
            if (smooth[k] > limit20)
            {
                low20 = Math.Min(low20, k);
                high20 = Math.Max(high20, k);
            }
        }

        var bandwidth20 = (high20 - low20 + 1) * binHz;
        var peaks = Peaks(smooth, lo, hi, floor, binHz).Select(k => Hz(k) - Hz(centreBin)).ToList();
        var (combSpacing, combStrength, combTones) = Comb(smooth, (int)low99, (int)high99, floor, binHz);

        // 2. The signal alone, centred on 0 Hz.
        var centreOffset = Hz(centreBin);
        var filterHalf = Math.Min((0.6 * bandwidth) + (3 * binHz) + 10, 0.45 * rate);
        var y = BandFilter(iq, rate, centreOffset, filterHalf, out var noiseGain);
        var noiseInBand = floor * (2 * filterHalf / rate);

        // The noise the filter really passes: more than 2 × filterHalf (its skirts).
        var noiseThrough = noiseMean * noiseGain;

        // 3. On/off: 10 ms frame powers against the noise.
        var frame = Math.Max(1, (int)(FrameSeconds * rate));
        var frames = n / frame;
        var power = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            for (var i = f * frame; i < (f + 1) * frame; i++)
            {
                sum += (y[2 * i] * y[2 * i]) + (y[(2 * i) + 1] * y[(2 * i) + 1]);
            }

            power[f] = sum / frame;
        }

        // Syllables: power over 50 ms frames varies far more for speech than noise can explain.
        // Only frames well over the noise count, so a bursty data mode (steady within each burst)
        // reads low, and speech still varies within its talk spurts.
        double syllabic = 0;
        var floor50 = 4 * noiseInBand;
        var long50 = power.Chunk(5).Where(c => c.Length == 5 && c.Min() > floor50).Select(c => c.Average()).ToArray();
        if (long50.Length >= 8)
        {
            var m = long50.Average();
            var sd = Math.Sqrt(long50.Average(p => (p - m) * (p - m)));
            var expected = 1 / Math.Sqrt(Math.Max(1, 2 * filterHalf * 0.05));
            syllabic = m > 0 ? Math.Sqrt(Math.Max(0, Math.Pow(sd / m, 2) - (expected * expected))) : 0;
        }

        var p90 = frames > 0 ? Percentile(power, 0.9) : 0;
        var on = OnFrames(power, p90, noiseInBand, noiseThrough, noiseGain * rate);
        var (duty, bursts, burstSeconds, burstPeriod) = Timing(on, FrameSeconds);

        // 4. Envelope: short-term variation while on, less what the noise explains.
        var magnitude = new double[n];
        for (var i = 0; i < n; i++)
        {
            magnitude[i] = Math.Sqrt((y[2 * i] * y[2 * i]) + (y[(2 * i) + 1] * y[(2 * i) + 1]));
        }

        var local = MovingAverage(magnitude, Math.Max(3, (int)(0.02 * rate)));
        double s1 = 0, s2 = 0;
        long count = 0;
        for (var i = 0; i < n; i++)
        {
            var f = i / frame;
            if (f < frames && on[f] && local[i] > 0)
            {
                var r = magnitude[i] / local[i];
                s1 += r;
                s2 += r * r;
                count++;
            }
        }

        double cv = 0;
        var onPower = power.Where((p, f) => on[f]).DefaultIfEmpty(0).Average();
        if (count > 10 && s1 > 0)
        {
            var mean = s1 / count;
            var raw = Math.Sqrt(Math.Max(0, (s2 / count) - (mean * mean))) / mean;
            var snrBand = Math.Max(0.1, (onPower - noiseInBand) / noiseInBand);
            cv = Math.Sqrt(Math.Max(0, (raw * raw) - RicianCv2(snrBand)));
        }

        // 5. Symbol-rate lines: envelope (filtered PSK) and frequency changes (FSK).
        var maxRate = Math.Min(Math.Max(1.3 * bandwidth, 20), 0.45 * rate);
        var squared = new double[n];
        for (var i = 0; i < n; i++)
        {
            squared[i] = magnitude[i] * magnitude[i];
        }

        var steady = Eroded(on, 2);
        OnlyWhileOn(squared, steady, frame);
        var envelopeRate = Line(squared, rate, 3, maxRate);

        // With little roll-off a wide modem's envelope barely varies, and at low SNR its line can
        // sink into the noise. The size of the change from one sample to the next, |Δx|², pulses at
        // every symbol transition and weights the band edges, where the line comes from: about the
        // same strength normally, several dB clearer there. It is worse for narrow modes (the
        // difference lifts the noise around a slow signal), so only wide signals use it.
        if (bandwidth >= 300)
        {
            var transitions = new double[n];
            for (var i = 1; i < n; i++)
            {
                double dr = y[2 * i] - y[2 * (i - 1)];
                double di = y[(2 * i) + 1] - y[(2 * (i - 1)) + 1];
                transitions[i] = (dr * dr) + (di * di);
            }

            OnlyWhileOn(transitions, steady, frame);
            if (Line(transitions, rate, 3, maxRate) is { } t && t.StrengthDb > (envelopeRate?.StrengthDb ?? 0))
            {
                envelopeRate = t;
            }
        }

        var smoothing = Math.Max(1, (int)Math.Round(rate * 0.25 / Math.Max(bandwidth, 40)));
        var instantaneous = new double[n];
        for (var i = 1; i < n; i++)
        {
            double re = (y[2 * i] * y[2 * (i - 1)]) + (y[(2 * i) + 1] * y[(2 * (i - 1)) + 1]);
            double im = (y[(2 * i) + 1] * y[2 * (i - 1)]) - (y[2 * i] * y[(2 * (i - 1)) + 1]);
            instantaneous[i] = Math.Atan2(im, re) * rate / (2 * Math.PI);
        }

        var frequency = MovingAverage(instantaneous, smoothing);
        var gaps = Gaps.Between(on, magnitude, frame, rate);
        var frequencyRate = FrequencyRate(instantaneous, frequency, smoothing, steady, gaps, frame, rate, maxRate);

        // In selective fading one FSK tone at a time sinks into the noise, and the size of the
        // frequency changes then follows the fade and the text, not the clock: the strongest line
        // falls at the character rate or beside the clock. When the signal has two frequencies,
        // time each crossing between them instead and take the line of those instants. Not a line
        // the noise between the bursts pulses at: under power-line buzz the barely smoothed
        // frequency of a wide MFSK signal can show two "levels" and cross between them with the buzz.
        if (Levels(frequency, magnitude, on, frame, (0.6 * bandwidth) + 5).Levels == 2
            && Line(Crossings(frequency, steady, frame), rate, 3, maxRate, fundamental: true) is { Clear: true } crossingRate
            && !gaps.PulseAt(crossingRate.Value, rate))
        {
            frequencyRate = crossingRate;
        }

        // 6. PSK order: a carrier line in x^m (amplitude removed).
        var (order, orderDb) = PskOrderOf(y, n, rate, on, frame);

        // 7. Frequency levels: histogram of the instantaneous frequency, weighted by power, smoothed
        // over a quarter symbol when the symbol rate is known (noise blurs the levels otherwise).
        var levelFrequency = frequency;
        if (frequencyRate is { Clear: true } fr && fr.Value < bandwidth && fr.Value >= 0.02 * bandwidth)
        {
            var quarter = (int)Math.Round(rate / (4 * fr.Value));
            if (quarter > smoothing)
            {
                levelFrequency = MovingAverage(instantaneous, quarter);
            }
        }

        var (levels, spacing, sharpness, spread) = Levels(levelFrequency, magnitude, on, frame, (0.6 * bandwidth) + 5);

        // 8. Repeating pattern: autocorrelation of the signal, and of its frequency (FM/FSK pictures).
        var repeats = Repeats(y, n, rate, frequency, on, frame);
        var repeat = repeats.Count > 0 ? repeats[0].Ms : (double?)null;
        var repeatStrength = repeats.Count > 0 ? repeats[0].Strength : 0;

        // 9. Steady tones: lines whose power never changes from one 40 ms frame to the next.
        var (steadyFraction, steadyTones) = SteadyTones(iq, rate, Hz(low99) - (2 * binHz), Hz(high99) + (2 * binHz));

        // 10. Fourth-order cumulant: how the envelope is distributed (constant, PSK, Gaussian-like, peaky).
        var c42 = Cumulant42(y, n, rate, steady, frame, bandwidth, noiseInBand);

        // 11. Tones at once: one at a time (MFSK) or several side by side (a chord, parallel tones).
        var atOnce = TonesAtOnce(iq, rate, Hz(low99) - (0.25 * (combSpacing ?? 0)), Hz(high99) + (0.25 * (combSpacing ?? 0)),
            combTones >= 3 ? combSpacing : null, noiseMean);

        return new SignalFeatures(centreHz + centreOffset, bandwidth, bandwidth20, snrDb, peaks, cv, duty, bursts, burstSeconds,
            burstPeriod, envelopeRate, frequencyRate, order, orderDb, levels, spacing, sharpness, spread, repeat, repeatStrength, seconds,
            combSpacing, combStrength, combTones, syllabic, steadyFraction, steadyTones, c42, repeats, atOnce);
    }

    /// <summary>
    /// The normalised fourth-order cumulant C42 / C21² of the signal alone, the median over
    /// short blocks (each normalised by its own power, so fading does not count as envelope
    /// variation). Gaussian noise adds nothing to C42, so the noise is removed by taking the
    /// signal's power as the block's power less the noise's. About −1 for a constant envelope (FSK,
    /// carrier), −2 for BPSK symbols, −0.6 to −1 for filtered PSK, near 0 for OFDM and many
    /// tones side by side, above 0 for speech and impulses. Null when too few blocks stand
    /// clear of the noise.
    /// </summary>
    internal static double? Cumulant42(float[] y, int n, double rate, bool[] on, int frame, double bandwidth, double noise)
    {
        var block = (int)(Math.Clamp(20 / Math.Max(bandwidth, 1), 0.05, 0.4) * rate);
        var values = new List<double>();
        for (var start = 0; start + block <= n; start += block)
        {
            var allOn = true;
            for (var f = start / frame; f <= (start + block - 1) / frame && allOn; f++)
            {
                allOn = f < on.Length && on[f];
            }

            if (!allOn)
            {
                continue;
            }

            double m2 = 0, m4 = 0, c20re = 0, c20im = 0;
            for (var i = start; i < start + block; i++)
            {
                double re = y[2 * i], im = y[(2 * i) + 1];
                var p = (re * re) + (im * im);
                m2 += p;
                m4 += p * p;
                c20re += (re * re) - (im * im);
                c20im += 2 * re * im;
            }

            m2 /= block;
            m4 /= block;
            c20re /= block;
            c20im /= block;
            var signal = m2 - noise;
            if (signal < noise)
            {
                continue;
            }

            values.Add((m4 - ((c20re * c20re) + (c20im * c20im)) - (2 * m2 * m2)) / (signal * signal));
        }

        return values.Count >= 5 ? Median(values) : null;
    }

    /// <summary>
    /// The share of the power between the two frequencies held by tones (13 dB over the floor)
    /// whose power stays within 25 % from one 40 ms frame to the next: birdies, spurs and
    /// carriers; keyed or modulated tones vary.
    /// </summary>
    internal static (double Fraction, int Tones) SteadyTones(ReadOnlySpan<float> iq, double rate, double lowHz, double highHz)
    {
        var n = iq.Length / 2;
        var size = Math.Max(64, NextPow2((int)(rate * 0.04)));
        var frames = n / size;
        if (frames < 8)
        {
            return (0, 0);
        }

        var fft = new Dsp.Fft(size);
        var window = new float[size];
        for (var i = 0; i < size; i++)
        {
            window[i] = (float)(0.5 - (0.5 * Math.Cos(2 * Math.PI * i / size)));
        }

        var power = new double[frames][];
        var mean = new double[size];
        var buffer = new float[2 * size];
        for (var t = 0; t < frames; t++)
        {
            for (var i = 0; i < size; i++)
            {
                buffer[2 * i] = iq[2 * ((t * size) + i)] * window[i];
                buffer[(2 * i) + 1] = iq[(2 * ((t * size) + i)) + 1] * window[i];
            }

            fft.Forward(buffer);
            power[t] = new double[size];
            for (var k = 0; k < size; k++)
            {
                var p = ((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
                power[t][(k + (size / 2)) % size] = p;
                mean[(k + (size / 2)) % size] += p / frames;
            }
        }

        var binHz = rate / size;
        int Bin(double hz) => Math.Clamp((int)Math.Round((hz / binHz) + (size / 2)), 1, size - 2);
        var noise = Percentile(mean.AsSpan(Bin(-0.4 * rate), Bin(0.4 * rate) - Bin(-0.4 * rate)), 0.2);
        int lo = Bin(lowHz), hi = Bin(highHz);
        double signal = 0;
        for (var k = lo; k <= hi; k++)
        {
            signal += Math.Max(0, mean[k] - noise);
        }

        if (signal <= 0 || noise <= 0)
        {
            return (0, 0);
        }

        var candidates = Enumerable.Range(lo, hi - lo + 1)
            .Where(k => mean[k] > 20 * noise && mean[k] >= mean[k - 1] && mean[k] >= mean[k + 1])
            .OrderByDescending(k => mean[k])
            .ToList();
        var taken = new List<int>();
        double steady = 0;
        foreach (var k in candidates)
        {
            if (taken.Any(t => Math.Abs(t - k) <= 2))
            {
                continue;
            }

            taken.Add(k);
            double s1 = 0, s2 = 0;
            for (var t = 0; t < frames; t++)
            {
                var p = power[t][k - 1] + power[t][k] + power[t][k + 1];
                s1 += p;
                s2 += p * p;
            }

            var m = s1 / frames;
            var cv = Math.Sqrt(Math.Max(0, (s2 / frames) - (m * m))) / m;
            if (cv < 0.25)
            {
                steady += Math.Max(0, mean[k - 1] + mean[k] + mean[k + 1] - (3 * noise));
            }
        }

        var count = 0;
        foreach (var k in taken)
        {
            double s1 = 0, s2 = 0;
            for (var t = 0; t < frames; t++)
            {
                var p = power[t][k - 1] + power[t][k] + power[t][k + 1];
                s1 += p;
                s2 += p * p;
            }

            var m = s1 / frames;
            count += Math.Sqrt(Math.Max(0, (s2 / frames) - (m * m))) / m < 0.25 ? 1 : 0;
        }

        return (Math.Min(1, steady / signal), count);
    }

    /// <summary>
    /// How many of a row of tones sound at once, on average by power: MFSK sends one at a time
    /// (near 1), a chord or parallel tones several. Each tone is read with a rectangular window one tone
    /// spacing long, so that the others on the grid fall in its nulls, every quarter of that; a
    /// moment counts the fewest tones over four such windows in a row, one of which lies close
    /// to an MFSK symbol's own, so a change of tone between symbols is not taken for two at once.
    /// The noise is taken off each tone's power rather than tones judged on or off, so weak
    /// tones still count, as the share of the power they carry.
    /// Null when there is no row, or too few moments with a tone on.
    /// </summary>
    /// <param name="noise">Noise power per sample, as the averaged spectrum's bins read it.</param>
    internal static double? TonesAtOnce(ReadOnlySpan<float> iq, double rate, double lowHz, double highHz, double? spacingHz, double noise)
    {
        if (spacingHz is not { } spacing || noise <= 0)
        {
            return null;
        }

        var n = iq.Length / 2;
        var length = (int)Math.Round(rate / spacing);
        var hop = Math.Max(1, length / 4);
        var frames = (n - length) / hop;
        if (length < 8 || frames < 80)
        {
            return null;
        }

        // Where the row sits: the offset of the grid that takes most power, over up to 2000 frames.
        (double[] Cos, double[] Sin) Phasors(double hz)
        {
            var w = -2 * Math.PI * hz / rate;
            return ([.. Enumerable.Range(0, length).Select(i => Math.Cos(w * i))], [.. Enumerable.Range(0, length).Select(i => Math.Sin(w * i))]);
        }

        double Power((double[] Cos, double[] Sin) p, ReadOnlySpan<float> iq, int start)
        {
            double re = 0, im = 0;
            for (var i = 0; i < length; i++)
            {
                double c = p.Cos[i], s = p.Sin[i];
                double x = iq[2 * (start + i)], y = iq[(2 * (start + i)) + 1];
                re += (x * c) - (y * s);
                im += (x * s) + (y * c);
            }

            return (re * re) + (im * im);
        }

        double[] Grid(double offset)
        {
            var first = Math.Ceiling((lowHz - offset) / spacing);
            var last = Math.Floor((highHz - offset) / spacing);
            return [.. Enumerable.Range(0, (int)Math.Max(0, last - first + 1)).Select(k => offset + ((first + k) * spacing))];
        }

        var survey = Math.Min(frames, 2000) / 4;
        var bestOffset = 0.0;
        var bestPower = -1.0;
        for (var step = 0; step < 16; step++)
        {
            var offset = step * spacing / 16;
            double surveyed = 0;
            foreach (var hz in Grid(offset))
            {
                var p = Phasors(hz);
                for (var t = 0; t < survey; t++)
                {
                    surveyed += Power(p, iq, t * 4 * hop);
                }
            }

            if (surveyed > bestPower)
            {
                bestPower = surveyed;
                bestOffset = offset;
            }
        }

        var tones = Grid(bestOffset);
        if (tones.Length < 2 || tones.Length > 40)
        {
            return null;
        }

        // Each tone's power less the noise, every frame.
        var noiseInWindow = noise * length;
        var phasors = tones.Select(Phasors).ToArray();
        var power = new double[tones.Length][];
        for (var j = 0; j < tones.Length; j++)
        {
            power[j] = new double[frames];
            for (var t = 0; t < frames; t++)
            {
                power[j][t] = Math.Max(0, Power(phasors[j], iq, t * hop) - noiseInWindow);
            }
        }

        // Each tone counted against its own level when on (the mean of its strongest fifth), so
        // tones of unequal strength (the transmitter, a selective fade) count alike; slots that
        // never stand clear of the noise are left out, or their noise would count as tones.
        var level = power.Select(p => p.OrderByDescending(v => v).Take(Math.Max(1, frames / 5)).Average()).ToArray();
        var used = Enumerable.Range(0, tones.Length).Where(j => level[j] > 2 * noiseInWindow).ToArray();
        if (used.Length < 2)
        {
            return null;
        }

        // Each frame: how many tones it amounts to (the total over the strongest: 1 for one tone,
        // k for k at their usual level), and the power it holds.
        var total = new double[frames];
        var strongest = new double[frames];
        var held = new double[frames];
        for (var t = 0; t < frames; t++)
        {
            foreach (var j in used)
            {
                var q = power[j][t] / level[j];
                total[t] += q;
                strongest[t] = Math.Max(strongest[t], q);
                held[t] += power[j][t];
            }
        }

        // Each moment: the frame of four in a row with the fewest (the one nearest an MFSK
        // symbol's own window), counted by its power, where the row stands clear of the noise
        // (the noise left over is about √tones windows' worth).
        var clear = 4 * noiseInWindow * Math.Sqrt(used.Length);
        double weighted = 0, weights = 0;
        var moments = 0;
        for (var t = 0; t + 4 <= frames; t += 2)
        {
            var best = -1;
            for (var u = t; u < t + 4; u++)
            {
                if (held[u] > clear && (best < 0 || total[u] / strongest[u] < total[best] / strongest[best]))
                {
                    best = u;
                }
            }

            if (best >= 0)
            {
                moments++;
                weighted += held[best] * (total[best] / strongest[best]);
                weights += held[best];
            }
        }

        return moments >= 40 ? weighted / weights : null;
    }

    /// <summary>
    /// An evenly spaced row of tones in the occupied band, measured on the whole band and on its
    /// widest part; the reading that finds more tones on its grid stands. A band in separate parts
    /// with bare noise between (Link-11 off air: the lone 605 Hz Doppler tone, the data block of 14
    /// tones, the 2915 Hz tone's two lines) is read whole by the distances between the parts and
    /// the edges of the gaps (its 110 Hz row came out 330 Hz); a part that takes in a lone tone
    /// with the row and stops short of another can be read the same way (Link-11 made here, its
    /// 605 Hz tone merged into the data block), where the whole band is read right.
    /// </summary>
    private static (double? SpacingHz, double Strength, int Tones) Comb(double[] smooth, int low, int high, double floor, double binHz)
    {
        var whole = CombIn(smooth, low, high, floor, binHz);
        var (a, b) = WidestPart(smooth, low, high, floor, binHz);
        if (a == low && b == high)
        {
            return whole;
        }

        var part = CombIn(smooth, a, b, floor, binHz);
        return part.Tones > whole.Tones ? part : whole;
    }

    /// <summary>
    /// The longest stretch of the band whose level, averaged over 100 Hz, stands 3 dB under the
    /// band's median but at least 1.5 and at most 4 dB over the floor (so only gaps down near the
    /// floor split it, not a fade's notch in a strong signal; gaps under 30 Hz bridged); the whole
    /// band if that is most of it or the stretch is too narrow to hold a row.
    /// </summary>
    private static (int Low, int High) WidestPart(double[] smooth, int low, int high, double floor, double binHz)
    {
        var width = high - low + 1;
        if (width < 3)
        {
            return (low, high);
        }

        var log = new double[width];
        for (var k = 0; k < width; k++)
        {
            log[k] = Math.Log10(Math.Max(smooth[low + k], floor));
        }

        var level = MovingAverage(log, Math.Max(3, (int)(100 / binHz)));
        var floorLog = Math.Log10(floor);
        var threshold = floorLog + Math.Clamp(Percentile(level, 0.5) - floorLog - 0.3, 0.15, 0.4);
        var gap = Math.Max(1, (int)(30 / binHz));
        int bestLow = 0, bestHigh = -1, start = -1, lastOn = -1;
        for (var k = 0; k <= width; k++)
        {
            var on = k < width && level[k] >= threshold;
            if (on && (start < 0 || k - lastOn > gap))
            {
                start = k;
            }

            if (on)
            {
                lastOn = k;
            }

            if (start >= 0 && (k == width || (!on && k - lastOn > gap)))
            {
                if (lastOn - start > bestHigh - bestLow)
                {
                    (bestLow, bestHigh) = (start, lastOn);
                }

                start = -1;
            }
        }

        var part = (bestHigh - bestLow + 1) * binHz;
        return part >= 300 && bestHigh - bestLow + 1 < 0.9 * width ? (low + bestLow, low + bestHigh) : (low, high);
    }

    /// <summary>
    /// An evenly spaced row of tones: the autocorrelation of the log spectrum over 50–400 Hz lags
    /// (prominence over the half lag, where a comb has its trough), then the tones on that grid
    /// standing 6 dB over the floor.
    /// </summary>
    private static (double? SpacingHz, double Strength, int Tones) CombIn(double[] smooth, int low, int high, double floor, double binHz)
    {
        var width = high - low + 1;
        var minLag = (int)Math.Ceiling(50 / binHz);
        var maxLag = Math.Min((int)(400 / binHz), width / 2);
        if (maxLag <= minLag + 2)
        {
            return (null, 0, 0);
        }

        var x = new double[width];
        for (var k = 0; k < width; k++)
        {
            x[k] = Math.Log10(Math.Max(smooth[low + k], floor));
        }

        // Only the ripple: the log spectrum less its own 450 Hz moving average (the band's overall shape).
        var trend = MovingAverage(x, Math.Max(3, (int)(450 / binHz)));
        for (var k = 0; k < width; k++)
        {
            x[k] -= trend[k];
        }

        double R(int lag)
        {
            double sum = 0;
            for (var k = 0; k + lag < width; k++)
            {
                sum += x[k] * x[k + lag];
            }

            return sum / (width - lag);
        }

        var r0 = R(0);
        if (r0 <= 0)
        {
            return (null, 0, 0);
        }

        var best = minLag;
        var bestValue = double.MinValue;
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            var v = R(lag);
            if (v > bestValue && v > R(lag - 1) && v >= R(lag + 1))
            {
                bestValue = v;
                best = lag;
            }
        }

        // The fundamental, if the best lag is a multiple of it.
        foreach (var m in new[] { 4, 3, 2 })
        {
            if (best / m >= minLag && R(best / m) >= 0.6 * bestValue)
            {
                best /= m;
                bestValue = R(best);
                break;
            }
        }

        // Contrast on the grid: the level at the tones over the level halfway between them, in the
        // middle 80 % of the band (the edges roll off), for the grid phase that gives the most.
        var inner0 = low + (width / 10);
        var inner1 = high - (width / 10);
        double bestContrast = 0;
        var bestPhase = 0;
        for (var phase = 0; phase < best; phase++)
        {
            double sum = 0;
            var count = 0;
            for (var t = inner0 + phase; t + best <= inner1; t += best)
            {
                var mid = t + (best / 2);
                sum += Math.Log10(Math.Max(smooth[t], floor)) - (0.5 * (Math.Log10(Math.Max(smooth[mid], floor)) + Math.Log10(Math.Max(smooth[Math.Max(low, mid - best)], floor))));
                count++;
            }

            if (count >= 1 && sum / count > bestContrast)
            {
                bestContrast = sum / count;
                bestPhase = phase;
            }
        }

        var contrastDb = 10 * bestContrast;
        var strength = Math.Clamp(contrastDb / 6, 0, 1);

        // The grid as the tones lie: the autocorrelation peak is broad (a lag a bin or two off drifts
        // tens of hertz across a long row), so each grid point's strongest bin within a fifth of the
        // spacing is found, and a straight line through those well over the floor gives the spacing
        // and the grid.
        var start = inner0 + bestPhase;
        start -= best * ((start - low) / best);
        int Strongest(double at, int reach)
        {
            var centre = (int)Math.Round(at);
            var found = Math.Clamp(centre, low, high);
            for (var k = Math.Max(low, centre - reach); k <= Math.Min(high, centre + reach); k++)
            {
                found = smooth[k] > smooth[found] ? k : found;
            }

            return found;
        }

        double origin = start, spacing = best;
        var seen = new List<(double Index, double Bin)>();
        for (var i = 0; start + (i * best) <= high; i++)
        {
            var k = Strongest(start + (i * best), Math.Max(1, best / 5));
            if (smooth[k] >= 6 * floor)
            {
                seen.Add((i, k));
            }
        }

        if (seen.Count >= 3)
        {
            var mi = seen.Average(p => p.Index);
            var mk = seen.Average(p => p.Bin);
            var sii = seen.Sum(p => (p.Index - mi) * (p.Index - mi));
            var slope = seen.Sum(p => (p.Index - mi) * (p.Bin - mk)) / sii;
            if (Math.Abs(slope - best) <= 0.1 * best)
            {
                (spacing, origin) = (slope, mk - (slope * mi));
            }
        }

        // Tones on that grid: each the strongest bin within a tenth of the spacing of its point (a
        // net's stations sit a few hertz apart), 6 dB over the floor (averaged over many spectra,
        // noise does not get there; a net on a third of the time does not get much further) and
        // 3 dB over the mean level halfway to its neighbours. The row is the longest run of them,
        // one missing tone bridged (a fade's notch): a lone tone on the same grid but apart from
        // the row (Link-11's 605 and 2915 Hz tones), or a strong tone's sideband on the next grid
        // point, is not one of its tones.
        var tones = 0;
        var near = Math.Max(1, (int)(spacing / 10));
        origin -= spacing * Math.Floor((origin - low) / spacing);
        int run = 0, missing = 0;
        for (var at = origin; at <= high + 0.5; at += spacing)
        {
            var peak = smooth[Strongest(at, near)];
            var between = 0.5 * (smooth[Math.Clamp((int)Math.Round(at - (spacing / 2)), low, high)] + smooth[Math.Clamp((int)Math.Round(at + (spacing / 2)), low, high)]);
            if (peak >= 4 * floor && peak >= 2 * between)
            {
                run = missing <= 1 ? run + 1 : 1;
                missing = 0;
                tones = Math.Max(tones, run);
            }
            else if (run > 0 && ++missing > 1)
            {
                run = 0;
            }
        }

        return (spacing * binHz, strength, tones);
    }

    /// <summary>On frames at least <paramref name="frames"/> from a burst edge (edges are transients, not symbols).</summary>
    private static bool[] Eroded(bool[] on, int frames)
    {
        var result = new bool[on.Length];
        for (var i = 0; i < on.Length; i++)
        {
            result[i] = on[i];
            for (var d = -frames; d <= frames && result[i]; d++)
            {
                var j = i + d;
                result[i] = j < 0 || j >= on.Length || on[j];
            }
        }

        return result;
    }

    /// <summary>
    /// Removes the mean of the on samples and zeroes the off ones, so the bursts themselves (a
    /// line at the burst rate) do not swamp the symbol-rate line.
    /// </summary>
    private static void OnlyWhileOn(double[] x, bool[] on, int frame)
    {
        double sum = 0;
        long count = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var f = i / frame;
            if (f < on.Length && on[f])
            {
                sum += x[i];
                count++;
            }
        }

        var mean = count > 0 ? sum / count : 0;
        for (var i = 0; i < x.Length; i++)
        {
            var f = i / frame;
            x[i] = f < on.Length && on[f] ? x[i] - mean : 0;
        }
    }

    private static double[] Welch(ReadOnlySpan<float> iq, int size)
    {
        var fft = new Fft(size);
        var window = Fft.BlackmanHarris(size);
        var windowPower = window.Sum(w => (double)w * w);
        var sum = new double[size];
        var buffer = new float[2 * size];
        var segments = 0;
        for (var start = 0; start + size <= iq.Length / 2; start += size / 2)
        {
            for (var i = 0; i < size; i++)
            {
                buffer[2 * i] = iq[2 * (start + i)] * window[i];
                buffer[(2 * i) + 1] = iq[(2 * (start + i)) + 1] * window[i];
            }

            fft.Forward(buffer);
            for (var k = 0; k < size; k++)
            {
                var shifted = (k + (size / 2)) % size;
                sum[shifted] += ((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
            }

            segments++;
        }

        // Scaled so that a bin of white noise reads its total power (sum over bins / size = mean power).
        for (var k = 0; k < size; k++)
        {
            sum[k] /= Math.Max(1, segments) * windowPower;
        }

        return sum;
    }

    /// <summary>Peaks 10 dB over the floor and 6 dB over their ±40 Hz neighbourhood, strongest 12.</summary>
    private static List<int> Peaks(double[] smooth, int lo, int hi, double floor, double binHz)
    {
        var reach = Math.Max(3, (int)(40 / binHz));
        var gap = Math.Max(2, (int)(6 / binHz));
        var found = new List<int>();
        for (var k = lo + 1; k < hi; k++)
        {
            if (smooth[k] < 10 * floor || smooth[k] < smooth[k - 1] || smooth[k] < smooth[k + 1])
            {
                continue;
            }

            var a = Math.Max(lo, k - reach);
            var b = Math.Min(hi, k + reach);
            var neighbourhood = smooth.AsSpan(a, b - a + 1).ToArray();
            if (smooth[k] >= 4 * Percentile(neighbourhood, 0.5))
            {
                found.Add(k);
            }
        }

        var kept = new List<int>();
        foreach (var k in found.OrderByDescending(k => smooth[k]))
        {
            if (kept.All(o => Math.Abs(o - k) >= gap))
            {
                kept.Add(k);
            }

            if (kept.Count == 12)
            {
                break;
            }
        }

        kept.Sort();
        return kept;
    }

    /// <param name="noiseGain">Power out over power in for white noise (Σh²).</param>
    private static float[] BandFilter(ReadOnlySpan<float> iq, double rate, double offsetHz, double halfWidthHz, out double noiseGain)
    {
        var mixed = new float[iq.Length];
        new Nco(offsetHz, rate).MixDown(iq, mixed);
        var transition = Math.Max(halfWidthHz * 0.5, 20);
        var taps = FirDesign.LowPass(Math.Min(FirDesign.TapsForTransition(transition / rate), 1001) | 1, (halfWidthHz + (transition / 2)) / rate);
        noiseGain = taps.Sum(h => (double)h * h);
        var output = new float[iq.Length];
        new ComplexFirDecimator(taps, 1).Process(mixed, output);
        return output;
    }

    /// <summary>
    /// Which 10 ms frames hold the signal. A strong signal is on where a frame stands 6 dB over
    /// the noise (and within 15 dB of its loudest frames, so echoes and weaker neighbours do not
    /// count). A weak one cannot be judged frame by frame: at a few dB the noise alone scatters
    /// one frame's power by more than the signal adds. So its power is first averaged over a
    /// window long enough to hold the scatter to about 12 %, then compared with the noise's
    /// mean plus four times that scatter; the edges of each burst, smeared by the averaging,
    /// are then placed again on the frame powers (<see cref="PlaceEdges"/>).
    /// </summary>
    /// <param name="noiseInBand">The noise floor times the nominal filter width (the strong rule's reference).</param>
    /// <param name="noiseThrough">Mean noise power through the band filter.</param>
    /// <param name="noiseBandwidthHz">Equivalent noise bandwidth of the band filter.</param>
    private static bool[] OnFrames(double[] power, double p90, double noiseInBand, double noiseThrough, double noiseBandwidthHz)
    {
        var closeGap = (int)Math.Ceiling(0.03 / FrameSeconds);
        bool[] on;
        if (p90 >= 8 * noiseThrough)
        {
            var threshold = Math.Max(4 * noiseInBand, p90 / 30);
            on = [.. power.Select(p => p > threshold)];
            Close(on, closeGap);
            return on;
        }

        var seconds = Math.Clamp(70 / Math.Max(1, noiseBandwidthHz), 0.03, 0.5);
        var width = Math.Max(1, (int)Math.Round(seconds / FrameSeconds)) | 1;
        var scatter = 1 / Math.Sqrt(noiseBandwidthHz * width * FrameSeconds);
        var averaged = MovingAverage(power, width);
        var level = Math.Max(noiseThrough * (1 + (4 * scatter)), p90 / 30);
        on = [.. averaged.Select(p => p > level)];
        // A dip shorter than the averaging window is the noise's scatter, not a break.
        Close(on, Math.Max(closeGap, width));

        // The averaging smears each edge over the whole window, so the bursts found so far run
        // long at both ends. Each edge is placed again on the frame powers themselves.
        var bursts = new List<(int Start, int End)>();
        for (var f = 0; f < on.Length; f++)
        {
            if (on[f] && (f == 0 || !on[f - 1]))
            {
                var end = f;
                while (end + 1 < on.Length && on[end + 1])
                {
                    end++;
                }

                bursts.Add((f, end));
                f = end;
            }
        }

        var placed = new bool[on.Length];
        for (var b = 0; b < bursts.Count; b++)
        {
            var (start, end) = bursts[b];
            var earliest = b > 0 ? bursts[b - 1].End + 1 : 0;
            var latest = b + 1 < bursts.Count ? bursts[b + 1].Start - 1 : on.Length - 1;
            var (newStart, newEnd) = PlaceEdges(power, start, end, earliest, latest, width, noiseThrough);
            for (var f = newStart; f <= newEnd; f++)
            {
                placed[f] = true;
            }
        }

        return placed;
    }

    /// <summary>
    /// Places a weak burst's edges, found roughly from averaged power, on the frame powers: the
    /// level halfway between the noise and the burst's own plateau (measured away from its edges)
    /// splits the frames, and each edge goes where the frames before it lie furthest below that
    /// level and those after it furthest above (the most likely place for a step, however much
    /// each frame scatters), searched within one averaging window of the rough edge.
    /// </summary>
    private static (int Start, int End) PlaceEdges(double[] power, int start, int end, int earliest, int latest, int width, double noise)
    {
        var core = power.AsSpan(start + (width / 2), Math.Max(0, end - start + 1 - (2 * (width / 2))));
        var plateau = core.Length >= 3 ? Percentile(core, 0.5) : Percentile(power.AsSpan(start, end - start + 1), 0.5);
        if (plateau <= noise)
        {
            return (start, end);
        }

        var middle = (noise + plateau) / 2;

        // Rising edge: the start that minimises the sum of (power − middle) over the frames before it.
        int a = Math.Max(earliest, start - width), b = Math.Min(end, start + width);
        double sum = 0, best = 0;
        var newStart = a;
        for (var t = a; t < b; t++)
        {
            sum += power[t] - middle;
            if (sum < best)
            {
                best = sum;
                newStart = t + 1;
            }
        }

        // Falling edge: the end that maximises the sum of (power − middle) from the earliest candidate.
        a = Math.Max(newStart, end - width);
        b = Math.Min(latest, end + width);
        sum = 0;
        best = double.NegativeInfinity;
        var newEnd = end;
        for (var t = a; t <= b; t++)
        {
            sum += power[t] - middle;
            if (sum > best)
            {
                best = sum;
                newEnd = t;
            }
        }

        return newEnd >= newStart ? (newStart, newEnd) : (start, end);
    }

    /// <summary>
    /// The <paramref name="q"/> quantile of the mean of <paramref name="count"/> independent
    /// exponential powers (a noise bin of an averaged spectrum), as a fraction of their mean
    /// (Wilson–Hilferty approximation of the chi-squared quantile).
    /// </summary>
    internal static double GammaQuantileOverMean(int count, double q)
    {
        var z = NormalQuantile(q);
        var v = 2.0 * Math.Max(1, count);
        var c = 2 / (9 * v);
        return Math.Max(0.05, Math.Pow(1 - c + (z * Math.Sqrt(c)), 3));
    }

    /// <summary>Standard normal quantile (Acklam's rational approximation, central region; ample for 0.02 ≤ q ≤ 0.98).</summary>
    private static double NormalQuantile(double q)
    {
        double[] a = [-39.69683028665376, 220.9460984245205, -275.9285104469687, 138.3577518672690, -30.66479806614716, 2.506628277459239];
        double[] b = [-54.47609879822406, 161.5858368580409, -155.6989798598866, 66.80131188771972, -13.28068155288572, 1];
        var x = q - 0.5;
        var r = x * x;
        double numerator = 0, denominator = 0;
        for (var i = 0; i < 6; i++)
        {
            numerator = (numerator * r) + a[i];
            denominator = (denominator * r) + b[i];
        }

        return x * numerator / denominator;
    }

    /// <summary>Fills gaps shorter than <paramref name="frames"/> (key clicks, fades) between on frames.</summary>
    private static void Close(bool[] on, int frames)
    {
        var last = -1;
        for (var i = 0; i < on.Length; i++)
        {
            if (!on[i])
            {
                continue;
            }

            if (last >= 0 && i - last - 1 <= frames)
            {
                for (var j = last + 1; j < i; j++)
                {
                    on[j] = true;
                }
            }

            last = i;
        }
    }

    private static (double Duty, int Bursts, double? Seconds, double? Period) Timing(bool[] on, double frameSeconds)
    {
        if (on.Length == 0)
        {
            return (0, 0, null, null);
        }

        var duty = on.Count(x => x) / (double)on.Length;
        var starts = new List<int>();
        var lengths = new List<int>();
        for (var i = 0; i < on.Length; i++)
        {
            if (on[i] && (i == 0 || !on[i - 1]))
            {
                var j = i;
                while (j < on.Length && on[j])
                {
                    j++;
                }

                // Bursts cut by the start or end of the capture give no length.
                if (i > 0 && j < on.Length)
                {
                    lengths.Add(j - i);
                }

                starts.Add(i);
            }
        }

        double? seconds = lengths.Count > 0 ? Median(lengths.Select(l => (double)l)) * frameSeconds : null;
        double? period = starts.Count > 2 ? Median(starts.Zip(starts.Skip(1), (a, b) => (double)(b - a))) * frameSeconds : null;
        return (duty, starts.Count, duty > 0.97 ? null : seconds, duty > 0.97 ? null : period);
    }

    /// <summary>
    /// The stretches between bursts (two frames clear of each): where they are, their power (each
    /// stretch less its own mean) and how long they last in all.
    /// </summary>
    private sealed record Gaps(bool[] Mask, double[] Power, double Seconds)
    {
        public static Gaps Between(bool[] on, double[] magnitude, int frame, double rate)
        {
            var mask = Eroded([.. on.Select(x => !x)], 2);
            var seconds = mask.Count(x => x) * frame / rate;
            var power = new double[magnitude.Length];
            if (seconds >= MinGapSeconds)
            {
                for (var i = 0; i < magnitude.Length; i++)
                {
                    power[i] = magnitude[i] * magnitude[i];
                }

                EachRunOwnMean(power, mask, frame);
            }

            return new Gaps(mask, power, seconds);
        }

        /// <summary>
        /// The noise between the bursts pulses at <paramref name="hz"/> (power-line buzz, say): a
        /// line there is the noise's, not the signal's.
        /// </summary>
        public bool PulseAt(double hz, double rate) => Seconds >= MinGapSeconds && StrengthAt(Power, rate, hz) >= NoiseLineDb;
    }

    /// <summary>Least time between bursts, in all, for the noise there to be measured.</summary>
    private const double MinGapSeconds = 2;

    /// <summary>Longer smoothings tried for the frequency-change line, in seconds.</summary>
    private static readonly double[] LongerSmoothings = [0.0025, 0.005, 0.010, 0.020];

    /// <summary>
    /// The symbol-rate line in the size of the frequency changes. The smoothing set by the bandwidth
    /// suits FSK and PSK, whose symbol rate is near their bandwidth; an MFSK signal is many times
    /// wider than its symbol rate, and so smoothed its frequency is mostly noise. Longer smoothings
    /// are tried too, shortest first (each only for lines at least three of its lengths apart), and
    /// one replaces the line so far when that is unclear, is the noise's own, is 6 dB weaker, or is
    /// slow enough for the longer smoothing to see and yet not what it sees. A line the noise shows
    /// between the bursts, in its frequency changes or its power (power-line buzz pulsing at twice
    /// the mains frequency, say), is not the signal's.
    /// </summary>
    private static SpectralLine? FrequencyRate(double[] instantaneous, double[] frequency, int smoothing, bool[] steady,
        Gaps gaps, int frame, double rate, double maxRate)
    {
        var (noise, noisePower, noiseSeconds) = gaps;

        SpectralLine? Measured(double[] smoothed, int length, double highest)
        {
            var line = Line(Changes(smoothed, length, steady, frame), rate, 3, highest);
            if (line is null || noiseSeconds < MinGapSeconds)
            {
                return line;
            }

            // At the line's own frequency. Buzz pulses stand out in the noise's power far more than
            // in its frequency, which jumps at every sample anyway.
            var inNoise = Math.Max(StrengthAt(Changes(smoothed, length, noise, frame, eachRun: true), rate, line.Value),
                StrengthAt(noisePower, rate, line.Value));
            return inNoise >= NoiseLineDb ? null : line;
        }

        var best = Measured(frequency, smoothing, maxRate);
        foreach (var seconds in LongerSmoothings)
        {
            var length = (int)Math.Round(seconds * rate);
            var highest = Math.Min(maxRate, 1 / (3 * seconds));
            if (length < 2 * smoothing || highest < 10)
            {
                continue;
            }

            if (Measured(MovingAverage(instantaneous, length), length, highest) is not { Clear: true } line)
            {
                continue;
            }

            // A real symbol rate would show at this smoothing too when it is slow enough for it to
            // see: a different clear line here contradicts the line so far (seen through less noise).
            var contradicts = best is { Clear: true } b && b.Value <= highest && Math.Abs(line.Value - b.Value) > 0.05 * b.Value;

            // The changes pulse at every symbol, so a line twice or three times another is its
            // harmonic: one at a half or a third of the line so far, as strong, is the clock.
            var fundamental = best is { Clear: true } h && new[] { 2.0, 3.0 }.Any(k => Math.Abs((k * line.Value) - h.Value) <= 0.02 * h.Value)
                && line.StrengthDb >= h.StrengthDb;
            if (best is not { Clear: true } || contradicts || fundamental || line.StrengthDb >= best.StrengthDb + 6)
            {
                best = line;
            }
        }

        return best;
    }

    /// <summary>
    /// A line the noise has this strongly, at the same frequency, is taken for the noise's. The
    /// bins of a gated, zero-padded spectrum are correlated, so the noise alone reaches 6–9 dB at
    /// a given frequency now and then; power-line buzz stood 18–24 dB in the gaps on the air.
    /// </summary>
    private const double NoiseLineDb = 10;

    /// <summary>
    /// How far the spectrum of a real sequence stands at <paramref name="hz"/> (three bins summed, as
    /// <see cref="Line"/> does) over its median within 2 Hz either side.
    /// </summary>
    internal static double StrengthAt(double[] x, double rate, double hz)
    {
        var size = Math.Min(NextPow2(x.Length), 1 << 20);
        var length = Math.Min(size, x.Length);
        var mean = x.Take(length).Average();
        var buffer = new float[2 * size];
        var window = Fft.BlackmanHarris(length);
        for (var i = 0; i < length; i++)
        {
            buffer[2 * i] = (float)((x[i] - mean) * window[i]);
        }

        new Fft(size).Forward(buffer);
        var binHz = rate / size;
        double P(int k) => ((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
        double Three(int k) => P(k - 1) + P(k) + P(k + 1);
        var centre = (int)Math.Round(hz / binHz);
        var reach = Math.Max(20, (int)(2 / binHz));
        if (centre - reach < 1 || centre + reach >= (size / 2) - 1)
        {
            return 0;
        }

        var neighbourhood = new List<double>();
        for (var k = centre - reach; k <= centre + reach; k++)
        {
            if (Math.Abs(k - centre) > 3)
            {
                neighbourhood.Add(Three(k));
            }
        }

        var at = Math.Max(Three(centre - 1), Math.Max(Three(centre), Three(centre + 1)));
        return 10 * Math.Log10(Math.Max(1e-12, at / Math.Max(1e-30, Median(neighbourhood))));
    }

    /// <summary>
    /// |f(t) − f(t − length)| where <paramref name="mask"/> holds (its mean removed, or with
    /// <paramref name="eachRun"/> each stretch's own), zero elsewhere.
    /// </summary>
    private static double[] Changes(double[] frequency, int length, bool[] mask, int frame, bool eachRun = false)
    {
        var changes = new double[frequency.Length];
        for (var i = length; i < frequency.Length; i++)
        {
            var f = i / frame;
            changes[i] = f < mask.Length && mask[f] ? Math.Abs(frequency[i] - frequency[i - length]) : 0;
        }

        if (eachRun)
        {
            EachRunOwnMean(changes, mask, frame);
        }
        else
        {
            OnlyWhileOn(changes, mask, frame);
        }

        return changes;
    }

    /// <summary>
    /// Removes from each stretch where <paramref name="mask"/> holds its own mean, and zeroes the
    /// rest. The gaps between regular bursts, each with one mean removed, would make a square wave
    /// with a line at every multiple of the burst rate; one of those can fall on any rate tested.
    /// </summary>
    private static void EachRunOwnMean(double[] x, bool[] mask, int frame)
    {
        var i = 0;
        while (i < x.Length)
        {
            var f = i / frame;
            if (f >= mask.Length || !mask[f])
            {
                x[i++] = 0;
                continue;
            }

            var end = i;
            while (end < x.Length && end / frame < mask.Length && mask[end / frame])
            {
                end++;
            }

            double sum = 0;
            for (var k = i; k < end; k++)
            {
                sum += x[k];
            }

            var mean = sum / (end - i);
            for (var k = i; k < end; k++)
            {
                x[k] -= mean;
            }

            i = end;
        }
    }

    /// <summary>Strongest line between <paramref name="minHz"/> and <paramref name="maxHz"/> in the spectrum of a real sequence.</summary>
    /// <summary>
    /// One impulse at each crossing between an FSK signal's two frequencies (with hysteresis of a
    /// quarter of the shift, at the instant it passed the midpoint), while the signal is on. Each
    /// counts the same however deep the fade, and crossings made by noise add no line.
    /// </summary>
    internal static double[] Crossings(double[] frequency, bool[] on, int frame)
    {
        var x = new double[frequency.Length];
        var values = frequency.Where((v, i) => i / frame < on.Length && on[i / frame]).ToArray();
        if (values.Length < 100)
        {
            return x;
        }

        var low = Percentile(values, 0.25);
        var high = Percentile(values, 0.75);
        var mid = 0.5 * (low + high);
        var hysteresis = 0.25 * (high - low);
        var state = 0;
        var crossed = -1;
        for (var i = 1; i < frequency.Length; i++)
        {
            var f = i / frame;
            if (f >= on.Length || !on[f])
            {
                state = 0;
                crossed = -1;
                continue;
            }

            if ((frequency[i - 1] - mid) * (frequency[i] - mid) <= 0)
            {
                crossed = i;
            }

            var side = frequency[i] > mid + hysteresis ? 1 : frequency[i] < mid - hysteresis ? -1 : 0;
            if (side != 0 && side != state)
            {
                if (state != 0 && crossed > 0)
                {
                    x[crossed] = 1;
                }

                state = side;
            }
        }

        return x;
    }

    /// <param name="fundamental">An impulse train has lines at every multiple of its clock: rank each
    /// frequency by its line plus the lines at twice and three times it, so the clock beats lines
    /// beside it (no partners at their multiples), half the clock (no line of its own) and its
    /// own multiples (missing the clock's line).</param>
    internal static SpectralLine? Line(double[] x, double rate, double minHz, double maxHz, bool fundamental = false)
    {
        var size = Math.Min(NextPow2(x.Length), 1 << 20);
        var mean = x.Take(size).Average();
        var buffer = new float[2 * size];
        var window = Fft.BlackmanHarris(Math.Min(size, x.Length));
        for (var i = 0; i < Math.Min(size, x.Length); i++)
        {
            buffer[2 * i] = (float)((x[i] - mean) * window[i]);
        }

        new Fft(size).Forward(buffer);
        var binHz = rate / size;
        var a = Math.Max(2, (int)(minHz / binHz));
        var b = Math.Min(size / 2 - 2, (int)(maxHz / binHz));
        if (b <= a + 8)
        {
            return null;
        }

        var top = fundamental ? Math.Min(size / 2 - 1, (3 * b) + 2) : b + 1;
        var p = new double[top + 1];
        for (var k = a - 1; k <= top; k++)
        {
            p[k] = ((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
        }

        // Sum three bins so a line between bins is not split.
        double Three(int k) => k + 1 <= top ? p[k - 1] + p[k] + p[k + 1] : 0;
        var best = a;
        double bestScore = 0;
        var score = new double[b + 1];
        for (var k = a; k <= b; k++)
        {
            score[k] = Three(k) + (fundamental ? Enumerable.Range((2 * k) - 1, 3).Max(Three) + Enumerable.Range((3 * k) - 1, 3).Max(Three) : 0);
            if (score[k] > bestScore)
            {
                bestScore = score[k];
                best = k;
            }
        }

        // A clean comb scores the same at the clock and at its multiples: take the lowest such
        // line (one of its own, as strong as half the best's), never a half-clock with no line.
        if (fundamental)
        {
            var bestLine = Three(best);
            for (var k = a + 1; k < best; k++)
            {
                if (score[k] >= 0.8 * bestScore && Three(k) >= 0.5 * bestLine && Three(k) >= Three(k - 1) && Three(k) >= Three(k + 1))
                {
                    best = k;
                    break;
                }
            }
        }

        var bestValue = Three(best);

        var reach = Math.Max(20, (int)(0.1 * best));
        var neighbourhood = new List<double>();
        for (var k = Math.Max(a, best - reach); k <= Math.Min(b, best + reach); k++)
        {
            if (Math.Abs(k - best) > 3)
            {
                neighbourhood.Add(p[k - 1] + p[k] + p[k + 1]);
            }
        }

        if (neighbourhood.Count == 0)
        {
            return null;
        }

        var median = Median(neighbourhood);
        var y0 = p[best - 1];
        var y1 = p[best];
        var y2 = p[best + 1];
        var denominator = y0 - (2 * y1) + y2;
        var delta = denominator == 0 ? 0 : 0.5 * (y0 - y2) / denominator;
        return new SpectralLine((best + Math.Clamp(delta, -0.5, 0.5)) * binHz, 10 * Math.Log10(Math.Max(1e-12, bestValue / Math.Max(1e-30, median))));
    }

    private static (int? Order, double StrengthDb) PskOrderOf(float[] y, int n, double rate, bool[] on, int frame)
    {
        // Decimate a little: the line sits near 0 Hz (the centre is known to a few Hz).
        foreach (var m in new[] { 2, 4, 8 })
        {
            var size = Math.Min(NextPow2(n), 1 << 19);
            var buffer = new float[2 * size];
            for (var i = 0; i < Math.Min(n, size); i++)
            {
                var f = i / frame;
                if (f >= on.Length || !on[f])
                {
                    continue;
                }

                var phase = Math.Atan2(y[(2 * i) + 1], y[2 * i]) * m;
                buffer[2 * i] = (float)Math.Cos(phase);
                buffer[(2 * i) + 1] = (float)Math.Sin(phase);
            }

            new Fft(size).Forward(buffer);
            var binHz = rate / size;
            var reach = (int)Math.Min(size / 4, m * 15 / binHz);
            double peak = 0;
            var values = new List<double>();
            for (var d = -reach; d <= reach; d++)
            {
                var k = (d + size) % size;
                var v = ((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
                peak = Math.Max(peak, v);
            }

            // Compare with the spectrum well away from the line.
            for (var k = size / 8; k < size * 3 / 8; k += Math.Max(1, size / 4096))
            {
                values.Add(((double)buffer[2 * k] * buffer[2 * k]) + ((double)buffer[(2 * k) + 1] * buffer[(2 * k) + 1]));
            }

            var strength = 10 * Math.Log10(Math.Max(1e-12, peak / Math.Max(1e-30, Median(values))));
            if (strength >= 25)
            {
                return (m, strength);
            }
        }

        return (null, 0);
    }

    /// <summary>
    /// Frequency levels from a histogram of the instantaneous frequency, 64 bins over the range:
    /// how many, their spacing, how sharply the frequency keeps to them, and its spread. A wide MFSK
    /// signal's tones, tens of hertz apart, merge in bins that coarse; a second histogram with bins
    /// at most <see cref="LevelBinHz"/> wide, which also keeps a rarer tone that stands alone, gives
    /// the count and spacing instead when it finds as many levels or more and they sit on an even
    /// ladder (three at least: two-tone FSK keeps the coarse histogram's figures).
    /// </summary>
    private static (int Levels, double? Spacing, double Sharpness, double Spread) Levels(double[] frequency, double[] magnitude, bool[] on, int frame, double rangeHz)
    {
        var (histogram, spread) = Histogram(frequency, magnitude, on, frame, rangeHz, 64);
        if (histogram is null)
        {
            return (0, null, 0, 0);
        }

        var h = MovingAverage(histogram, 3);
        var levels = PickLevels(h, lonePeaks: false);
        var binHz = 2 * rangeHz / 64;
        double? spacing = levels.Count >= 2 ? Median(levels.Zip(levels.Skip(1), (a, b) => (double)(b - a) * binHz)) : null;

        // Sharpness: the share of time near a level, against the share a smear over the occupied
        // bins would give (so eight levels filling the band do not count as sharp by default).
        var max = h.Max();
        double near = 0, occupied = 0;
        int nearBins = 0, occupiedBins = 0;
        for (var b = 0; b < h.Length; b++)
        {
            if (h[b] < 0.02 * max)
            {
                continue;
            }

            occupied += histogram[b];
            occupiedBins++;
            if (levels.Any(p => Math.Abs(p - b) <= 1))
            {
                near += histogram[b];
                nearBins++;
            }
        }

        var share = near / Math.Max(1e-30, occupied);
        var smear = nearBins / (double)Math.Max(1, occupiedBins);
        var sharpness = smear >= 1 ? 0 : (share - smear) / (1 - smear);

        var fineBins = Math.Min(256, (int)Math.Ceiling(2 * rangeHz / LevelBinHz));
        if (fineBins > 64 && Histogram(frequency, magnitude, on, frame, rangeHz, fineBins).Histogram is { } fine)
        {
            var hf = MovingAverage(fine, 3);
            var fineLevels = PickLevels(hf, lonePeaks: true);
            var fineHz = 2 * rangeHz / fineBins;
            if (fineLevels.Count >= levels.Count
                && Ladder(fineLevels.Select(p => Interpolated(hf, p) * fineHz).ToList()) is { Even: true, Spacing: { } ladder })
            {
                return (fineLevels.Count, ladder, Math.Clamp(sharpness, 0, 1), spread);
            }
        }

        return (levels.Count, spacing, Math.Clamp(sharpness, 0, 1), spread);
    }

    /// <summary>
    /// The power-weighted histogram of the frequency while on, <paramref name="bins"/> bins over
    /// ± <paramref name="rangeHz"/>, and the frequency's spread; no histogram when nothing was on.
    /// </summary>
    private static (double[]? Histogram, double Spread) Histogram(double[] frequency, double[] magnitude, bool[] on, int frame, double rangeHz, int bins)
    {
        var histogram = new double[bins];
        double s0 = 0, s1 = 0, s2 = 0;
        for (var i = 0; i < frequency.Length; i++)
        {
            var f = i / frame;
            if (f >= on.Length || !on[f])
            {
                continue;
            }

            var w = magnitude[i] * magnitude[i];
            s0 += w;
            s1 += w * frequency[i];
            s2 += w * frequency[i] * frequency[i];
            var b = (int)Math.Floor((frequency[i] + rangeHz) / (2 * rangeHz) * bins);
            if (b >= 0 && b < bins)
            {
                histogram[b] += w;
            }
        }

        return s0 <= 0 ? (null, 0) : (histogram, Math.Sqrt(Math.Max(0, (s2 / s0) - ((s1 / s0) * (s1 / s0)))));
    }

    /// <summary>
    /// The levels in a smoothed histogram: its peaks at a fifth of the highest or more, merged when
    /// there is no real dip between them. With <paramref name="lonePeaks"/> a lower peak counts too
    /// when it stands alone (the histogram falls to half its height or less on both sides before the
    /// next peak), as an MFSK signal's rarer tones do and the ripples on a smeared signal's hump do
    /// not; never one under 8% (a CW signal's keying leaves a 6% bump beside its one level, and the
    /// rarest tone of the 13-tone MFSK heard on 7106 kHz stood at 10%).
    /// </summary>
    private static List<int> PickLevels(double[] h, bool lonePeaks)
    {
        var max = h.Max();
        var floor = lonePeaks ? 0.08 : 0.2;
        var candidates = new List<int>();
        for (var b = 0; b < h.Length; b++)
        {
            var left = b == 0 ? 0 : h[b - 1];
            var right = b == h.Length - 1 ? 0 : h[b + 1];
            if (h[b] >= floor * max && h[b] >= left && h[b] > right && (candidates.Count == 0 || b - candidates[^1] >= 2))
            {
                candidates.Add(b);
            }
        }

        var peaks = new List<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var b = candidates[i];
            var from = i > 0 ? candidates[i - 1] : 0;
            var to = i + 1 < candidates.Count ? candidates[i + 1] : h.Length - 1;
            if (h[b] >= 0.2 * max
                || (Enumerable.Range(from, b - from + 1).Min(k => h[k]) <= 0.5 * h[b]
                    && Enumerable.Range(b, to - b + 1).Min(k => h[k]) <= 0.5 * h[b]))
            {
                peaks.Add(b);
            }
        }

        // Merge peaks with no real dip between them.
        var levels = new List<int>();
        foreach (var p in peaks)
        {
            if (levels.Count > 0)
            {
                var q = levels[^1];
                var dip = Enumerable.Range(q, p - q + 1).Min(b => h[b]);
                if (dip > 0.7 * Math.Min(h[p], h[q]))
                {
                    if (h[p] > h[q])
                    {
                        levels[^1] = p;
                    }

                    continue;
                }
            }

            levels.Add(p);
        }

        return levels;
    }

    /// <summary>Widest histogram bin for the frequency levels of a wide signal, in hertz.</summary>
    private const double LevelBinHz = 4;

    /// <summary>A peak's position between bins, from a parabola through it and its neighbours.</summary>
    private static double Interpolated(double[] h, int b)
    {
        if (b <= 0 || b >= h.Length - 1)
        {
            return b;
        }

        var denominator = h[b - 1] - (2 * h[b]) + h[b + 1];
        return denominator == 0 ? b : b + Math.Clamp(0.5 * (h[b - 1] - h[b + 1]) / denominator, -0.5, 0.5);
    }

    /// <summary>
    /// The spacing of the levels at <paramref name="positions"/> (ascending). With three or more that
    /// sit on an even ladder (numbered by the median gap, so a level missing between two counts as a
    /// step of two, and every level within a quarter step of it), the ladder's least-squares step and
    /// <c>Even</c>; otherwise the median gap.
    /// </summary>
    internal static (double? Spacing, bool Even) Ladder(IReadOnlyList<double> positions)
    {
        if (positions.Count < 2)
        {
            return (null, false);
        }

        var gap = Median(positions.Zip(positions.Skip(1), (a, b) => b - a));
        if (positions.Count < 3 || gap <= 0)
        {
            return (gap, false);
        }

        var steps = positions.Select(p => Math.Round((p - positions[0]) / gap)).ToArray();
        if (steps.Zip(steps.Skip(1), (a, b) => b - a).Any(d => d < 1)
            || positions.Select((p, i) => Math.Abs(p - positions[0] - (steps[i] * gap))).Max() > 0.25 * gap)
        {
            return (gap, false);
        }

        var ms = steps.Average();
        var mp = positions.Average();
        double sxy = 0, sxx = 0;
        for (var i = 0; i < steps.Length; i++)
        {
            sxy += (steps[i] - ms) * (positions[i] - mp);
            sxx += (steps[i] - ms) * (steps[i] - ms);
        }

        var slope = sxx > 0 ? sxy / sxx : gap;
        return positions.Select((p, i) => Math.Abs(p - mp - ((steps[i] - ms) * slope))).Max() <= 0.25 * slope ? (slope, true) : (gap, false);
    }

    /// <summary>Weakest ACF peak (excess over its neighbourhood) listed in <see cref="SignalFeatures.Repeats"/>.</summary>
    internal const double RepeatFloor = 0.03;

    /// <summary>
    /// The repeat periods of the signal: peaks of the autocorrelation of the complex signal and
    /// of its instantaneous frequency, each scored by how far it stands over its neighbourhood.
    /// Peaks at nearly the same lag are merged. A lag that is a multiple of a shorter period
    /// already listed is dropped unless it is clearly stronger than that period (a header or
    /// superframe repeating less often than the frames), because a P-periodic signal also
    /// correlates at 2P, 3P, … The strongest comes first.
    /// </summary>
    private static List<RepeatPeriod> Repeats(float[] y, int n, double rate, double[] frequency, bool[] on, int frame)
    {
        var minLag = Math.Max(2, (int)(0.004 * rate));
        var maxLag = Math.Min(n / 3, (int)(0.7 * rate));
        if (maxLag <= minLag * 2)
        {
            return [];
        }

        var complexR = Autocorrelation(y, n, complexInput: true);
        var centred = new float[2 * n];
        var mean = frequency.Where((_, i) => i / frame < on.Length && on[i / frame]).DefaultIfEmpty(0).Average();
        for (var i = 0; i < n; i++)
        {
            var f = i / frame;
            centred[2 * i] = f < on.Length && on[f] ? (float)(frequency[i] - mean) : 0;
        }

        var frequencyR = Autocorrelation(centred, n, complexInput: false);

        var candidates = new List<RepeatPeriod>();
        foreach (var r in new[] { complexR, frequencyR })
        {
            for (var lag = minLag; lag <= maxLag; lag++)
            {
                if (r[lag] < r[lag - 1] || r[lag] < r[lag + 1])
                {
                    continue;
                }

                var reach = Math.Max(4, lag / 4);
                var around = new List<double>();
                for (var k = Math.Max(minLag, lag - reach); k <= Math.Min(maxLag, lag + reach); k += Math.Max(1, reach / 40))
                {
                    if (Math.Abs(k - lag) > Math.Max(2, lag / 50))
                    {
                        around.Add(r[k]);
                    }
                }

                if (around.Count < 5)
                {
                    continue;
                }

                var excess = r[lag] - Median(around);
                if (excess > 0)
                {
                    candidates.Add(new RepeatPeriod(lag / rate * 1000, excess));
                }
            }
        }

        return DistinctPeriods(candidates, Math.Max(2, minLag / 2) / rate * 1000);
    }

    /// <summary>
    /// The candidates that are neither the same period as a stronger one (within 2 % or
    /// <paramref name="closeMs"/>) nor a multiple of a shorter listed one that they fail to beat
    /// by 5 %, strongest first, at most four. A strictly periodic signal correlates about as well at
    /// a multiple of its period (0.2 % better, measured), never clearly better; a slower structure
    /// of its own does (WEFAX's 500 ms line over its 20.8 ms pattern in fading: 11–18 % better).
    /// </summary>
    internal static List<RepeatPeriod> DistinctPeriods(IEnumerable<RepeatPeriod> candidates, double closeMs)
    {
        var merged = new List<RepeatPeriod>();
        foreach (var c in candidates.OrderByDescending(c => c.Strength))
        {
            if (!merged.Any(m => Math.Abs(m.Ms - c.Ms) <= Math.Max(closeMs, 0.02 * m.Ms)))
            {
                merged.Add(c);
            }
        }

        // Shortest first, so each multiple meets its base before being judged.
        var kept = new List<RepeatPeriod>();
        foreach (var c in merged.OrderBy(c => c.Ms))
        {
            var explained = kept.Any(p =>
            {
                var k = Math.Round(c.Ms / p.Ms);
                return k >= 2 && Math.Abs(c.Ms - (k * p.Ms)) <= Math.Max(closeMs, 0.03 * p.Ms)
                    && c.Strength < 1.05 * p.Strength;
            });
            if (!explained)
            {
                kept.Add(c);
            }
        }

        // A strictly periodic signal correlates as well at every multiple of its period, so the
        // strongest peak overall may be any of them: the first listed is the strongest that
        // survived, the period itself. When none reaches the floor that one still stands alone,
        // as the single Repeat always reported something.
        var result = kept.Where(p => p.Strength >= RepeatFloor).OrderByDescending(p => p.Strength).Take(4).ToList();
        return result.Count > 0 || kept.Count == 0 ? result : [kept.MaxBy(p => p.Strength)!];
    }

    /// <summary>|autocorrelation| normalised by lag 0, by FFT; lags up to n/2 are valid.</summary>
    private static double[] Autocorrelation(float[] x, int n, bool complexInput)
    {
        var size = NextPow2(2 * n);
        var buffer = new float[2 * size];
        Array.Copy(x, buffer, 2 * n);
        if (!complexInput)
        {
            for (var i = 0; i < n; i++)
            {
                buffer[(2 * i) + 1] = 0;
            }
        }

        var fft = new Fft(size);
        fft.Forward(buffer);
        for (var k = 0; k < size; k++)
        {
            var p = (buffer[2 * k] * buffer[2 * k]) + (buffer[(2 * k) + 1] * buffer[(2 * k) + 1]);
            buffer[2 * k] = p;
            buffer[(2 * k) + 1] = 0;
        }

        // The forward transform of a real power spectrum is the conjugate of the inverse (times
        // the size): the magnitude is all that is needed.
        fft.Forward(buffer);
        var zero = Math.Max(1e-30, Math.Sqrt((buffer[0] * buffer[0]) + (buffer[1] * buffer[1])));
        var r = new double[(n / 2) + 2];
        for (var lag = 0; lag < r.Length; lag++)
        {
            var re = buffer[2 * lag];
            var im = buffer[(2 * lag) + 1];

            // Fewer products overlap at longer lags: undo the triangular taper.
            r[lag] = Math.Sqrt((re * re) + (im * im)) / zero * n / Math.Max(1, n - lag);
        }

        return r;
    }

    internal static double[] MovingAverage(double[] x, int width)
    {
        var result = new double[x.Length];
        if (x.Length == 0)
        {
            return result;
        }

        width = Math.Max(1, width);
        var half = width / 2;
        var prefix = new double[x.Length + 1];
        for (var i = 0; i < x.Length; i++)
        {
            prefix[i + 1] = prefix[i] + x[i];
        }

        for (var i = 0; i < x.Length; i++)
        {
            var a = Math.Max(0, i - half);
            var b = Math.Min(x.Length, i + half + 1);
            result[i] = (prefix[b] - prefix[a]) / (b - a);
        }

        return result;
    }

    internal static double Percentile(ReadOnlySpan<double> values, double q)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        var copy = values.ToArray();
        Array.Sort(copy);
        return copy[Math.Clamp((int)(q * (copy.Length - 1)), 0, copy.Length - 1)];
    }

    internal static double Percentile(double[] values, double q) => Percentile(values.AsSpan(), q);

    internal static double Median(IEnumerable<double> values) => Percentile(values.ToArray(), 0.5);

    /// <summary>
    /// The squared coefficient of variation of a constant envelope's magnitude in complex Gaussian
    /// noise (Rician), at <paramref name="k"/> = signal over noise power: what noise alone adds to
    /// the envelope's spread. About 1/(2k) when strong, but no more than 4/π − 1 (pure noise) when
    /// weak, where 1/(2k) would take away more spread than the noise can cause.
    /// </summary>
    internal static double RicianCv2(double k)
    {
        k = Math.Max(0, k);
        // E[R] = √(πN/4)·L, L = (1 + k)·I0e(k/2) + k·I1e(k/2); E[R²] = N(1 + k).
        var l = ((1 + k) * BesselI0e(k / 2)) + (k * BesselI1e(k / 2));
        return Math.Max(0, ((1 + k) / (Math.PI / 4 * l * l)) - 1);
    }

    /// <summary>e^−x·I0(x), x ≥ 0 (Abramowitz and Stegun 9.8.1, 9.8.3).</summary>
    private static double BesselI0e(double x)
    {
        if (x < 3.75)
        {
            var t = (x / 3.75) * (x / 3.75);
            return Math.Exp(-x) * Poly(t, 1, 3.5156229, 3.0899424, 1.2067492, 0.2659732, 0.0360768, 0.0045813);
        }

        return Poly(3.75 / x, 0.39894228, 0.01328592, 0.00225319, -0.00157565, 0.00916281, -0.02057706, 0.02635537, -0.01647633, 0.00392377) / Math.Sqrt(x);
    }

    /// <summary>e^−x·I1(x), x ≥ 0 (Abramowitz and Stegun 9.8.2, 9.8.4).</summary>
    private static double BesselI1e(double x)
    {
        if (x < 3.75)
        {
            var t = (x / 3.75) * (x / 3.75);
            return Math.Exp(-x) * x * Poly(t, 0.5, 0.87890594, 0.51498869, 0.15084934, 0.02658733, 0.00301532, 0.00032411);
        }

        return Poly(3.75 / x, 0.39894228, -0.03988024, -0.00362018, 0.00163801, -0.01031555, 0.02282967, -0.02895312, 0.01787654, -0.00420059) / Math.Sqrt(x);
    }

    /// <summary>c0 + c1·x + c2·x² + …</summary>
    private static double Poly(double x, params double[] c)
    {
        var sum = 0.0;
        for (var i = c.Length - 1; i >= 0; i--)
        {
            sum = (sum * x) + c[i];
        }

        return sum;
    }

    internal static int NextPow2(int value)
    {
        var p = 1;
        while (p < value)
        {
            p <<= 1;
        }

        return p;
    }
}
