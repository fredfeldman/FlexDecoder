using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>A window of channel I/Q that starts with an HFDL prekey, cut out by <see cref="HfdlPreambleDetector"/>.</summary>
/// <param name="Burst">The window: from a little before the prekey to the end of the longest possible burst.</param>
/// <param name="FrequencyOffsetHz">Carrier offset measured on the prekey tone.</param>
/// <param name="PrekeyAt">Where the prekey was estimated to start, from the start of <see cref="Burst"/>.</param>
/// <param name="Score">Prekey tone power over the noise in its frequency bin (the detection statistic), dB.</param>
public sealed record HfdlPreambleBurst(Burst Burst, double FrequencyOffsetHz, TimeSpan PrekeyAt, double Score)
{
    /// <summary>What the decoder needs to skip its own carrier search and look for sync in the right place.</summary>
    public HfdlDecodeHint Hint => new(FrequencyOffsetHz, PrekeyAt);
}

/// <summary>Settings for <see cref="HfdlPreambleDetector"/>.</summary>
public sealed record HfdlPreambleDetectorOptions
{
    /// <summary>Largest carrier offset searched, ±Hz.</summary>
    public double MaxOffsetHz { get; init; } = 75;

    /// <summary>
    /// Detection threshold: tone power over the mean power per bin, as a ratio. On noise alone this
    /// triggers about once in 5 minutes, and the decoder rejects those windows.
    /// </summary>
    public double Threshold { get; init; } = 16;

    /// <summary>Time kept before the estimated prekey start.</summary>
    public TimeSpan LeadIn { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Time kept after the end of the longest burst.</summary>
    public TimeSpan Tail { get; init; } = TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// Finds HFDL bursts by their prekey: 448 symbols (249 ms) of unmodulated carrier, which after a
/// narrow filter is a tone standing far above the noise. The channel is filtered to ±110 Hz and
/// decimated to about 300 Hz, then a 64-point (213 ms) DFT over ±<see cref="HfdlPreambleDetectorOptions.MaxOffsetHz"/>
/// in 2.5 Hz steps is taken every 8 samples (27 ms). Each bin is compared with the window's
/// own mean power, so the test needs no noise-floor tracking. A tone of 249 ms gives up to
/// 64 (18 dB); one that lasts longer than 0.6 s is a carrier, not a prekey, and is ignored.
/// <para>
/// For each prekey the detector cuts a window long enough for the longest (4.2 s interleaver)
/// burst and passes it on once those samples have arrived, so results come about 5.5 s after
/// the prekey. Bursts that overlap each get their own window. Feed it any block sizes.
/// </para>
/// </summary>
public sealed class HfdlPreambleDetector
{
    private const double DetectRate = 300;
    private const int DftLength = 64;
    private const int Hop = 8;
    private const double BinStepHz = 2.5;
    private static readonly TimeSpan MaxTone = TimeSpan.FromMilliseconds(600);

    /// <summary>Prekey, preamble and 168 frames of the long interleaver.</summary>
    public static TimeSpan LongestBurst { get; } = new HfdlMode(300, LongInterleaver: true).Duration;

    private readonly HfdlPreambleDetectorOptions _options;
    private readonly ComplexFirDecimator _decimator;
    private readonly int _delayPairs; // decimator filter delay, input pairs
    private readonly double[] _binHz;
    private readonly Complex[,] _twiddle;

    // Decimated samples: the last DftLength.
    private readonly Complex[] _recent = new Complex[DftLength];
    private long _decimatedCount;
    private float[] _decimated = new float[256];

    // Input history for cutting windows.
    private readonly float[] _ring;
    private readonly int _ringPairs;

    // The tone in progress.
    private bool _inTone;
    private long _toneFirstHop;
    private double _bestScore;
    private double _bestHz;
    private long _bestWindowStart; // input pair of the best DFT window's first sample
    private long _lastPrekey = long.MinValue / 2;

    private readonly List<(long Start, long End, double Hz, long Prekey, double Score)> _pending = [];

    public HfdlPreambleDetector(double sampleRate, HfdlPreambleDetectorOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 2 * DetectRate);
        SampleRate = sampleRate;
        _options = options ?? new HfdlPreambleDetectorOptions();

        var decimation = Math.Max(1, (int)Math.Round(sampleRate / DetectRate));
        DecimatedRate = sampleRate / decimation;
        var taps = FirDesign.LowPass(FirDesign.TapsForTransition(80 / sampleRate), 110 / sampleRate);
        _decimator = new ComplexFirDecimator(taps, decimation);
        _delayPairs = (taps.Length - 1) / 2;
        Decimation = decimation;

        var bins = (int)Math.Floor(_options.MaxOffsetHz / BinStepHz);
        _binHz = [.. Enumerable.Range(-bins, (2 * bins) + 1).Select(b => b * BinStepHz)];
        _twiddle = new Complex[_binHz.Length, DftLength];
        for (var b = 0; b < _binHz.Length; b++)
        {
            for (var n = 0; n < DftLength; n++)
            {
                _twiddle[b, n] = Complex.FromPolarCoordinates(1, -2 * Math.PI * _binHz[b] * n / DecimatedRate);
            }
        }

        WindowPairs = (int)Math.Ceiling((_options.LeadIn + LongestBurst + _options.Tail).TotalSeconds * sampleRate);
        _ringPairs = WindowPairs + (int)(2 * sampleRate);
        _ring = new float[2 * _ringPairs];
    }

    public double SampleRate { get; }

    /// <summary>Rate the prekey search runs at, Hz.</summary>
    public double DecimatedRate { get; }

    private int Decimation { get; }

    /// <summary>Length of each window passed on, I/Q pairs.</summary>
    public int WindowPairs { get; }

    /// <summary>I/Q pairs processed so far.</summary>
    public long PairsProcessed { get; private set; }

    /// <summary>Processes interleaved channel I/Q (HFDL carrier at 0 Hz) and returns the windows now complete.</summary>
    public IReadOnlyList<HfdlPreambleBurst> Process(ReadOnlySpan<float> iq)
    {
        if (iq.Length % 2 != 0)
        {
            throw new ArgumentException("I/Q input must hold whole pairs.", nameof(iq));
        }

        List<HfdlPreambleBurst>? done = null;

        // Work in pieces no longer than the spare room in the ring, so nothing a pending window needs is overwritten.
        var spare = _ringPairs - WindowPairs;
        for (var offset = 0; offset < iq.Length; offset += 2 * spare)
        {
            var piece = iq.Slice(offset, Math.Min(2 * spare, iq.Length - offset));
            Store(piece);
            Search(piece);
            Emit(ref done, flush: false);
        }

        return done ?? (IReadOnlyList<HfdlPreambleBurst>)[];
    }

    /// <summary>Passes on windows still waiting for samples, cut short (end of a file, or the source stopping).</summary>
    public IReadOnlyList<HfdlPreambleBurst> Flush()
    {
        if (_inTone)
        {
            EndTone();
        }

        List<HfdlPreambleBurst>? done = null;
        Emit(ref done, flush: true);
        return done ?? (IReadOnlyList<HfdlPreambleBurst>)[];
    }

    private void Store(ReadOnlySpan<float> iq)
    {
        var pairs = iq.Length / 2;
        var at = (int)(PairsProcessed % _ringPairs);
        var first = Math.Min(pairs, _ringPairs - at);
        iq[..(2 * first)].CopyTo(_ring.AsSpan(2 * at));
        iq[(2 * first)..].CopyTo(_ring);
        PairsProcessed += pairs;
    }

    private void Search(ReadOnlySpan<float> iq)
    {
        var count = _decimator.OutputCountFor(iq.Length / 2) + 1;
        if (_decimated.Length < 2 * count)
        {
            _decimated = new float[2 * count];
        }

        var n = _decimator.Process(iq, _decimated);
        for (var i = 0; i < n; i++)
        {
            _recent[_decimatedCount % DftLength] = new Complex(_decimated[2 * i], _decimated[(2 * i) + 1]);
            _decimatedCount++;
            if (_decimatedCount >= DftLength && _decimatedCount % Hop == 0)
            {
                Test();
            }
        }
    }

    /// <summary>One DFT over the last 64 decimated samples.</summary>
    private void Test()
    {
        var first = _decimatedCount - DftLength;
        double energy = 0;
        for (var n = 0; n < DftLength; n++)
        {
            var v = _recent[(first + n) % DftLength];
            energy += (v.Real * v.Real) + (v.Imaginary * v.Imaginary);
        }

        var best = 0.0;
        var bestBin = 0;
        Span<double> power = stackalloc double[_binHz.Length];
        for (var b = 0; b < _binHz.Length; b++)
        {
            double re = 0, im = 0;
            for (var n = 0; n < DftLength; n++)
            {
                var v = _recent[(first + n) % DftLength];
                var w = _twiddle[b, n];
                re += (v.Real * w.Real) - (v.Imaginary * w.Imaginary);
                im += (v.Real * w.Imaginary) + (v.Imaginary * w.Real);
            }

            power[b] = (re * re) + (im * im);
            if (power[b] > best)
            {
                best = power[b];
                bestBin = b;
            }
        }

        // Power in the best bin over the mean power per bin; noise alone averages 1, a pure tone gives 64.
        var score = energy > 0 ? best / energy : 0;
        var hop = _decimatedCount / Hop;
        var hysteresis = _options.Threshold / 2;

        if (!_inTone)
        {
            if (score < _options.Threshold)
            {
                return;
            }

            _inTone = true;
            _toneFirstHop = hop;
            _bestScore = 0;
        }
        else if (score < hysteresis)
        {
            EndTone();
            return;
        }

        if (score > _bestScore)
        {
            _bestScore = score;
            _bestHz = Interpolate(power, bestBin);

            // Input pair at the centre of decimated sample `first`, less the filter delay.
            _bestWindowStart = ((first + 1) * Decimation) - 1 - _delayPairs;
        }
    }

    /// <summary>Peak frequency between grid points, from a parabola through the best bin and its neighbours.</summary>
    private double Interpolate(ReadOnlySpan<double> power, int bin)
    {
        if (bin == 0 || bin == power.Length - 1)
        {
            return _binHz[bin];
        }

        double a = Math.Sqrt(power[bin - 1]), b = Math.Sqrt(power[bin]), c = Math.Sqrt(power[bin + 1]);
        var denominator = a - (2 * b) + c;
        var shift = denominator == 0 ? 0 : 0.5 * (a - c) / denominator;
        return _binHz[bin] + (Math.Clamp(shift, -0.5, 0.5) * BinStepHz);
    }

    private void EndTone()
    {
        _inTone = false;
        var hops = (_decimatedCount / Hop) - _toneFirstHop;
        if (hops * Hop / DecimatedRate > MaxTone.TotalSeconds)
        {
            return; // a carrier, not a prekey
        }

        // The best window lies inside the 249 ms prekey, which is 36 ms longer: centre it.
        var slack = ((HfdlPhy.PrekeySymbols / HfdlPhy.SymbolRate) - (DftLength / DecimatedRate)) / 2;
        var prekey = _bestWindowStart - (long)(slack * SampleRate);

        // A tone broken by a fade or noise is one prekey, not two.
        if (prekey - _lastPrekey < 0.4 * SampleRate)
        {
            return;
        }

        _lastPrekey = prekey;
        var start = Math.Max(0, prekey - (long)(_options.LeadIn.TotalSeconds * SampleRate));
        var oldest = PairsProcessed - _ringPairs;
        start = Math.Max(start, oldest);
        _pending.Add((start, start + WindowPairs, _bestHz, prekey, _bestScore));
    }

    private void Emit(ref List<HfdlPreambleBurst>? done, bool flush)
    {
        for (var i = 0; i < _pending.Count; i++)
        {
            var (start, end, hz, prekey, score) = _pending[i];
            if (!flush && end > PairsProcessed)
            {
                continue;
            }

            var to = Math.Min(end, PairsProcessed);
            var samples = new float[2 * (to - start)];
            for (long p = start; p < to; p++)
            {
                var at = (int)(p % _ringPairs);
                samples[2 * (p - start)] = _ring[2 * at];
                samples[(2 * (p - start)) + 1] = _ring[(2 * at) + 1];
            }

            var burst = new Burst(
                start,
                samples,
                SampleRate,
                TimeSpan.FromSeconds((to - Math.Max(start, prekey)) / SampleRate),
                10 * Math.Log10(score),
                10 * Math.Log10(score),
                double.NaN);
            (done ??= []).Add(new HfdlPreambleBurst(burst, hz, TimeSpan.FromSeconds((prekey - start) / SampleRate), 10 * Math.Log10(score)));
            _pending.RemoveAt(i--);
        }
    }
}
