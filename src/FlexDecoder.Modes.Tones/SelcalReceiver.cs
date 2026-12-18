using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Tones;

/// <summary>A SELCAL call heard.</summary>
/// <param name="Code">The code as registered, e.g. "AB-CD".</param>
/// <param name="Tones">Tone indices into <see cref="Selcal.FrequenciesHz"/>: first pulse's two, then the second's.</param>
/// <param name="StartSeconds">Start of the first pulse, seconds from the first sample.</param>
/// <param name="FirstPulseSeconds">Measured length of the first pulse.</param>
/// <param name="GapSeconds">Measured interval between the pulses.</param>
/// <param name="SecondPulseSeconds">Measured length of the second pulse.</param>
/// <param name="MistuneHz">How far every tone was off its nominal frequency (receiver or transmitter off tune).</param>
/// <param name="SnrDb">The tones' power over the noise in 3 kHz.</param>
public sealed record SelcalCall(
    string Code, int[] Tones, double StartSeconds, double FirstPulseSeconds, double GapSeconds,
    double SecondPulseSeconds, double MistuneHz, double SnrDb);

/// <summary>
/// Finds SELCAL calls in channel baseband. Every 25 ms a 0.2–0.3 s Hann FFT gives the two
/// strongest peaks between 280 and 1600 Hz of audio; when both stand above the noise, the frame
/// holds that pair of frequencies. A run of frames holding the same two frequencies is a pulse.
/// A pulse as long as the standard allows, followed after the standard's interval by another,
/// is a call when its four frequencies are four different tones of the table shifted by one
/// common offset (the tuning error). The offset is fitted over all four: the 32-tone table is
/// only 16.6 Hz apart at its low end, so a single pulse's tones can fit the wrong letters.
/// </summary>
public sealed class SelcalReceiver
{
    public const double WindowSeconds = 0.2;
    public const double HopSeconds = 0.025;

    /// <summary>A peak must stand this far over the median of the band, dB.</summary>
    public const double PeakDb = 9;

    /// <summary>The weaker tone of a pulse must be within this of the stronger, dB.</summary>
    public const double PairSpreadDb = 15;

    /// <summary>Largest common offset of the tones accepted (tuning error), Hz.</summary>
    public const double MaxMistuneHz = 25;

    /// <summary>Each tone must lie within this of its table frequency plus the common offset, Hz.</summary>
    public const double MatchHz = 3;

    /// <summary>The next best code must fit this much worse than the one taken, Hz.</summary>
    public const double MarginHz = 1;

    /// <summary>A frame's peak belongs to a pulse when within this of the pulse's mean frequency, Hz.</summary>
    public const double TrackHz = 5;

    /// <summary>A pulse survives this long without its pair being seen (fading, a voice peak).</summary>
    public const double HoldSeconds = 0.1;

    /// <summary>Measured pulse lengths accepted: the standard's 0.75–1.25 s with room for measurement.</summary>
    public const double MinPulseSeconds = 0.6, MaxPulseSeconds = 1.45;

    /// <summary>Measured intervals accepted: the standard's 0.1–0.3 s with room for the window's smear.</summary>
    public const double MinGapSeconds = -0.1, MaxGapSeconds = 0.55;

    private const double BandLowHz = 280, BandHighHz = 1600;

    private readonly double _rate;
    private readonly double _centreHz;
    private readonly int _size;
    private readonly int _hop;
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly float[] _ring;
    private readonly float[] _work;
    private readonly double[] _power;
    private readonly double _gainSquared;
    private readonly double _noiseGain;
    private readonly int _mLow, _mHigh;
    private readonly List<Run> _open = [];
    private int _ringPos;
    private long _samples;
    private int _sinceFrame;
    private Run? _lastPulse;

    /// <param name="sampleRate">Complex samples per second.</param>
    /// <param name="centreHz">Audio frequency at the baseband's 0 Hz.</param>
    public SelcalReceiver(double sampleRate, double centreHz = SelcalMode.AudioCentreHz)
    {
        _rate = sampleRate;
        _centreHz = centreHz;
        _size = 2;
        while (_size < WindowSeconds * sampleRate)
        {
            _size <<= 1;
        }

        _hop = Math.Max(1, (int)Math.Round(HopSeconds * sampleRate));
        _fft = new Fft(_size);
        _window = new float[_size];
        double sum = 0, sumSquares = 0;
        for (var i = 0; i < _size; i++)
        {
            _window[i] = (float)(0.5 - (0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / _size)));
            sum += _window[i];
            sumSquares += _window[i] * _window[i];
        }

        _gainSquared = sum * sum;
        _noiseGain = sumSquares;
        _ring = new float[2 * _size];
        _work = new float[2 * _size];
        _power = new double[_size];
        var bin = sampleRate / _size;
        _mLow = (int)Math.Ceiling((Math.Max(BandLowHz - centreHz, -sampleRate / 2) / bin) + 1);
        _mHigh = (int)Math.Floor((Math.Min(BandHighHz - centreHz, sampleRate / 2) / bin) - 1);
    }

    /// <summary>Window length actually used, seconds.</summary>
    public double FrameSeconds => _size / _rate;

    /// <summary>A pair of tones has been held for a while right now.</summary>
    public bool Hearing => _open.Any(r => r.Last - r.First >= 0.3);

    /// <summary>Latest SNR of a pair of peaks in 3 kHz, dB, if one was seen.</summary>
    public double? LastSnrDb { get; private set; }

    /// <summary>Tone pulses heard (runs of a pair as long as a SELCAL pulse).</summary>
    public long Pulses { get; private set; }

    /// <summary>Adds baseband (interleaved I/Q) and returns the calls completed by it.</summary>
    public List<SelcalCall> Process(ReadOnlySpan<float> iq)
    {
        var calls = new List<SelcalCall>();
        var count = iq.Length / 2;
        for (var i = 0; i < count; i++)
        {
            _ring[2 * _ringPos] = iq[2 * i];
            _ring[(2 * _ringPos) + 1] = iq[(2 * i) + 1];
            _ringPos = (_ringPos + 1) % _size;
            _samples++;
            if (++_sinceFrame >= _hop && _samples >= _size)
            {
                _sinceFrame = 0;
                Frame(calls);
            }
        }

        return calls;
    }

    /// <summary>Ends the input: finishes whatever pulses are open and starts afresh.</summary>
    public List<SelcalCall> Flush()
    {
        var calls = new List<SelcalCall>();
        foreach (var run in _open.OrderBy(r => r.Last).ToList())
        {
            Close(run, calls);
        }

        _open.Clear();
        _lastPulse = null;
        Array.Clear(_ring);
        _ringPos = 0;
        _sinceFrame = 0;
        return calls;
    }

    private void Frame(List<SelcalCall> calls)
    {
        for (var n = 0; n < _size; n++)
        {
            var k = (_ringPos + n) % _size;
            _work[2 * n] = _ring[2 * k] * _window[n];
            _work[(2 * n) + 1] = _ring[(2 * k) + 1] * _window[n];
        }

        _fft.Forward(_work);
        for (var n = 0; n < _size; n++)
        {
            _power[n] = (_work[2 * n] * (double)_work[2 * n]) + (_work[(2 * n) + 1] * (double)_work[(2 * n) + 1]);
        }

        var time = (_samples - (_size / 2.0)) / _rate;
        if (Analyse() is { } peaks)
        {
            var run = _open.FirstOrDefault(r =>
                time - r.Last <= HoldSeconds + 1e-9 && Math.Abs(r.Low - peaks.Low) <= TrackHz && Math.Abs(r.High - peaks.High) <= TrackHz);
            if (run is null)
            {
                run = new Run(time);
                _open.Add(run);
            }

            run.Last = time;
            run.Add(peaks.Low, peaks.High, peaks.Snr);
            LastSnrDb = 10 * Math.Log10(Math.Max(peaks.Snr, 1e-12));
        }

        foreach (var stale in _open.Where(r => time - r.Last > HoldSeconds + 1e-9).OrderBy(r => r.Last).ToList())
        {
            _open.Remove(stale);
            Close(stale, calls);
        }
    }

    private double Power(int m) => _power[(m + _size) % _size];

    /// <summary>The frame's two strongest peaks (audio Hz, lower first) and their linear SNR in 3 kHz, when both stand out.</summary>
    private (double Low, double High, double Snr)? Analyse()
    {
        var band = new List<double>(_mHigh - _mLow + 1);
        int first = int.MinValue, second = int.MinValue;
        for (var m = _mLow; m <= _mHigh; m++)
        {
            var p = Power(m);
            band.Add(p);
            if (p < Power(m - 1) || p <= Power(m + 1))
            {
                continue;
            }

            if (first == int.MinValue || p > Power(first))
            {
                second = first;
                first = m;
            }
            else if (second == int.MinValue || p > Power(second))
            {
                second = m;
            }
        }

        if (second == int.MinValue || band.Count < 8)
        {
            return null;
        }

        band.Sort();
        var median = band[band.Count / 2];
        var threshold = median * Math.Pow(10, PeakDb / 10);
        if (Power(second) < threshold || Power(second) < Power(first) * Math.Pow(10, -PairSpreadDb / 10))
        {
            return null;
        }

        var f1 = Peak(first);
        var f2 = Peak(second);

        // Tone power from the peak bins; noise per complex sample from the median bin (exponential: mean = median / ln 2).
        var tonePower = (Power(first) + Power(second)) / _gainSquared;
        var noisePerSample = median / Math.Log(2) / _noiseGain;
        var snr = tonePower / (noisePerSample * 3000 / _rate);
        return (Math.Min(f1, f2), Math.Max(f1, f2), snr);
    }

    /// <summary>Audio frequency of the peak at bin <paramref name="m"/>, interpolated on the log spectrum.</summary>
    private double Peak(int m)
    {
        var a = 10 * Math.Log10(Power(m - 1) + 1e-30);
        var b = 10 * Math.Log10(Power(m) + 1e-30);
        var c = 10 * Math.Log10(Power(m + 1) + 1e-30);
        var denominator = a - (2 * b) + c;
        var delta = Math.Abs(denominator) < 1e-12 ? 0 : 0.5 * (a - c) / denominator;
        return ((m + Math.Clamp(delta, -0.5, 0.5)) * _rate / _size) + _centreHz;
    }

    private void Close(Run run, List<SelcalCall> calls)
    {
        var length = End(run) - Start(run);
        if (length is < MinPulseSeconds or > MaxPulseSeconds)
        {
            return;
        }

        Pulses++;
        var previous = _lastPulse;
        _lastPulse = run;
        if (previous is null)
        {
            return;
        }

        var gap = Start(run) - End(previous);
        if (gap is < MinGapSeconds or > MaxGapSeconds || Fit([previous.Low, previous.High, run.Low, run.High]) is not { } fit)
        {
            return;
        }

        _lastPulse = null;
        var snr = (previous.SnrSum + run.SnrSum) / (previous.Count + run.Count);
        calls.Add(new SelcalCall(
            Selcal.Format(fit.Tones[0], fit.Tones[1], fit.Tones[2], fit.Tones[3]), fit.Tones, Start(previous),
            End(previous) - Start(previous), gap, length, fit.Offset, 10 * Math.Log10(Math.Max(snr, 1e-12))));
    }

    /// <summary>
    /// The four different tones and the common offset that best explain the four frequencies
    /// (each within <see cref="MatchHz"/>), if one code fits clearly better than any other.
    /// </summary>
    internal static (int[] Tones, double Offset)? Fit(double[] frequencies)
    {
        var table = Selcal.FrequenciesHz;
        var bestByCode = new Dictionary<string, (double Worst, int[] Tones, double Offset)>();
        for (var d = -MaxMistuneHz; d <= MaxMistuneHz + 1e-9; d += 0.25)
        {
            var tones = new int[4];
            var worst = 0.0;
            for (var k = 0; k < 4 && worst <= MatchHz; k++)
            {
                var target = frequencies[k] - d;
                var nearest = 0;
                for (var i = 1; i < table.Length; i++)
                {
                    if (Math.Abs(table[i] - target) < Math.Abs(table[nearest] - target))
                    {
                        nearest = i;
                    }
                }

                tones[k] = nearest;
                worst = Math.Max(worst, Math.Abs(table[nearest] - target));
            }

            if (worst > MatchHz || tones.Distinct().Count() != 4)
            {
                continue;
            }

            var code = Selcal.Format(tones[0], tones[1], tones[2], tones[3]);
            if (!bestByCode.TryGetValue(code, out var known) || worst < known.Worst)
            {
                bestByCode[code] = (worst, tones, d);
            }
        }

        var ranked = bestByCode.Values.OrderBy(v => v.Worst).ToList();
        if (ranked.Count == 0 || (ranked.Count > 1 && ranked[1].Worst - ranked[0].Worst < MarginHz))
        {
            return null;
        }

        // The offset from the tones taken: the mean of the four differences.
        var best = ranked[0];
        var offset = Enumerable.Range(0, 4).Average(k => frequencies[k] - table[best.Tones[k]]);
        return (best.Tones, offset);
    }

    // A frame sees a pulse's tones once its window holds enough of the pulse: measured on clean
    // pulses, the first such frame's centre lies 0.17 window before the pulse's start and the
    // last one's (plus a hop) 0.28 window after its end.
    private double Start(Run run) => run.First + (0.17 * FrameSeconds);

    private double End(Run run) => run.Last + HopSeconds - (0.28 * FrameSeconds);

    private sealed class Run(double first)
    {
        private double _lowSum, _highSum;

        public double First { get; } = first;

        public double Last { get; set; } = first;

        public int Count { get; private set; }

        public double SnrSum { get; private set; }

        public double Low => _lowSum / Count;

        public double High => _highSum / Count;

        public void Add(double low, double high, double snr)
        {
            _lowSum += low;
            _highSum += high;
            SnrSum += snr;
            Count++;
        }
    }
}
