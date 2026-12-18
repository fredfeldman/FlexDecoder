using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>What is already known about a burst before decoding.</summary>
/// <param name="FrequencyOffsetHz">Carrier offset, Hz.</param>
/// <param name="PrekeyAt">Where the prekey starts, from the start of the window; null to search the whole window.</param>
public sealed record HfdlDecodeHint(double FrequencyOffsetHz, TimeSpan? PrekeyAt);

/// <summary>What happened to one burst.</summary>
public sealed record HfdlBurstResult(
    bool Synced,
    string? Failure,
    HfdlMode? Mode,
    double FrequencyOffsetHz,
    double SyncQuality,
    double ModeQuality,
    double SnrDb,
    HfdlFrame? Frame)
{
    /// <summary>The frame passed its CRC and <see cref="HfdlFrameCheck"/>.</summary>
    public bool Decoded => Frame?.Valid == true;

    /// <summary>Where the first A sequence was found, from the start of the window (after the receive filters' delay).</summary>
    public TimeSpan? SyncAt { get; init; }

    /// <summary>
    /// How fast the transmitter's symbol clock ran against ours, in parts per million, as measured
    /// from the probes (NaN if the burst never reached that step). The decoder resamples to follow it.
    /// </summary>
    public double ClockPpm { get; init; } = double.NaN;

    public static HfdlBurstResult Fail(string why, double freq = 0, double sync = 0) =>
        new(false, why, null, freq, sync, 0, double.NaN, null);
}

/// <summary>
/// Decodes one HFDL burst: channel I/Q centred on published frequency + 1440 Hz, as cut out by
/// the channel extractor and burst detector.
/// <list type="number">
/// <item>Carrier offset from the squared signal over the prekey (448 symbols of plain carrier).</item>
/// <item>Resample to 4 samples per symbol and apply the RRC (β = 0.31) matched filter.</item>
/// <item>Find the two A sequences; their phase difference refines the carrier offset.</item>
/// <item>Read the mode from M1's cyclic shift.</item>
/// <item>Per 45-symbol frame, estimate the channel from the 15 probe symbols, weight each data
/// symbol by it, descramble, soft-demap, deinterleave, combine repeats, Viterbi, check CRC.</item>
/// </list>
/// </summary>
public sealed class HfdlBurstDecoder
{
    private const int Sps = 4;
    private const double WorkRate = HfdlPhy.SymbolRate * Sps; // 7200 Hz

    /// <summary>
    /// Chance that noise alone passes sync in one window. Every false sync still has to pass the mode
    /// check and the CRC, so this sets wasted work, not false frames.
    /// </summary>
    public double FalseSyncRate { get; init; } = 1e-3;

    /// <summary>
    /// Whether a ground-station ID is known, for checking squitters (<see cref="HfdlFrameCheck"/>);
    /// null skips that check.
    /// </summary>
    public Func<int, bool>? IsKnownGroundStation { get; init; }

    /// <summary>Delay of the decoder's own resampler and matched filter at 12 kHz in, measured.</summary>
    internal const double FilterDelaySeconds = 0.0108;

    /// <summary>Symbol offset of the T×9 block from the start of the first A.</summary>
    private const int TOffset = HfdlPhy.PreambleSymbols - (HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols);

    private static readonly byte[] TBlock = [.. Enumerable.Range(0, HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols).Select(j => HfdlPhy.T[j % HfdlPhy.ProbeSymbols])];

    /// <summary>Minimum best/second-best M1 correlation to accept the mode.</summary>
    public double MinModeQuality { get; init; } = 2;

    /// <summary>
    /// Whether a burst the flat (one-tap) channel estimate fails on is tried again through
    /// <see cref="HfdlEqualiser"/>, first from the probes and then from every symbol of that decode
    /// re-encoded. For multipath; off only to measure what it adds.
    /// </summary>
    public bool Equalise { get; init; } = true;

    /// <summary>Whether the symbol clock drift is measured and followed. Off only to measure what it adds.</summary>
    public bool TrackClock { get; init; } = true;

    private static readonly float[] Rrc = FirDesign.RootRaisedCosine(Sps, HfdlPhy.RollOff, 8);

    /// <summary>With a prekey time, how far either side of where it puts the first A sync is searched.</summary>
    public static TimeSpan SyncSearch { get; } = TimeSpan.FromMilliseconds(150);

    /// <param name="iq">Interleaved I/Q of the burst.</param>
    /// <param name="sampleRate">Its rate; 12 kHz (the channel extractor's output) or any rate with a simple ratio to 7.2 kHz.</param>
    public HfdlBurstResult Decode(ReadOnlySpan<float> iq, double sampleRate) => Decode(iq, sampleRate, null);

    /// <summary>Decodes a window cut out by <see cref="HfdlPreambleDetector"/>, using what it measured.</summary>
    public HfdlBurstResult Decode(HfdlPreambleBurst burst) => Decode(burst.Burst.Samples, burst.Burst.SampleRate, burst.Hint);

    /// <param name="iq">Interleaved I/Q of the burst.</param>
    /// <param name="sampleRate">Its rate.</param>
    /// <param name="hint">Carrier offset and prekey time if already known; without it the carrier is
    /// estimated from 0.04–0.26 s into the window and sync is searched for throughout.</param>
    public HfdlBurstResult Decode(ReadOnlySpan<float> iq, double sampleRate, HfdlDecodeHint? hint)
    {
        var x = ToComplex(iq);
        if (x.Length < sampleRate * 0.6)
        {
            return HfdlBurstResult.Fail("too short for a preamble");
        }

        // 1. Coarse carrier offset from the prekey.
        var coarse = hint?.FrequencyOffsetHz ?? EstimateOffset(x, sampleRate);
        Rotate(x, -coarse, sampleRate);

        // 2. 4 samples per symbol, matched filter.
        var z = ToWorkRate(x, sampleRate);

        // 3. Sync: anywhere, or near where the prekey says the first A starts.
        var span = HfdlPhy.SequenceLength * Sps;
        var last = z.Length - (Sps * HfdlPhy.PreambleSymbols); // the whole preamble must fit
        if (last <= 0)
        {
            return HfdlBurstResult.Fail("too short for a preamble", coarse);
        }

        var lo = 0;
        var hi = last;
        if (hint?.PrekeyAt is { } prekeyAt)
        {
            var expected = (int)Math.Round(((prekeyAt.TotalSeconds + FilterDelaySeconds) * WorkRate) + (HfdlPhy.PrekeySymbols * Sps));
            var reach = (int)(SyncSearch.TotalSeconds * WorkRate);
            lo = Math.Clamp(expected - reach, 0, last);
            hi = Math.Clamp(expected + reach + 1, lo, last);
        }

        if (hi - lo < 8)
        {
            return HfdlBurstResult.Fail("too short for a preamble", coarse);
        }

        var sync = FindSync(z, lo, hi);
        var syncQuality = sync.Metric;
        if (syncQuality < SyncThreshold(hi - lo))
        {
            return HfdlBurstResult.Fail("no A sequence", coarse, syncQuality);
        }

        var a1 = sync.Index - lo;
        var corr = sync.A;
        // Residual offset: phase turned between the two A sequences (127 symbols apart).
        var residual = (corr[a1 + span] * Complex.Conjugate(corr[a1])).Phase / (2 * Math.PI * HfdlPhy.SequenceLength / HfdlPhy.SymbolRate);
        a1 += lo;
        Rotate(z, -residual, WorkRate);
        return Finish(z, a1, coarse + residual, syncQuality, null);
    }

    /// <summary>
    /// Measurement only: decodes as if sync were perfect. The carrier offset and mode are given, and the
    /// first A sequence is taken as the strongest correlation within 10 ms of <paramref name="firstA"/>.
    /// </summary>
    internal HfdlBurstResult DecodeWithKnownSync(ReadOnlySpan<float> iq, double sampleRate, double offsetHz, TimeSpan firstA, HfdlMode mode)
    {
        var x = ToComplex(iq);
        Rotate(x, -offsetHz, sampleRate);
        var z = ToWorkRate(x, sampleRate);
        var span = HfdlPhy.SequenceLength * Sps;
        var expected = (int)Math.Round(firstA.TotalSeconds * WorkRate);
        var reach = (int)(0.01 * WorkRate);
        var lo = Math.Clamp(expected - reach, 0, Math.Max(0, z.Length - span));
        var hi = Math.Clamp(expected + reach + 1, lo, Math.Max(0, z.Length - span));
        var corr = CorrelateA(z, lo, hi);
        return Finish(z, lo + ArgMax(corr), offsetHz, double.NaN, mode);
    }

    private HfdlBurstResult Finish(Complex[] z, int a1, double offset, double syncQuality, HfdlMode? knownMode)
    {
        var syncAt = TimeSpan.FromSeconds(a1 / WorkRate);
        if (knownMode is { } known)
        {
            return DecodeMode(z, a1, offset, syncQuality, double.NaN, known, syncAt);
        }

        // 4. Mode from M1.
        var scores = new Dictionary<int, double>();
        foreach (var shift in HfdlPhy.ModeByShift.Keys)
        {
            var sum = Complex.Zero;
            for (var j = 0; j < HfdlPhy.SequenceLength; j++)
            {
                sum += Symbol(z, a1, HfdlPhy.M1Offset + j) * HfdlPhy.Bpsk(HfdlPhy.MShifted(shift, j));
            }

            scores[shift] = sum.Magnitude;
        }

        var ranked = scores.OrderByDescending(kv => kv.Value).ToList();
        var modeQuality = ranked[0].Value / Math.Max(ranked[1].Value, 1e-12);
        if (modeQuality < MinModeQuality)
        {
            return new HfdlBurstResult(true, "mode unclear", null, offset, syncQuality, modeQuality, double.NaN, null) { SyncAt = syncAt };
        }

        return DecodeMode(z, a1, offset, syncQuality, modeQuality, HfdlPhy.ModeByShift[ranked[0].Key], syncAt);
    }

    private HfdlBurstResult DecodeMode(Complex[] z, int a1, double offset, double syncQuality, double modeQuality, HfdlMode mode, TimeSpan syncAt)
    {
        // Symbol clock drift: on air the symbols slip by up to 400 ppm against our clock (1½ symbols
        // over a 2.3 s burst). Resample so that every symbol is back where the preamble put it.
        var ppm = TrackClock ? ClockDrift(z, a1, mode) : 0;
        if (Math.Abs(ppm) >= MinClockPpm)
        {
            z = Warp(z, a1, ppm);
        }

        // 5. Timing: the sample nearest the symbol centre gives the cleanest probes; CRC breaks ties.
        var candidates = new[] { 0, -1, 1, -2, 2 }
            .Select(dt => (Start: a1 + dt, Snr: ProbeSnr(z, a1 + dt, mode)))
            .OrderByDescending(c => c.Snr)
            .ToList();

        // CRC-16 passes noise once in 65 536 tries, so a frame must also pass HfdlFrameCheck;
        // otherwise the next timing is tried.
        HfdlFrame? frame = null;
        var snr = double.NaN;
        foreach (var (start, candidateSnr) in candidates)
        {
            foreach (var attempt in Attempts(z, start, mode))
            {
                var checkedAttempt = attempt.CrcOk && HfdlFrameCheck.Problem(attempt, IsKnownGroundStation) is { } problem
                    ? attempt with { Rejected = problem }
                    : attempt;
                if (frame is null || checkedAttempt.Valid || (checkedAttempt.CrcOk && !frame.CrcOk))
                {
                    frame = checkedAttempt;
                    snr = candidateSnr;
                }

                if (checkedAttempt.Valid)
                {
                    break;
                }
            }

            if (frame!.Valid)
            {
                break;
            }
        }

        var failure = frame!.Valid ? null : frame.CrcOk ? $"CRC passed but rejected: {frame.Rejected}" : "CRC failed";
        return new HfdlBurstResult(true, failure, mode, offset, syncQuality, modeQuality,
            10 * Math.Log10(Math.Max(snr, 1e-12)), frame) { SyncAt = syncAt, ClockPpm = ppm };
    }

    /// <summary>Largest symbol clock error searched for, ± parts per million.</summary>
    private const double MaxClockPpm = 1000;

    /// <summary>Drift below this is left alone: under ¼ sample over a short burst, not worth an interpolation.</summary>
    private const double MinClockPpm = 15;

    /// <summary>
    /// The symbol clock error that gathers the most probe energy over the burst: |probe correlation|²
    /// summed over every probe block (and the T×9 block), with the symbols at a1 + d + 4s·(1 + ppm·10⁻⁶)
    /// and d up to 1½ samples either way in ¼-sample steps (coarser steps trade off against the
    /// slope and bias it). Non-coherent, so fading and the carrier do not matter.
    /// </summary>
    private static double ClockDrift(Complex[] z, int a1, HfdlMode mode)
    {
        var starts = new List<int> { HfdlPhy.PreambleSymbols - (HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols) };
        for (var f = 0; f < mode.Frames; f++)
        {
            starts.Add(HfdlPhy.PreambleSymbols + (f * HfdlPhy.SymbolsPerFrame) + HfdlPhy.DataSymbolsPerFrame);
        }

        double Energy(double ppm)
        {
            var best = 0.0;
            for (var d = -1.5; d <= 1.5; d += 0.25)
            {
                double sum = 0;
                foreach (var start in starts)
                {
                    var length = start == starts[0] ? HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols : HfdlPhy.ProbeSymbols;
                    var c = Complex.Zero;
                    for (var j = 0; j < length; j++)
                    {
                        var s = start + j;
                        c += Interpolate(z, a1 + d + (Sps * s * (1 + (ppm * 1e-6)))) * HfdlPhy.Bpsk(HfdlPhy.T[j % HfdlPhy.ProbeSymbols]);
                    }

                    sum += Power(c) / length;
                }

                best = Math.Max(best, sum);
            }

            return best;
        }

        // Coarse steps keep the last probe within ⅓ symbol of the best; then refine.
        var span = Sps * (double)(HfdlPhy.PreambleSymbols + (mode.Frames * HfdlPhy.SymbolsPerFrame));
        var step = Math.Max(5, Math.Round(0.6 / span * 1e6 / 5) * 5);
        var bestPpm = 0.0;
        var bestEnergy = Energy(0);
        for (var ppm = -MaxClockPpm; ppm <= MaxClockPpm; ppm += step)
        {
            var e = Energy(ppm);
            if (e > bestEnergy)
            {
                (bestEnergy, bestPpm) = (e, ppm);
            }
        }

        var centre = bestPpm;
        for (var ppm = centre - step; ppm <= centre + step; ppm += step / 4)
        {
            var e = Energy(ppm);
            if (e > bestEnergy)
            {
                (bestEnergy, bestPpm) = (e, ppm);
            }
        }

        return bestPpm;
    }

    /// <summary>z resampled so that what was at a1 + n·(1 + ppm·10⁻⁶) is at a1 + n.</summary>
    private static Complex[] Warp(Complex[] z, int a1, double ppm)
    {
        var ratio = 1 + (ppm * 1e-6);
        var output = new Complex[z.Length];
        for (var i = 0; i < output.Length; i++)
        {
            output[i] = Interpolate(z, a1 + ((i - a1) * ratio));
        }

        return output;
    }

    /// <summary>Catmull-Rom interpolation of z at a fractional index (zero outside).</summary>
    private static Complex Interpolate(Complex[] z, double t)
    {
        var i = (int)Math.Floor(t);
        var f = t - i;
        Complex At(int k) => k >= 0 && k < z.Length ? z[k] : Complex.Zero;
        var (p0, p1, p2, p3) = (At(i - 1), At(i), At(i + 1), At(i + 2));
        return p1 + (0.5 * f * (p2 - p0 + (f * ((2 * p0) - (5 * p1) + (4 * p2) - p3 + (f * ((3 * (p1 - p2)) + p3 - p0))))));
    }

    /// <summary>Frames from one timing: flat channel, then (if <see cref="Equalise"/>) equalised, then equalised again with the CIR from the last decode.</summary>
    private IEnumerable<HfdlFrame> Attempts(Complex[] z, int a1, HfdlMode mode)
    {
        var (frame, bits) = DecodeSoft(FlatSoft(z, a1, mode), mode);
        yield return frame;
        if (!Equalise)
        {
            yield break;
        }

        if (HfdlEqualiser.Soft(z, a1, mode, null) is not { } soft)
        {
            yield break;
        }

        (frame, bits) = DecodeSoft(soft, mode);
        yield return frame;
        if (HfdlEqualiser.Soft(z, a1, mode, HfdlBurstEncoder.DataSymbols(bits, mode)) is { } again)
        {
            yield return DecodeSoft(again, mode).Frame;
        }
    }

    /// <summary>Soft chips with one complex gain per probe block, linear in between.</summary>
    private static float[] FlatSoft(Complex[] z, int a1, HfdlMode mode)
    {
        var (h, noise) = ChannelEstimates(z, a1, mode);
        var soft = new float[mode.Chips];
        var chip = 0;
        var dataIndex = 0;
        for (var f = 0; f < mode.Frames; f++)
        {
            for (var i = 0; i < HfdlPhy.DataSymbolsPerFrame; i++)
            {
                // Linear between the probe blocks either side (centres 8 symbols before and 37 after).
                var w = (i + 8) / (double)HfdlPhy.SymbolsPerFrame;
                var channel = (h[f] * (1 - w)) + (h[f + 1] * w);
                var y = Symbol(z, a1, HfdlPhy.PreambleSymbols + (f * HfdlPhy.SymbolsPerFrame) + i);
                var weighted = y * Complex.Conjugate(channel) / noise;
                if (HfdlPhy.Scrambler[dataIndex % HfdlPhy.Scrambler.Length] == 1)
                {
                    weighted = -weighted;
                }

                Demap(weighted, mode.BitsPerSymbol, soft.AsSpan(chip, mode.BitsPerSymbol));
                chip += mode.BitsPerSymbol;
                dataIndex++;
            }
        }

        return soft;
    }

    /// <summary>Deinterleave, combine repeats, Viterbi: the frame and the decoded bits.</summary>
    private static (HfdlFrame Frame, byte[] Bits) DecodeSoft(float[] soft, HfdlMode mode)
    {
        var deinterleaved = HfdlCoding.Deinterleave(soft, mode);
        if (mode.Repetition > 1)
        {
            var combined = new float[deinterleaved.Length / mode.Repetition];
            for (var i = 0; i < combined.Length; i++)
            {
                for (var r = 0; r < mode.Repetition; r++)
                {
                    combined[i] += deinterleaved[(i * mode.Repetition) + r];
                }
            }

            deinterleaved = combined;
        }

        var bits = ConvolutionalCode.Decode(deinterleaved, mode.EncoderBits);
        return (HfdlFrame.From(HfdlCoding.ToOctets(bits)), bits);
    }

    /// <summary>
    /// Channel estimate from the T×9 preamble (index 0) and each frame's probe block (index f+1),
    /// plus the noise power from how far the probes miss their estimate.
    /// </summary>
    private static (Complex[] H, double Noise) ChannelEstimates(Complex[] z, int a1, HfdlMode mode)
    {
        var h = new Complex[mode.Frames + 1];
        var tStart = HfdlPhy.PreambleSymbols - (HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols);
        h[0] = ProbeEstimate(z, a1, tStart, HfdlPhy.TRepeats * HfdlPhy.ProbeSymbols);

        double noise = 0;
        var count = 0;
        for (var f = 0; f < mode.Frames; f++)
        {
            var start = HfdlPhy.PreambleSymbols + (f * HfdlPhy.SymbolsPerFrame) + HfdlPhy.DataSymbolsPerFrame;
            h[f + 1] = ProbeEstimate(z, a1, start, HfdlPhy.ProbeSymbols);
            for (var j = 0; j < HfdlPhy.ProbeSymbols; j++)
            {
                var e = (Symbol(z, a1, start + j) - (h[f + 1] * HfdlPhy.Bpsk(HfdlPhy.T[j]))).Magnitude;
                noise += e * e;
                count++;
            }
        }

        // Probes are averaged over 15 symbols, so the residual slightly underestimates the noise; harmless.
        return (h, Math.Max(noise / count, 1e-12));
    }

    private static double ProbeSnr(Complex[] z, int a1, HfdlMode mode)
    {
        var (h, noise) = ChannelEstimates(z, a1, mode);
        return h.Skip(1).Average(c => c.Magnitude * c.Magnitude) / noise;
    }

    private static Complex ProbeEstimate(Complex[] z, int a1, int start, int length)
    {
        var sum = Complex.Zero;
        for (var j = 0; j < length; j++)
        {
            sum += Symbol(z, a1, start + j) * HfdlPhy.Bpsk(HfdlPhy.T[j % HfdlPhy.ProbeSymbols]);
        }

        return sum / length;
    }

    /// <summary>Max-log soft bits (positive = 0) for BPSK/QPSK/8PSK, label = Gray(phase index), MSB first.</summary>
    internal static void Demap(Complex z, int bitsPerSymbol, Span<float> soft)
    {
        if (bitsPerSymbol == 1)
        {
            soft[0] = (float)(2 * z.Real);
            return;
        }

        var points = 1 << bitsPerSymbol;
        Span<double> corr = stackalloc double[points];
        for (var i = 0; i < points; i++)
        {
            var angle = 2 * Math.PI * i / points;
            corr[i] = (z.Real * Math.Cos(angle)) + (z.Imaginary * Math.Sin(angle));
        }

        for (var b = 0; b < bitsPerSymbol; b++)
        {
            var bit = bitsPerSymbol - 1 - b; // MSB first
            double best0 = double.NegativeInfinity, best1 = double.NegativeInfinity;
            for (var i = 0; i < points; i++)
            {
                if (((HfdlPhy.LabelOfPhase(i) >> bit) & 1) == 0)
                {
                    best0 = Math.Max(best0, corr[i]);
                }
                else
                {
                    best1 = Math.Max(best1, corr[i]);
                }
            }

            soft[b] = (float)(best0 - best1);
        }
    }

    private static Complex Symbol(Complex[] z, int a1, int symbol)
    {
        var i = a1 + (Sps * symbol);
        return i >= 0 && i < z.Length ? z[i] : Complex.Zero;
    }

    /// <summary>
    /// Sync metric at each candidate start of the first A: the power correlated with A, the second A
    /// 127 symbols later, and the 135-symbol T×9 block that ends the preamble, each over its own noise
    /// level (median power over the search, which the burst hardly moves). Noise alone gives a sum of
    /// three unit exponentials; the known parts of a burst add up even when one of them is faded.
    /// </summary>
    private static (int Index, double Metric, Complex[] A) FindSync(Complex[] z, int lo, int hi)
    {
        var span = HfdlPhy.SequenceLength * Sps;
        var a = CorrelateA(z, lo, hi + span);
        var t = Correlate(z, lo, hi, TBlock, Sps * TOffset);
        var noiseA = NoisePower(a);
        var noiseT = NoisePower(t);
        var best = 0;
        var bestMetric = double.NegativeInfinity;
        for (var k = 0; k < hi - lo; k++)
        {
            var m = ((Power(a[k]) + Power(a[k + span])) / noiseA) + (Power(t[k]) / noiseT);
            if (m > bestMetric)
            {
                bestMetric = m;
                best = k;
            }
        }

        return (lo + best, bestMetric, a);
    }

    /// <summary>
    /// Metric needed for sync: noise alone exceeds it somewhere in a search of <paramref name="positions"/>
    /// samples with probability <see cref="FalseSyncRate"/>. Neighbouring samples are correlated, so
    /// half as many independent tries are assumed; the tail of a sum of three unit exponentials is
    /// (1 + m + m²/2)·e^−m.
    /// </summary>
    internal double SyncThreshold(int positions)
    {
        var p = FalseSyncRate / Math.Max(1, positions / 2.0);
        double lo = 0, hi = 200;
        for (var i = 0; i < 60; i++)
        {
            var m = (lo + hi) / 2;
            var tail = (1 + m + (m * m / 2)) * Math.Exp(-m);
            (lo, hi) = tail > p ? (m, hi) : (lo, m);
        }

        return hi;
    }

    private static double Power(Complex c) => (c.Real * c.Real) + (c.Imaginary * c.Imaginary);

    /// <summary>Mean noise power from the median, which a few strong correlation peaks do not move (median of an exponential = mean · ln 2).</summary>
    private static double NoisePower(Complex[] c)
    {
        var p = new double[c.Length];
        for (var i = 0; i < p.Length; i++)
        {
            p[i] = Power(c[i]);
        }

        Array.Sort(p);
        return Math.Max(p.Length == 0 ? 0 : p[p.Length / 2] / Math.Log(2), 1e-24);
    }

    /// <summary>Correlation with BPSK <paramref name="bits"/> starting <paramref name="offset"/> samples after each z index from lo to hi.</summary>
    private static Complex[] Correlate(Complex[] z, int lo, int hi, byte[] bits, int offset)
    {
        var corr = new Complex[Math.Max(0, hi - lo)];
        for (var k = 0; k < corr.Length; k++)
        {
            double re = 0, im = 0;
            for (var j = 0; j < bits.Length; j++)
            {
                var i = lo + k + offset + (Sps * j);
                if (i >= z.Length)
                {
                    break;
                }

                var v = z[i];
                var sign = HfdlPhy.Bpsk(bits[j]);
                re += sign * v.Real;
                im += sign * v.Imaginary;
            }

            corr[k] = new Complex(re, im);
        }

        return corr;
    }

    /// <summary>Correlation with A starting at each z index from <paramref name="lo"/> to <paramref name="hi"/> (exclusive), indexed from lo.</summary>
    private static Complex[] CorrelateA(Complex[] z, int lo, int hi)
    {
        var corr = new Complex[Math.Max(0, hi - lo)];
        var n = corr.Length;
        Span<float> a = stackalloc float[HfdlPhy.SequenceLength];
        for (var j = 0; j < a.Length; j++)
        {
            a[j] = HfdlPhy.Bpsk(HfdlPhy.A[j]);
        }

        for (var k = 0; k < n; k++)
        {
            double re = 0, im = 0;
            for (var j = 0; j < a.Length; j++)
            {
                var i = lo + k + (Sps * j);
                if (i >= z.Length)
                {
                    break;
                }

                var v = z[i];
                re += a[j] * v.Real;
                im += a[j] * v.Imaginary;
            }

            corr[k] = new Complex(re, im);
        }

        return corr;
    }

    /// <summary>
    /// Carrier offset from the squared signal (which turns the prekey and any BPSK into a tone
    /// at twice the offset), refined over growing lags so each stage stays unambiguous.
    /// </summary>
    private static double EstimateOffset(Complex[] x, double rate)
    {
        var from = (int)(0.04 * rate);
        var to = Math.Min(x.Length, (int)(0.26 * rate));
        var squared = new Complex[to - from];
        for (var i = 0; i < squared.Length; i++)
        {
            squared[i] = x[from + i] * x[from + i];
        }

        double estimate = 0; // of twice the offset
        foreach (var lag in new[] { 1, 16, 128 })
        {
            var sum = Complex.Zero;
            for (var i = 0; i + lag < squared.Length; i++)
            {
                var a = squared[i] * Complex.FromPolarCoordinates(1, -2 * Math.PI * estimate * i / rate);
                var b = squared[i + lag] * Complex.FromPolarCoordinates(1, -2 * Math.PI * estimate * (i + lag) / rate);
                sum += b * Complex.Conjugate(a);
            }

            estimate += sum.Phase * rate / (2 * Math.PI * lag);
        }

        return estimate / 2;
    }

    private static Complex[] ToWorkRate(Complex[] x, double rate)
    {
        var interleaved = new float[x.Length * 2];
        for (var i = 0; i < x.Length; i++)
        {
            interleaved[2 * i] = (float)x[i].Real;
            interleaved[(2 * i) + 1] = (float)x[i].Imaginary;
        }

        float[] work;
        if (Math.Abs(rate - WorkRate) < 1e-6)
        {
            work = interleaved;
        }
        else
        {
            var (up, down) = Ratio(WorkRate, rate);
            work = new RationalResampler(up, down, rate, 1_500).Process(interleaved);
        }

        var filter = new ComplexFirDecimator(Rrc, 1);
        var filtered = new float[work.Length];
        var pairs = filter.Process(work, filtered);
        var z = new Complex[pairs];
        for (var i = 0; i < pairs; i++)
        {
            z[i] = new Complex(filtered[2 * i], filtered[(2 * i) + 1]);
        }

        return z;
    }

    private static (int Up, int Down) Ratio(double to, double from)
    {
        var a = (long)Math.Round(to);
        var b = (long)Math.Round(from);
        var g = (long)BigInteger.GreatestCommonDivisor(a, b);
        if (Math.Abs(a - to) > 1e-6 || Math.Abs(b - from) > 1e-6 || a / g > 64 || b / g > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(from), $"Cannot resample {from} Hz to {to} Hz with a small ratio.");
        }

        return ((int)(a / g), (int)(b / g));
    }

    private static Complex[] ToComplex(ReadOnlySpan<float> iq)
    {
        var x = new Complex[iq.Length / 2];
        for (var i = 0; i < x.Length; i++)
        {
            x[i] = new Complex(iq[2 * i], iq[(2 * i) + 1]);
        }

        return x;
    }

    private static void Rotate(Complex[] x, double hz, double rate)
    {
        var step = Complex.FromPolarCoordinates(1, 2 * Math.PI * hz / rate);
        var w = Complex.One;
        for (var i = 0; i < x.Length; i++)
        {
            x[i] *= w;
            w *= step;
            if ((i & 1023) == 1023)
            {
                w /= w.Magnitude;
            }
        }
    }

    private static int ArgMax(Complex[] c)
    {
        var best = 0;
        for (var i = 1; i < c.Length; i++)
        {
            if (c[i].Magnitude > c[best].Magnitude)
            {
                best = i;
            }
        }

        return best;
    }
}
