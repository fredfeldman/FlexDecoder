using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>A bootstrap found and read.</summary>
/// <param name="SampleIndex">Its first sample (the start of symbol 0's part C), counted at 6.144 MS/s from the first sample given.</param>
/// <param name="Info">What it signals.</param>
/// <param name="SnrDb">Signal-to-noise ratio in the bootstrap's 4.5 MHz, from how well its symbols match the expected sequences, dB.</param>
/// <param name="FrequencyOffsetHz">Carrier offset of the signal from the channel centre, Hz.</param>
public sealed record BootstrapDetection(long SampleIndex, BootstrapInfo Info, double SnrDb, double FrequencyOffsetHz);

/// <summary>
/// Finds and reads ATSC 3.0 bootstraps in a stream of I/Q at 6.144 MS/s.
/// </summary>
/// <remarks>
/// Detection uses the copies inside each symbol: part C (520 samples) is the end of part A, 2048
/// samples later, in symbol 0 and in every symbol after it, so their lag-2048 correlations add up
/// coherently at the bootstrap's start whatever the frequency offset (whose part within ±1.5 kHz
/// they also measure). A candidate is then confirmed against symbol 0: its part A, corrected for
/// that offset, is correlated with every version's sequence at each whole-subcarrier offset within
/// ±12 kHz; the best match gives the version, the offset and the exact timing. Each later symbol's
/// correlation peak gives its cyclic shift (the difference from the previous one carries its
/// signalling bits) and its sign shows the phase-inverted last symbol.
/// </remarks>
public sealed class BootstrapReceiver
{
    private const int N = Bootstrap.FftSize;
    private const int Lag = Bootstrap.ALength;
    private const int Window = Bootstrap.CLength;

    /// <summary>Where part C of symbols 0–3 starts, from the bootstrap's start.</summary>
    private static readonly int[] COffsets = [0, Bootstrap.SymbolLength + 504, (2 * Bootstrap.SymbolLength) + 504, (3 * Bootstrap.SymbolLength) + 504];

    /// <summary>Whole subcarriers of frequency offset searched either way (±12 kHz, plus ±1.5 kHz measured).</summary>
    public const int MaxIntegerOffset = 4;

    /// <summary>Samples needed beyond a candidate start: every symbol, plus room to correct the timing.</summary>
    private const int Lookahead = (Bootstrap.MaxSymbols * Bootstrap.SymbolLength) + N;

    /// <summary>
    /// Samples kept before the position being examined: a candidate's best start can lie 1040 behind
    /// it, and its timing correction move it up to 1024 further back.
    /// </summary>
    private const int History = 2 * N;

    private readonly Fft _fft = new(N);
    private readonly float[] _work = new float[2 * N];
    private readonly Complex[] _x = new Complex[N];
    private readonly IReadOnlyList<(int Major, int Minor)> _versions;

    private float[] _re = new float[1 << 16];
    private float[] _im = new float[1 << 16];
    private double[] _pRe = new double[1 << 16];
    private double[] _pIm = new double[1 << 16];
    private double[] _pE = new double[1 << 16];
    private long _base;      // absolute index of _re[0]
    private long _end;       // absolute index one past the last sample
    private long _pEnd;      // P computed for [_base, _pEnd)
    private double _sRe, _sIm, _sE;
    private int _sinceExact;
    private long _t;         // next position to examine

    private bool _inCandidate;
    private long _candidateEnd;
    private long _bestT;
    private double _bestMetric;

    /// <param name="versions">Versions to look for; all A/321 defines when null.</param>
    public BootstrapReceiver(IReadOnlyList<(int Major, int Minor)>? versions = null)
    {
        _versions = versions ?? Bootstrap.Versions;
    }

    /// <summary>Lag-correlation level (0–1) a bootstrap start must reach to be checked; noise alone stays near 0.02.</summary>
    public double DetectionThreshold { get; init; } = 0.12;

    /// <summary>Share of symbol 0's energy (0–1) that must match a version's sequence; noise alone gives under 0.01.</summary>
    public double MatchThreshold { get; init; } = 0.03;

    /// <summary>Candidates checked against the sequences.</summary>
    public long Candidates { get; private set; }

    /// <summary>Latest lag-correlation level, for a signal meter.</summary>
    public double LastMetric { get; private set; }

    /// <summary>Adds samples (interleaved I/Q at 6.144 MS/s) and returns the bootstraps completed in them.</summary>
    public IReadOnlyList<BootstrapDetection> Process(ReadOnlySpan<float> iq)
    {
        Append(iq);
        UpdateLagCorrelation();
        var found = new List<BootstrapDetection>();
        while (_t + Lookahead <= _end && _t + COffsets[^1] < _pEnd)
        {
            Examine(_t, found);
            _t++;
        }

        Compact();
        return found;
    }

    /// <summary>Drops everything: the next samples start an unrelated stream.</summary>
    public void Reset()
    {
        _base = _end = _pEnd = _t = 0;
        _sRe = _sIm = _sE = 0;
        _sinceExact = 0;
        _inCandidate = false;
    }

    private void Examine(long t, List<BootstrapDetection> found)
    {
        double pr = 0, pi = 0, e = 0;
        foreach (var offset in COffsets)
        {
            var i = (int)(t + offset - _base);
            pr += _pRe[i];
            pi += _pIm[i];
            e += _pE[i];
        }

        var metric = e > 0 ? Math.Sqrt((pr * pr) + (pi * pi)) / e : 0;
        LastMetric = metric;
        if (!_inCandidate)
        {
            if (metric < DetectionThreshold)
            {
                return;
            }

            _inCandidate = true;
            _candidateEnd = t + (2 * Window);
            _bestMetric = 0;
        }

        if (metric > _bestMetric)
        {
            _bestMetric = metric;
            _bestT = t;
        }

        if (t < _candidateEnd)
        {
            return;
        }

        _inCandidate = false;
        Candidates++;
        if (Confirm(_bestT) is { } detection)
        {
            found.Add(detection);
            _t = detection.SampleIndex + (detection.Info.SymbolCount * Bootstrap.SymbolLength) - 1;
        }
    }

    /// <summary>Checks a candidate start against the sequences and reads the bootstrap if it is one.</summary>
    private BootstrapDetection? Confirm(long t0)
    {
        var p = LagSum(t0);
        var fineOffsetHz = -Math.Atan2(p.Imaginary, p.Real) * Bootstrap.SampleRate / (2 * Math.PI * Lag);

        // Symbol 0 against every version and whole-subcarrier offset.
        var x0 = Spectrum(t0 + Window, fineOffsetHz, t0);
        var best = (Version: (Major: 0, Minor: 0), Shift: 0, Peak: default(Peak));
        foreach (var version in _versions)
        {
            var s0 = Bootstrap.Sequences(version.Major, version.Minor)[0];
            for (var shift = -MaxIntegerOffset; shift <= MaxIntegerOffset; shift++)
            {
                var peak = Correlate(x0, s0, shift);
                if (peak.Match > best.Peak.Match)
                {
                    best = (version, shift, peak);
                }
            }
        }

        if (best.Peak.Match < MatchThreshold)
        {
            return null;
        }

        // The peak sits at minus the delay of part A in the window: move the start onto it.
        var start = t0 + Signed(best.Peak.Index);
        if (start - _base < 0)
        {
            return null;
        }

        var offsetHz = fineOffsetHz + (best.Shift * Bootstrap.SubcarrierSpacingHz);
        var sequences = Bootstrap.Sequences(best.Version.Major, best.Version.Minor);
        var peaks = new List<Peak>();
        var last = -1;
        for (var n = 0; n < Bootstrap.MaxSymbols; n++)
        {
            var a = n == 0 ? start + Window : start + (n * Bootstrap.SymbolLength) + 1024;
            if (a + N > _end)
            {
                return null;
            }

            var peak = Correlate(Spectrum(a, offsetHz, start), sequences[n], 0);
            if (peak.Match < MatchThreshold / 2)
            {
                return null; // not a bootstrap symbol: the bootstrap ended without its inverted symbol
            }

            peaks.Add(peak);
            if (n > 0 && ((peak.Value * Complex.Conjugate(peaks[n - 1].Value)).Real < 0))
            {
                last = n;
                break;
            }
        }

        if (last < 3)
        {
            return null; // A/321 §6.1.1, §6.2.1: four symbols at least
        }

        var values = new int[last];
        for (var n = 1; n <= last; n++)
        {
            // Peak at −(M_n + timing error): the difference is the relative shift M̃_n.
            values[n - 1] = Bootstrap.ValueFromShift(peaks[n - 1].Index - peaks[n].Index);
        }

        var info = BootstrapInfo.FromSymbolValues(best.Version.Major, best.Version.Minor, values, last + 1);
        var match = Math.Clamp(peaks.Average(q => q.Match), 1e-6, 1 - 1e-6);
        var snrDb = 10 * Math.Log10(match / (1 - match));
        return new BootstrapDetection(start, info, snrDb, offsetHz);
    }

    private static int Signed(int index) => index >= N / 2 ? index - N : index;

    /// <summary>A correlation peak: where, its complex value, and the share of the energy it explains.</summary>
    private readonly record struct Peak(int Index, Complex Value, double Match);

    /// <summary>
    /// c(τ) = Σ X(k + shift)·conj(S(k))·e^(j2πkτ/N) over the active subcarriers; its peak and how much of
    /// the received energy on those subcarriers matches S.
    /// </summary>
    private Peak Correlate(Complex[] x, Complex[] s, int shift)
    {
        Array.Clear(_work);
        double energy = 0;
        for (var k = -Bootstrap.HalfWidth; k <= Bootstrap.HalfWidth; k++)
        {
            if (k == 0)
            {
                continue;
            }

            var bin = (k + N) % N;
            var xv = x[(k + shift + N) % N];
            energy += (xv.Real * xv.Real) + (xv.Imaginary * xv.Imaginary);
            var v = xv * Complex.Conjugate(s[bin]);
            // IFFT through the forward transform: load conj, transform, conj the result.
            _work[2 * bin] = (float)v.Real;
            _work[(2 * bin) + 1] = (float)-v.Imaginary;
        }

        _fft.Forward(_work);
        var bestIndex = 0;
        var bestPower = -1.0;
        for (var t = 0; t < N; t++)
        {
            var power = ((double)_work[2 * t] * _work[2 * t]) + ((double)_work[(2 * t) + 1] * _work[(2 * t) + 1]);
            if (power > bestPower)
            {
                bestPower = power;
                bestIndex = t;
            }
        }

        var value = new Complex(_work[2 * bestIndex], -_work[(2 * bestIndex) + 1]);
        var match = energy > 0 ? bestPower / (energy * (Bootstrap.ZcLength - 1)) : 0;
        return new Peak(bestIndex, value, match);
    }

    /// <summary>The FFT of N samples from <paramref name="start"/>, mixed down by <paramref name="offsetHz"/> with phase zero at <paramref name="phaseOrigin"/>.</summary>
    private Complex[] Spectrum(long start, double offsetHz, long phaseOrigin)
    {
        var w = new float[2 * N];
        var step = -2 * Math.PI * offsetHz / Bootstrap.SampleRate;
        var i0 = (int)(start - _base);
        for (var j = 0; j < N; j++)
        {
            var rotation = Complex.FromPolarCoordinates(1, step * (start + j - phaseOrigin));
            var v = new Complex(_re[i0 + j], _im[i0 + j]) * rotation;
            w[2 * j] = (float)v.Real;
            w[(2 * j) + 1] = (float)v.Imaginary;
        }

        _fft.Forward(w);
        for (var k = 0; k < N; k++)
        {
            _x[k] = new Complex(w[2 * k], w[(2 * k) + 1]);
        }

        return (Complex[])_x.Clone();
    }

    private Complex LagSum(long t)
    {
        double pr = 0, pi = 0;
        foreach (var offset in COffsets)
        {
            var i = (int)(t + offset - _base);
            pr += _pRe[i];
            pi += _pIm[i];
        }

        return new Complex(pr, pi);
    }

    private void Append(ReadOnlySpan<float> iq)
    {
        var pairs = iq.Length / 2;
        var used = (int)(_end - _base);
        if (used + pairs > _re.Length)
        {
            var size = _re.Length;
            while (used + pairs > size)
            {
                size *= 2;
            }

            Array.Resize(ref _re, size);
            Array.Resize(ref _im, size);
            Array.Resize(ref _pRe, size);
            Array.Resize(ref _pIm, size);
            Array.Resize(ref _pE, size);
        }

        for (var j = 0; j < pairs; j++)
        {
            _re[used + j] = iq[2 * j];
            _im[used + j] = iq[(2 * j) + 1];
        }

        _end += pairs;
    }

    /// <summary>
    /// P(u) = Σ_(j&lt;520) x(u+j)·conj(x(u+j+2048)) and the matching energy, kept running and
    /// recomputed exactly now and then so rounding cannot build up.
    /// </summary>
    private void UpdateLagCorrelation()
    {
        while (_pEnd + Lag + Window <= _end)
        {
            var u = (int)(_pEnd - _base);
            if (_pEnd == 0 || _sinceExact >= 8192)
            {
                _sRe = _sIm = _sE = 0;
                for (var j = 0; j < Window; j++)
                {
                    AddTerm(u + j, 1);
                }

                _sinceExact = 0;
            }
            else
            {
                AddTerm(u - 1, -1);
                AddTerm(u + Window - 1, 1);
                _sinceExact++;
            }

            _pRe[u] = _sRe;
            _pIm[u] = _sIm;
            _pE[u] = _sE;
            _pEnd++;
        }
    }

    private void AddTerm(int i, int sign)
    {
        double ar = _re[i], ai = _im[i], br = _re[i + Lag], bi = _im[i + Lag];
        _sRe += sign * ((ar * br) + (ai * bi));
        _sIm += sign * ((ai * br) - (ar * bi));
        _sE += sign * 0.5 * ((ar * ar) + (ai * ai) + (br * br) + (bi * bi));
    }

    /// <summary>Drops samples no longer needed, keeping <see cref="History"/> before the position being examined.</summary>
    private void Compact()
    {
        var drop = (int)Math.Max(0, Math.Min(_t - History, _pEnd - 1) - _base);
        if (drop < _re.Length / 2)
        {
            return;
        }

        var keep = (int)(_end - _base) - drop;
        Array.Copy(_re, drop, _re, 0, keep);
        Array.Copy(_im, drop, _im, 0, keep);
        var keepP = (int)(_pEnd - _base) - drop;
        Array.Copy(_pRe, drop, _pRe, 0, keepP);
        Array.Copy(_pIm, drop, _pIm, 0, keepP);
        Array.Copy(_pE, drop, _pE, 0, keepP);
        _base += drop;
    }
}
