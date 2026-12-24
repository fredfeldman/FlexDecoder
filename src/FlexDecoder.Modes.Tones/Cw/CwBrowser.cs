using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Tones.Cw;

/// <summary>
/// Finds and reads every Morse signal in a passband: a keyed carrier is a line that stands over
/// the averaged spectrum, and each line gets a <see cref="CwTrace"/>. What a trace reads is only
/// reported if it looks like Morse, so carriers, data and voice stay silent.
/// </summary>
public sealed class CwBrowser
{
    /// <summary>Traces read at once, at most.</summary>
    public const int MaxTraces = 30;

    private const double BinHz = 4;
    private const double SearchSeconds = 0.5;

    /// <summary>Input kept, so a new trace starts before the line was noticed.</summary>
    private const double HistorySeconds = 6;

    /// <summary>Spectra averaged, at most, and needed before the first search.</summary>
    private const int Averaged = 32;
    private const int FirstAveraged = 10;

    /// <summary>A line must stand this far over the noise around it: more until the average has settled.</summary>
    private const double FirstLineDb = 6;
    private const double LineDb = 4;

    /// <summary>Two carriers this close cannot be told apart.</summary>
    private const double ApartHz = 25;

    private const double EdgeHz = 30;

    private readonly double _rate;
    private readonly double _halfWidthHz;
    private readonly int _size;
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly double _windowEnergy;
    private readonly double[] _power;
    private readonly float[] _work;
    private readonly Complex[] _ring;
    private readonly List<CwTrace> _traces = [];
    private readonly List<(double Hz, long Until)> _rejected = [];
    private int _ringAt;
    private int _sinceSpectrum;
    private long _sinceSearch;
    private int _spectra;

    /// <param name="sampleRate">Rate of the complex input.</param>
    /// <param name="halfWidthHz">Signals are looked for within ±this of 0 Hz.</param>
    public CwBrowser(double sampleRate, double halfWidthHz)
    {
        _rate = sampleRate;
        _halfWidthHz = halfWidthHz;
        _size = (int)BitOperations.RoundUpToPowerOf2((uint)(sampleRate / BinHz));
        _fft = new Fft(_size);
        _window = Fft.BlackmanHarris(_size);
        _windowEnergy = _window.Sum(w => (double)w * w);
        _power = new double[_size];
        _work = new float[2 * _size];
        _ring = new Complex[(int)(HistorySeconds * sampleRate)];
    }

    /// <summary>Input samples so far.</summary>
    public long Samples { get; private set; }

    /// <summary>The signals being read now.</summary>
    public IReadOnlyList<CwTrace> Traces => _traces;

    /// <summary>Raised for every line of text.</summary>
    public event Action<CwLine>? LineDecoded;

    /// <summary>Every line with its quality, reported or not (for tuning).</summary>
    internal event Action<CwLine, CwLineQuality, bool>? LineJudged;

    public void Process(ReadOnlySpan<Complex> input)
    {
        // In steps no longer than half a spectrum, however the input is blocked.
        while (input.Length > 0)
        {
            var n = Math.Min(input.Length, (_size / 2) - _sinceSpectrum);
            Step(input[..n]);
            input = input[n..];
        }
    }

    private void Step(ReadOnlySpan<Complex> input)
    {
        foreach (var x in input)
        {
            _ring[_ringAt] = x;
            _ringAt = (_ringAt + 1) % _ring.Length;
        }

        Samples += input.Length;
        foreach (var trace in _traces)
        {
            trace.Process(input);
        }

        _sinceSpectrum += input.Length;
        _sinceSearch += input.Length;
        if (_sinceSpectrum >= _size / 2)
        {
            _sinceSpectrum = 0;
            if (Samples >= _size)
            {
                Spectrum();
            }
        }

        if (_sinceSearch >= SearchSeconds * _rate && _spectra >= FirstAveraged)
        {
            _sinceSearch = 0;
            Search();
        }
    }

    /// <summary>Ends every line and forgets every trace (input broke).</summary>
    public void Flush()
    {
        if (_traces.Count == 0 && _spectra is > 0 and < FirstAveraged)
        {
            Search();
        }

        foreach (var trace in _traces)
        {
            trace.Finish();
        }

        _traces.Clear();
        _rejected.Clear();
        Array.Clear(_ring);
        Array.Clear(_power);
        _ringAt = 0;
        _sinceSpectrum = 0;
        _sinceSearch = 0;
        _spectra = 0;
        Samples = 0;
    }

    /// <summary>Passes a line on if it is Morse, and says whether it was.</summary>
    internal bool Report(CwLine line, CwLineQuality quality, bool known)
    {
        var morse = quality.IsMorse(known);
        LineJudged?.Invoke(line, quality, morse);
        if (morse)
        {
            LineDecoded?.Invoke(line);
        }

        return morse;
    }

    private void Spectrum()
    {
        for (var i = 0; i < _size; i++)
        {
            var x = _ring[(_ringAt - _size + i + _ring.Length) % _ring.Length];
            _work[2 * i] = (float)(x.Real * _window[i]);
            _work[(2 * i) + 1] = (float)(x.Imaginary * _window[i]);
        }

        _fft.Forward(_work);
        _spectra++;
        var alpha = 1.0 / Math.Min(_spectra, Averaged);
        for (var i = 0; i < _size; i++)
        {
            var p = (_work[2 * i] * (double)_work[2 * i]) + (_work[(2 * i) + 1] * (double)_work[(2 * i) + 1]);
            _power[i] += alpha * (p - _power[i]);
        }
    }

    private void Search()
    {
        var binHz = _rate / _size;
        var reach = Math.Min((_size / 2) - 2, (int)(_halfWidthHz / binHz));
        var spectrum = new double[(2 * reach) + 1];
        for (var k = -reach; k <= reach; k++)
        {
            spectrum[k + reach] = _power[(k + _size) % _size];
        }

        var floor = Floor(spectrum, (int)(300 / binHz));
        var threshold = Math.Pow(10, (_spectra < Averaged ? FirstLineDb : LineDb) / 10);
        var lines = new List<(double Hz, double Power, double Floor)>();
        for (var i = 1; i < spectrum.Length - 1; i++)
        {
            var p = spectrum[i];
            if (floor[i] <= 0 || p < threshold * floor[i] || p < spectrum[i - 1] || p <= spectrum[i + 1])
            {
                continue;
            }

            double before = Math.Log(spectrum[i - 1] + 1e-30), at = Math.Log(p), after = Math.Log(spectrum[i + 1] + 1e-30);
            var bend = before - (2 * at) + after;
            var delta = Math.Abs(bend) < 1e-12 ? 0 : 0.5 * (before - after) / bend;
            lines.Add(((i - reach + delta) * binHz, p, floor[i]));
        }

        foreach (var trace in _traces)
        {
            var i = Math.Clamp((int)Math.Round(trace.FrequencyHz / binHz) + reach, 0, spectrum.Length - 1);
            trace.NoiseDensity = Density(floor[i]);

            // Follow a carrier that drifts.
            var near = lines.Where(l => Math.Abs(l.Hz - trace.FrequencyHz) < ApartHz / 2).OrderByDescending(l => l.Power).FirstOrDefault();
            if (near.Power > 0 && Math.Abs(near.Hz - trace.FrequencyHz) > 1)
            {
                trace.Retune(trace.FrequencyHz + (0.3 * (near.Hz - trace.FrequencyHz)));
            }
        }

        Prune();
        Complex[]? history = null;
        var strong = new List<(double Hz, double Power)>();
        foreach (var line in lines.OrderByDescending(l => l.Power))
        {
            if (strong.Any(s => InSkirt(line.Hz - s.Hz, line.Power / s.Power)))
            {
                continue;
            }

            strong.Add((line.Hz, line.Power));
            if (_traces.Count >= MaxTraces
                || Math.Abs(line.Hz) > _halfWidthHz - EdgeHz
                || _traces.Any(t => Math.Abs(t.FrequencyHz - line.Hz) < ApartHz)
                || _rejected.Any(r => Math.Abs(r.Hz - line.Hz) < ApartHz / 2))
            {
                continue;
            }

            var length = (int)Math.Min(_ring.Length, Samples);
            history ??= [.. Enumerable.Range(0, length).Select(i => _ring[(_ringAt - length + i + _ring.Length) % _ring.Length])];
            var trace = new CwTrace(this, _rate, line.Hz, Samples - length) { NoiseDensity = Density(line.Floor) };
            trace.Process(history);
            _traces.Add(trace);
        }
    }

    /// <summary>Noise power per hertz from the averaged power of a bin.</summary>
    private double Density(double binPower) => binPower / _windowEnergy / _rate;

    /// <summary>
    /// The noise around each bin: the lower part of the bins nearby, so a crowd of signals does
    /// not raise it, scaled to the mean.
    /// </summary>
    private static double[] Floor(double[] spectrum, int reach)
    {
        const int Step = 8;
        var result = new double[spectrum.Length];
        for (var i = 0; i < spectrum.Length; i += Step)
        {
            var near = spectrum[Math.Max(0, i - reach)..Math.Min(spectrum.Length, i + reach + 1)];
            Array.Sort(near);
            var value = near[(int)(0.4 * near.Length)] * 1.06;
            for (var j = i; j < Math.Min(spectrum.Length, i + Step); j++)
            {
                result[j] = value;
            }
        }

        return result;
    }

    /// <summary>Whether a line this far from a stronger one is only the side of its keying.</summary>
    private static bool InSkirt(double differenceHz, double ratio)
    {
        var d = Math.Abs(differenceHz);
        return d < ApartHz || 10 * Math.Log10(ratio) < Math.Max(-55, -8 - (0.22 * (d - ApartHz)));
    }

    private void Prune()
    {
        _rejected.RemoveAll(r => r.Until <= Samples);
        for (var i = _traces.Count - 1; i >= 0; i--)
        {
            var t = _traces[i];
            var close = _traces.Take(i).Any(o => Math.Abs(o.FrequencyHz - t.FrequencyHz) < ApartHz / 2);
            if (close || t.Gone(Samples))
            {
                _traces.RemoveAt(i);
                if (!close && !t.EverRead)
                {
                    _rejected.Add((t.FrequencyHz, Samples + (long)(5 * _rate)));
                }
            }
        }
    }
}
