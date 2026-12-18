using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Wspr;

/// <summary>A decoded WSPR transmission.</summary>
/// <param name="FrequencyHz">Signal centre (between tones 1 and 2) relative to the window's 0 Hz.</param>
/// <param name="StartSeconds">Start of the first symbol after the window's first sample.</param>
/// <param name="DriftHzPerMinute">Linear frequency drift over the transmission.</param>
/// <param name="SnrDb">Signal-to-noise ratio in the 2500 Hz reference bandwidth.</param>
public sealed record WsprDecode(double FrequencyHz, double StartSeconds, double DriftHzPerMinute, double SnrDb, WsprMessage Message);

/// <summary>
/// Finds and decodes every WSPR transmission in a window of complex baseband: a spectrogram at
/// half-symbol and half-tone steps, a search over frequency, start and drift scored by the sync
/// vector (each symbol's sync bit says which pair of tones may carry it), then for the best
/// candidates a per-symbol demodulation refined in time, frequency and drift, noncoherent soft
/// bits, de-interleaving and Fano decoding. There is no CRC: a decode must also unpack to a
/// standard message and agree with most of the received symbols.
/// </summary>
public sealed class WsprDecoder
{
    /// <summary>Working rate: 375 Hz, so a symbol is exactly 256 samples.</summary>
    public const double Rate = 375;

    public const int Sps = 256;
    private const int Nfft = 2 * Sps;
    private const int Hop = Sps / 2;
    private const double BinHz = Rate / Nfft;          // half a tone
    private const int MaxCandidates = 40;
    private const double MinSync = 0.08;

    /// <summary>Drift searched, in half-tone bins over the whole transmission (about ±1.6 Hz/min).</summary>
    private const int MaxDriftBins = 4;

    private readonly double _sampleRate;
    private readonly double _halfWidthHz;
    private readonly Fft _fft = new(Nfft);
    private static readonly Complex[][] ToneKernels = BuildKernels();

    /// <param name="sampleRate">Rate of the samples given to <see cref="Decode"/>.</param>
    /// <param name="halfWidthHz">Signal centres searched either side of 0 Hz.</param>
    public WsprDecoder(double sampleRate, double halfWidthHz = 110)
    {
        _sampleRate = sampleRate;
        _halfWidthHz = halfWidthHz;
    }

    /// <summary>Soft-bit scale applied to the noncoherent log-likelihoods (1: as computed).</summary>
    public double LlrScale { get; set; } = 1;

    /// <summary>Most received data bits a decode may disagree with (of 162).</summary>
    public int MaxBitErrors { get; set; } = 60;

    public IReadOnlyList<WsprDecode> Decode(ReadOnlySpan<Complex> input)
    {
        var x = Resample(input);
        var frames = (x.Length - Sps) / Hop + 1;
        if (frames < (2 * WsprCodec.Symbols) + 1)
        {
            return [];
        }

        // Spectrogram, bins centred: index b ↔ (b − Nfft/2) · BinHz.
        var power = new float[frames, Nfft];
        var work = new float[2 * Nfft];
        for (var t = 0; t < frames; t++)
        {
            Array.Clear(work);
            for (var i = 0; i < Sps; i++)
            {
                var v = x[(t * Hop) + i];
                work[2 * i] = (float)v.Real;
                work[(2 * i) + 1] = (float)v.Imaginary;
            }

            _fft.Forward(work);
            for (var b = 0; b < Nfft; b++)
            {
                var k = (b + (Nfft / 2)) % Nfft;
                power[t, b] = (work[2 * k] * work[2 * k]) + (work[(2 * k) + 1] * work[(2 * k) + 1]);
            }
        }

        var candidates = Search(power, frames);
        // Strongest first, so a duplicate keeps the best copy.
        var decoded = new WsprDecode?[candidates.Count];
        Parallel.For(0, candidates.Count, i => decoded[i] = TryDecode(x, candidates[i]));
        var results = new List<WsprDecode>();
        foreach (var d in decoded)
        {
            if (d is not null && !results.Any(r => r.Message == d.Message))
            {
                results.Add(d);
            }
        }

        return results;
    }

    private readonly record struct Candidate(double ToneZeroHz, int StartSample, double DriftHz, double Sync);

    private List<Candidate> Search(float[,] power, int frames)
    {
        var lowBin = (Nfft / 2) + (int)Math.Ceiling((-_halfWidthHz - (1.5 * WsprCodec.ToneSpacingHz)) / BinHz);
        var highBin = (Nfft / 2) + (int)Math.Floor((_halfWidthHz - (1.5 * WsprCodec.ToneSpacingHz)) / BinHz);
        lowBin = Math.Max(lowBin, MaxDriftBins);
        highBin = Math.Min(highBin, Nfft - 7 - MaxDriftBins);
        var maxLag = frames - (2 * (WsprCodec.Symbols - 1)) - 1;

        var bestPerBin = new (double Sync, int Lag, int Drift)[Nfft];
        Parallel.For(lowBin, highBin + 1, f =>
        {
            var best = (Sync: double.MinValue, Lag: 0, Drift: 0);
            for (var d = -MaxDriftBins; d <= MaxDriftBins; d++)
            {
                for (var lag = 0; lag <= maxLag; lag++)
                {
                    double num = 0, den = 0;
                    for (var k = 0; k < WsprCodec.Symbols; k++)
                    {
                        var t = lag + (2 * k);
                        var fb = f + (int)Math.Round(d * (k - 80.5) / WsprCodec.Symbols);
                        double p0 = power[t, fb], p1 = power[t, fb + 2], p2 = power[t, fb + 4], p3 = power[t, fb + 6];
                        var m = (p1 + p3) - (p0 + p2);
                        num += WsprCodec.Sync[k] == 1 ? m : -m;
                        den += p0 + p1 + p2 + p3;
                    }

                    var s = den > 0 ? num / den : 0;
                    if (s > best.Sync)
                    {
                        best = (s, lag, d);
                    }
                }
            }

            bestPerBin[f] = best;
        });

        var list = new List<Candidate>();
        for (var f = lowBin; f <= highBin; f++)
        {
            var s = bestPerBin[f].Sync;
            if (s < MinSync)
            {
                continue;
            }

            var isPeak = true;
            for (var g = Math.Max(lowBin, f - 2); g <= Math.Min(highBin, f + 2) && isPeak; g++)
            {
                if (g != f && (bestPerBin[g].Sync > s || (bestPerBin[g].Sync == s && g < f)))
                {
                    isPeak = false;
                }
            }

            if (isPeak)
            {
                list.Add(new Candidate((f - (Nfft / 2)) * BinHz, bestPerBin[f].Lag * Hop, bestPerBin[f].Drift * BinHz, s));
            }
        }

        return [.. list.OrderByDescending(c => c.Sync).Take(MaxCandidates)];
    }

    private WsprDecode? TryDecode(Complex[] x, Candidate c)
    {
        // Refine start, frequency and drift on the sync metric, coarse to fine.
        var centre = c.ToneZeroHz + (1.5 * WsprCodec.ToneSpacingHz);
        var start = c.StartSample;
        var drift = c.DriftHz;
        var best = SyncOf(x, centre, start, drift);

        void Try(double f, int s, double d)
        {
            if (s < 0 || s + (WsprCodec.Symbols * Sps) > x.Length)
            {
                return;
            }

            var v = SyncOf(x, f, s, d);
            if (v > best)
            {
                best = v;
                centre = f;
                start = s;
                drift = d;
            }
        }

        foreach (var step in new[] { 32, 8 })
        {
            var s0 = start;
            for (var k = -4; k <= 4; k++)
            {
                Try(centre, s0 + (k * step), drift);
            }
        }

        foreach (var step in new[] { 0.2, 0.05 })
        {
            var f0 = centre;
            for (var k = -3; k <= 3; k++)
            {
                Try(f0 + (k * step), start, drift);
            }
        }

        var d0 = drift;
        for (var k = -4; k <= 4; k++)
        {
            Try(centre, start, d0 + (k * 0.25));
        }

        var s1 = start;
        for (var k = -3; k <= 3; k++)
        {
            Try(centre, s1 + (k * 2), drift);
        }

        // Soft bits from the two tones each symbol's sync bit allows.
        var p = SymbolPowers(x, centre, start, drift);
        double signal = 0, noise = 0;
        for (var k = 0; k < WsprCodec.Symbols; k++)
        {
            var s = WsprCodec.Sync[k];
            signal += p[k, s] + p[k, s + 2];
            noise += p[k, 1 - s] + p[k, 3 - s];
        }

        noise /= 2 * WsprCodec.Symbols;                                        // per tone
        var a2 = Math.Max((signal / WsprCodec.Symbols) - (2 * noise), 0.05 * noise); // signal power
        var a = Math.Sqrt(a2);
        var llr = new double[WsprCodec.Symbols];
        for (var j = 0; j < WsprCodec.Symbols; j++)
        {
            var s = WsprCodec.Sync[j];
            var r1 = Math.Sqrt(p[j, s + 2]);
            var r0 = Math.Sqrt(p[j, s]);
            llr[j] = LlrScale * (LnI0(2 * a * r1 / noise) - LnI0(2 * a * r0 / noise));
        }

        var source = new double[WsprCodec.Symbols];
        for (var i = 0; i < WsprCodec.Symbols; i++)
        {
            source[i] = llr[WsprCodec.Interleave[i]];
        }

        if (FanoDecoder.Decode(source) is not { } decoded || WsprCodec.Unpack(decoded.Bits) is not { } message)
        {
            return null;
        }

        // The decode must agree with most received data bits.
        var code = WsprCodec.Encode(decoded.Bits);
        var errors = 0;
        double toneSignal = 0;
        for (var i = 0; i < WsprCodec.Symbols; i++)
        {
            var j = WsprCodec.Interleave[i];
            if ((llr[j] > 0 ? 1 : 0) != code[i])
            {
                errors++;
            }

            toneSignal += p[j, WsprCodec.Sync[j] + (2 * code[i])];
        }

        if (errors > MaxBitErrors)
        {
            return null;
        }

        // SNR in 2500 Hz: per-sample signal power over noise density × 2500.
        var sig = Math.Max((toneSignal / WsprCodec.Symbols) - noise, 1e-3 * noise);
        var snr = 10 * Math.Log10(sig / (Sps * noise) * Rate / 2500);
        var duration = WsprCodec.Symbols * WsprCodec.SymbolSeconds;
        return new WsprDecode(centre, start / Rate, drift / duration * 60, snr, message);
    }

    /// <summary>Sync metric of a candidate: sync-signed tone-pair difference over total power.</summary>
    private static double SyncOf(Complex[] x, double centreHz, int start, double driftHz)
    {
        var p = SymbolPowers(x, centreHz, start, driftHz);
        double num = 0, den = 0;
        for (var k = 0; k < WsprCodec.Symbols; k++)
        {
            var m = (p[k, 1] + p[k, 3]) - (p[k, 0] + p[k, 2]);
            num += WsprCodec.Sync[k] == 1 ? m : -m;
            den += p[k, 0] + p[k, 1] + p[k, 2] + p[k, 3];
        }

        return den > 0 ? num / den : 0;
    }

    /// <summary>Power of each tone in each symbol, the signal mixed down to 0 Hz with its drift.</summary>
    private static double[,] SymbolPowers(Complex[] x, double centreHz, int start, double driftHz)
    {
        var p = new double[WsprCodec.Symbols, 4];
        var total = WsprCodec.Symbols * Sps;
        var mid = total / 2.0;
        var z = new Complex[Sps];
        for (var k = 0; k < WsprCodec.Symbols; k++)
        {
            // Frequency at the symbol's middle; phase continuous within the symbol.
            var n0 = k * Sps;
            var f = centreHz + (driftHz * ((n0 + (Sps / 2.0) - mid) / total));
            var step = Complex.FromPolarCoordinates(1, -2 * Math.PI * f / Rate);
            var rot = Complex.One;
            for (var n = 0; n < Sps; n++)
            {
                z[n] = x[start + n0 + n] * rot;
                rot *= step;
            }

            for (var t = 0; t < 4; t++)
            {
                var w = ToneKernels[t];
                double re = 0, im = 0;
                for (var n = 0; n < Sps; n++)
                {
                    var a = z[n];
                    var b = w[n];
                    re += (a.Real * b.Real) - (a.Imaginary * b.Imaginary);
                    im += (a.Real * b.Imaginary) + (a.Imaginary * b.Real);
                }

                p[k, t] = (re * re) + (im * im);
            }
        }

        return p;
    }

    /// <summary>e^(−j2π(t − 1.5)n/256): tone t relative to the signal centre.</summary>
    private static Complex[][] BuildKernels()
    {
        var k = new Complex[4][];
        for (var t = 0; t < 4; t++)
        {
            k[t] = new Complex[Sps];
            for (var n = 0; n < Sps; n++)
            {
                k[t][n] = Complex.FromPolarCoordinates(1, -2 * Math.PI * (t - 1.5) * n / Sps);
            }
        }

        return k;
    }

    /// <summary>ln I0(x), the noncoherent detector's log-likelihood (Abramowitz and Stegun 9.8.1–2).</summary>
    internal static double LnI0(double x)
    {
        x = Math.Abs(x);
        if (x < 3.75)
        {
            var t = x / 3.75;
            return Math.Log(Horner(t * t, SmallI0));
        }

        return x - (0.5 * Math.Log(x)) + Math.Log(Horner(3.75 / x, LargeI0));
    }

    private static readonly double[] SmallI0 = [1, 3.5156229, 3.0899424, 1.2067492, 0.2659732, 0.0360768, 0.0045813];
    private static readonly double[] LargeI0 = [0.39894228, 0.01328592, 0.00225319, -0.00157565, 0.00916281, -0.02057706, 0.02635537, -0.01647633, 0.00392377];

    private static double Horner(double x, double[] c)
    {
        var v = c[^1];
        for (var i = c.Length - 2; i >= 0; i--)
        {
            v = (v * x) + c[i];
        }

        return v;
    }

    /// <summary>The input at 375 Hz (linear interpolation when the channel rate differs).</summary>
    private Complex[] Resample(ReadOnlySpan<Complex> input)
    {
        if (Math.Abs(_sampleRate - Rate) < 1e-6)
        {
            return input.ToArray();
        }

        var ratio = _sampleRate / Rate;
        var n = (int)((input.Length - 1) / ratio);
        var y = new Complex[Math.Max(0, n)];
        for (var i = 0; i < y.Length; i++)
        {
            var pos = i * ratio;
            var j = (int)pos;
            var frac = pos - j;
            y[i] = (input[j] * (1 - frac)) + (input[Math.Min(j + 1, input.Length - 1)] * frac);
        }

        return y;
    }
}
