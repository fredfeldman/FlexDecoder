namespace FlexDecoder.Modes.Wefax;

/// <summary>What a <see cref="WefaxReceiver"/> reports.</summary>
public abstract record WefaxEvent(long Sample);

/// <summary>An image has begun: its first line follows.</summary>
/// <param name="StartedBy">"start tone", "manual".</param>
/// <param name="Alignment">How the line start and period were found: "phasing" or "nominal".</param>
public sealed record WefaxStarted(long Sample, int Lpm, int Ioc, int Width, double OffsetHz, double PeriodPpm, string StartedBy, string Alignment) : WefaxEvent(Sample);

public sealed record WefaxLine(long Sample, int Index, byte[] Pixels) : WefaxEvent(Sample);

public sealed record WefaxFinished(long Sample, WefaxImage Image) : WefaxEvent(Sample);

/// <summary>A received chart.</summary>
/// <param name="EndedBy">"stop tone", "start tone", "signal lost", "line limit", "manual".</param>
public sealed record WefaxImage(
    long StartSample,
    long EndSample,
    int Lpm,
    int Ioc,
    int Width,
    IReadOnlyList<byte[]> Lines,
    string StartedBy,
    string EndedBy,
    string Alignment,
    double PeriodPpm,
    double OffsetHz);

public sealed record WefaxOptions
{
    /// <summary>Line rate when there is no phasing to measure it (manual start, missing phasing).</summary>
    public int DefaultLpm { get; init; } = 120;

    /// <summary>Index of cooperation when no start tone gave it.</summary>
    public int DefaultIoc { get; init; } = 576;

    /// <summary>Line period adjustment, ppm, when the period is not measured from phasing.</summary>
    public double SlantPpm { get; init; }

    /// <summary>An image is closed after this many lines.</summary>
    public int MaxLines { get; init; } = 3000;

    /// <summary>Images shorter than this are dropped.</summary>
    public int MinLines { get; init; } = 20;
}

/// <summary>
/// WEFAX from complex baseband centred on the assigned frequency: FM discriminator, APT start and
/// stop tones, phasing-line alignment (line rate, exact period and line start, which also
/// removes slant), and lines sampled to π × IOC pixels.
/// </summary>
public sealed class WefaxReceiver
{
    private const double ToneRatio = 0.35;
    private const int ToneBlocksNeeded = 8;      // 2 s
    private const int ToneMissesAllowed = 3;
    private const double IdleCheckSeconds = 5;
    private const double IdleWindowSeconds = 10;
    private const double IdlePhasingContrast = 0.4;
    private const double PhasingSeconds = 20;    // analysed (of the usual 30)
    private const double PhasingContrast = 0.25;
    private const int FoldBins = 400;

    private static readonly double[] ToneHz = [WefaxSignal.StartTone576Hz, WefaxSignal.StopToneHz, WefaxSignal.StartTone288Hz];

    private readonly double _rate;
    private readonly WefaxOptions _options;
    private readonly int _blockLength;

    // Input low-pass (±1 kHz) and discriminator.
    private readonly float[] _taps;
    private readonly float[] _histI, _histQ;
    private int _histPos;
    private float _prevI = 1, _prevQ;
    private double _prevF;
    private long _n;

    // Tone blocks.
    private readonly double[] _g1 = new double[3], _g2 = new double[3], _coeff = new double[3];
    private double _blockSum, _blockSumSq, _blockPower;
    private int _blockCount;
    private readonly int[] _run = new int[3], _miss = new int[3];
    private readonly long[] _runStart = new long[3];
    private double _afcSum;
    private int _afcCount;
    private readonly Queue<double> _powers = new();
    private double _imagePower;

    // Luminance history.
    private readonly List<float> _lum = [];
    private long _lumBase;
    private double _offsetHz;

    private State _state;
    private int _ioc;
    private long _phasingStart;
    private long _nextIdleCheck;
    private bool _phasingWithoutTone;

    // Image in progress.
    private int _lpm;
    private double _period;
    private double _periodPpm;
    private double _nextLine;
    private bool _skippingPhasing;
    private int _skipped;
    private int _discarded;
    private string _startedBy = "";
    private string _alignment = "";
    private long _imageStart;
    private readonly List<byte[]> _lines = [];
    private readonly List<(long Start, byte[] Pixels)> _pending = [];

    public WefaxReceiver(double sampleRate, WefaxOptions? options = null)
    {
        _rate = sampleRate;
        _options = options ?? new WefaxOptions();
        _blockLength = (int)Math.Round(sampleRate / 4);
        for (var t = 0; t < 3; t++)
        {
            _coeff[t] = 2 * Math.Cos(2 * Math.PI * ToneHz[t] / sampleRate);
        }

        _ioc = _options.DefaultIoc;
        _taps = LowPass(1000 / sampleRate, 33);
        _histI = new float[_taps.Length];
        _histQ = new float[_taps.Length];
    }

    /// <summary>Windowed-sinc low-pass, cutoff as a fraction of the sample rate.</summary>
    private static float[] LowPass(double cutoff, int length)
    {
        var taps = new float[length];
        var sum = 0.0;
        for (var i = 0; i < length; i++)
        {
            var m = i - ((length - 1) / 2.0);
            var sinc = m == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * m) / (Math.PI * m);
            var window = 0.54 - (0.46 * Math.Cos(2 * Math.PI * i / (length - 1)));
            taps[i] = (float)(sinc * window);
            sum += taps[i];
        }

        for (var i = 0; i < length; i++)
        {
            taps[i] /= (float)sum;
        }

        return taps;
    }

    private enum State
    {
        Idle,
        StartTone,
        Phasing,
        Receiving,
    }

    /// <summary>An image is being received (or its phasing is being measured).</summary>
    public bool Active => _state is State.Phasing or State.Receiving;

    public bool Receiving => _state == State.Receiving;

    public int LinesReceived => _lines.Count;

    /// <summary>Tuning error measured from the last start tone, Hz.</summary>
    public double OffsetHz => _offsetHz;

    public long Samples => _n;

    public void Process(ReadOnlySpan<float> iq, List<WefaxEvent> output)
    {
        for (var i = 0; i + 1 < iq.Length; i += 2)
        {
            _histI[_histPos] = iq[i];
            _histQ[_histPos] = iq[i + 1];
            _histPos = (_histPos + 1) % _taps.Length;
            float re = 0, im = 0;
            for (var k = 0; k < _taps.Length; k++)
            {
                var h = (_histPos + k) % _taps.Length;
                re += _taps[k] * _histI[h];
                im += _taps[k] * _histQ[h];
            }

            var dr = (re * _prevI) + (im * _prevQ);
            var di = (im * _prevI) - (re * _prevQ);
            _prevI = re;
            _prevQ = im;
            var f = Math.Atan2(di, dr) * _rate / (2 * Math.PI);

            // A two-sample average: the image is far below the sample rate, the noise is not.
            var smooth = (f + _prevF) / 2;
            _prevF = f;

            Block(smooth, (re * re) + (im * im), output);
            _lum.Add((float)WefaxSignal.Luminance(smooth - _offsetHz));
            _n++;
        }

        if (_state == State.Idle && _n >= _nextIdleCheck)
        {
            _nextIdleCheck = _n + (long)(IdleCheckSeconds * _rate);
            LookForPhasing();
        }

        if (_state == State.Phasing && _n - _phasingStart >= PhasingSeconds * _rate)
        {
            Align(output);
        }

        if (_state == State.Receiving)
        {
            BuildLines(output);
        }

        Trim();
    }

    /// <summary>Starts an image now, for transmissions without tones (nominal period, no alignment).</summary>
    public void StartNow(List<WefaxEvent> output, int? lpm = null, int? ioc = null)
    {
        if (_state == State.Receiving)
        {
            Finish(output, "manual", null);
        }

        _ioc = ioc ?? _options.DefaultIoc;
        // Luminance lags the input by the low-pass's group delay.
        Begin(output, lpm ?? _options.DefaultLpm, Nominal(lpm ?? _options.DefaultLpm), _n + ((_taps.Length - 1) / 2), "manual", "nominal", skipPhasing: false);
    }

    /// <summary>Closes the image in progress.</summary>
    public void StopNow(List<WefaxEvent> output)
    {
        if (_state == State.Receiving)
        {
            Finish(output, "manual", null);
        }

        _state = State.Idle;
    }

    private double Nominal(int lpm) => _rate * 60.0 / lpm * (1 + (_options.SlantPpm * 1e-6));

    private void Block(double f, double power, List<WefaxEvent> output)
    {
        for (var t = 0; t < 3; t++)
        {
            var s = f + (_coeff[t] * _g1[t]) - _g2[t];
            _g2[t] = _g1[t];
            _g1[t] = s;
        }

        _blockSum += f;
        _blockSumSq += f * f;
        _blockPower += power;
        if (++_blockCount < _blockLength)
        {
            return;
        }

        var b = _blockCount;
        var mean = _blockSum / b;
        var variance = Math.Max(1e-9, (_blockSumSq / b) - (mean * mean));
        var blockStart = _n + 1 - b;
        var ended = new int[3];
        for (var t = 0; t < 3; t++)
        {
            var re = _g1[t] - (_g2[t] * _coeff[t] / 2);
            var im = _g2[t] * Math.Sin(2 * Math.PI * ToneHz[t] / _rate);
            var tonePower = 2 * ((re * re) + (im * im)) / ((double)b * b);

            // A tone swings between black and white: a large deviation, mostly at one rate.
            var isTone = variance > 150 * 150 && tonePower / variance > ToneRatio;
            if (isTone)
            {
                if (_run[t] == 0)
                {
                    _runStart[t] = blockStart;
                }

                _run[t]++;
                _miss[t] = 0;
            }
            else if (_run[t] > 0 && ++_miss[t] > ToneMissesAllowed)
            {
                ended[t] = _run[t];
                _run[t] = 0;
                _miss[t] = 0;
            }

            _g1[t] = _g2[t] = 0;
        }

        _powers.Enqueue(_blockPower / b);
        if (_powers.Count > 40)
        {
            _powers.Dequeue();
        }

        _blockSum = _blockSumSq = _blockPower = 0;
        _blockCount = 0;
        Tones(mean, ended, output);
    }

    private void Tones(double blockMean, int[] ended, List<WefaxEvent> output)
    {
        const int start576 = 0, stop = 1, start288 = 2;

        foreach (var t in new[] { start576, start288 })
        {
            if (_run[t] >= ToneBlocksNeeded && _state != State.StartTone)
            {
                if (_state == State.Receiving)
                {
                    Finish(output, "start tone", _runStart[t]);
                }

                _state = State.StartTone;
                _ioc = t == start288 ? 288 : 576;
                _afcSum = 0;
                _afcCount = 0;
            }

            if (_state == State.StartTone && _ioc == (t == start288 ? 288 : 576))
            {
                if (_run[t] > 0 && _miss[t] == 0)
                {
                    // A square wave between black and white averages to the centre: the tuning error.
                    _afcSum += blockMean;
                    _afcCount++;
                }

                if (ended[t] > 0)
                {
                    var offset = _afcCount > 0 ? _afcSum / _afcCount : 0;
                    var shift = (float)((offset - _offsetHz) / (WefaxSignal.WhiteHz - WefaxSignal.BlackHz));
                    _offsetHz = offset;
                    _phasingStart = _runStart[t] + ((long)ended[t] * _blockLength);
                    for (var k = (int)Math.Max(0, _phasingStart - _lumBase); k < _lum.Count; k++)
                    {
                        _lum[k] = Math.Clamp(_lum[k] - shift, 0, 1);
                    }

                    _state = State.Phasing;
                    _phasingWithoutTone = false;
                }
            }
        }

        if (_run[stop] >= ToneBlocksNeeded)
        {
            if (_state == State.Receiving)
            {
                Finish(output, "stop tone", _runStart[stop]);
            }
            else if (_state == State.Phasing)
            {
                _state = State.Idle;
            }
        }

        // The carrier went away: close the image rather than fill it with noise.
        if (_state == State.Receiving && _powers.Count == 40 && _imagePower > 0 && _powers.Average() < 0.1 * _imagePower)
        {
            Finish(output, "signal lost", null);
        }
    }

    /// <summary>
    /// A start tone lost in a fade (or never sent) need not lose the chart: phasing lines alone,
    /// strong and regular, start one too (IOC from settings).
    /// </summary>
    private void LookForPhasing()
    {
        var from = _n - (long)(IdleWindowSeconds * _rate);
        if (from < _lumBase)
        {
            return;
        }

        foreach (var lpm in WefaxSignal.LinesPerMinute)
        {
            var nominal = _rate * 60.0 / lpm;
            for (var ppm = -2000.0; ppm <= 2000; ppm += 100)
            {
                if (Fold(from, nominal * (1 + (ppm * 1e-6))).Score >= IdlePhasingContrast)
                {
                    _state = State.Phasing;
                    _phasingStart = from;
                    _phasingWithoutTone = true;
                    _ioc = _options.DefaultIoc;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Phasing lines carry one white pulse per line. Folding the luminance at each line rate and
    /// period finds the rate, the exact period (slant) and where the pulse, the line start, falls.
    /// </summary>
    private void Align(List<WefaxEvent> output)
    {
        var from = _phasingStart + (long)(0.5 * _rate);
        var best = (Score: 0.0, Lpm: 0, Period: 0.0, Phase: 0.0);
        foreach (var lpm in WefaxSignal.LinesPerMinute)
        {
            var nominal = _rate * 60.0 / lpm;
            for (var ppm = -2000.0; ppm <= 2000; ppm += 50)
            {
                var r = Fold(from, nominal * (1 + (ppm * 1e-6)));
                if (r.Score > best.Score)
                {
                    best = (r.Score, lpm, nominal * (1 + (ppm * 1e-6)), r.Phase);
                }
            }
        }

        if (best.Score < PhasingContrast)
        {
            Begin(output, _options.DefaultLpm, Nominal(_options.DefaultLpm), _phasingStart, StartedBy(), "nominal", skipPhasing: false);
            return;
        }

        var coarse = best.Period;
        for (var ppm = -60.0; ppm <= 60; ppm += 2)
        {
            var period = coarse * (1 + (ppm * 1e-6));
            var r = Fold(from, period);
            if (r.Score > best.Score)
            {
                best = (r.Score, best.Lpm, period, r.Phase);
            }
        }

        (best.Period, best.Phase) = Refine(from, best.Period, best.Phase);

        // First line start at or after the end of the tone.
        var phase = best.Phase * best.Period;
        var k = Math.Ceiling((_phasingStart - phase) / best.Period);
        var first = (long)Math.Round(phase + (k * best.Period));
        var ppmFound = ((best.Period / (_rate * 60.0 / best.Lpm)) - 1) * 1e6;
        Begin(output, best.Lpm, best.Period, first, StartedBy(), "phasing", skipPhasing: true, ppmFound, phase + (k * best.Period));
    }

    /// <summary>
    /// The fold finds the period to some tens of ppm. Each phasing line's pulse centre, fitted
    /// against its line number, gives the period and phase to a fraction of a sample.
    /// </summary>
    private (double Period, double Phase) Refine(long from, double period, double phase)
    {
        var half = (int)(0.06 * period);
        var ks = new List<double>();
        var centres = new List<double>();
        var k0 = (long)Math.Ceiling(((from + half) / period) - phase);
        for (var k = k0; ; k++)
        {
            var predicted = (k + phase) * period;
            var a = (long)predicted - half;
            var b = (long)predicted + half;
            if (b >= _n)
            {
                break;
            }

            // Centre of the white within the window, above the window's darkest level.
            double sw = 0, swx = 0;
            for (var i = a; i <= b; i++)
            {
                var w = Math.Max(0, Lum(i) - 0.5);
                sw += w;
                swx += w * (i - predicted);
            }

            if (sw > 0.05 * half)
            {
                ks.Add(k);
                centres.Add(predicted + (swx / sw));
            }
        }

        if (ks.Count < 8)
        {
            return (period, phase);
        }

        // Fit, then refit without the lines far off the line (a pulse cut by the start of the
        // phasing, a fade): one such line moves the slope of a 40-line fit by tens of ppm.
        var (fitted, intercept) = Fit(ks, centres);
        var residuals = ks.Select((k, i) => Math.Abs(centres[i] - (intercept + (fitted * k)))).ToList();
        var limit = Math.Max(2.0, 3 * residuals.Order().ElementAt(residuals.Count / 2));
        var keep = Enumerable.Range(0, ks.Count).Where(i => residuals[i] <= limit).ToList();
        if (keep.Count >= 8 && keep.Count < ks.Count)
        {
            (fitted, intercept) = Fit(keep.Select(i => ks[i]).ToList(), keep.Select(i => centres[i]).ToList());
        }

        if (Math.Abs((fitted / period) - 1) > 200e-6)
        {
            return (period, phase);
        }

        return (fitted, ((intercept / fitted) % 1 + 1) % 1);
    }

    private static (double Slope, double Intercept) Fit(List<double> x, List<double> y)
    {
        var mx = x.Average();
        var my = y.Average();
        var sxy = x.Zip(y).Sum(p => (p.First - mx) * (p.Second - my));
        var sxx = x.Sum(v => (v - mx) * (v - mx));
        var slope = sxy / sxx;
        return (slope, my - (slope * mx));
    }

    private string StartedBy() => _phasingWithoutTone ? "phasing" : "start tone";

    private (double Score, double Phase) Fold(long from, double period)
    {
        Span<double> sum = stackalloc double[FoldBins];
        Span<int> count = stackalloc int[FoldBins];
        var frac = (from % period) / period;
        var step = 1 / period;
        var total = 0.0;
        var n = 0;
        for (var i = (int)(from - _lumBase); i < _lum.Count; i++)
        {
            var bin = (int)(frac * FoldBins);
            sum[bin] += _lum[i];
            count[bin]++;
            total += _lum[i];
            n++;
            frac += step;
            if (frac >= 1)
            {
                frac -= 1;
            }
        }

        if (n == 0)
        {
            return (0, 0);
        }

        var mean = total / n;
        Span<double> excess = stackalloc double[FoldBins];
        for (var b = 0; b < FoldBins; b++)
        {
            excess[b] = count[b] > 0 ? (sum[b] / count[b]) - mean : 0;
        }

        // The pulse is 5 % of the line: the best window of that width.
        const int width = FoldBins / 20;
        var window = 0.0;
        for (var b = 0; b < width; b++)
        {
            window += excess[b];
        }

        Span<double> windows = stackalloc double[FoldBins];
        for (var b = 0; b < FoldBins; b++)
        {
            windows[b] = window;
            window += excess[(b + width) % FoldBins] - excess[b];
        }

        var peak = 0;
        for (var b = 1; b < FoldBins; b++)
        {
            if (windows[b] > windows[peak])
            {
                peak = b;
            }
        }

        // Folding at twice the true period gives two equal pulses: not this rate.
        var score = windows[peak] / width;
        if (windows[(peak + (FoldBins / 2)) % FoldBins] / width > 0.5 * score)
        {
            return (0, 0);
        }

        return (score, ((peak + (width / 2.0)) / FoldBins) % 1);
    }

    private void Begin(List<WefaxEvent> output, int lpm, double period, long first, string startedBy, string alignment, bool skipPhasing, double ppm = double.NaN, double? exactFirst = null)
    {
        _state = State.Receiving;
        _lpm = lpm;
        _period = period;
        _periodPpm = double.IsNaN(ppm) ? _options.SlantPpm : ppm;
        _nextLine = exactFirst ?? first;
        _skippingPhasing = skipPhasing;
        _skipped = 0;
        _discarded = 0;
        _startedBy = startedBy;
        _alignment = alignment;
        _imageStart = first;
        _lines.Clear();
        _pending.Clear();
        _imagePower = _powers.Count > 0 ? _powers.Average() : 0;
        output.Add(new WefaxStarted(first, lpm, _ioc, WefaxSignal.PixelsPerLine(_ioc), _offsetHz, _periodPpm, startedBy, alignment));
    }

    private void BuildLines(List<WefaxEvent> output)
    {
        var width = WefaxSignal.PixelsPerLine(_ioc);
        while (_state == State.Receiving && _nextLine + _period <= _n)
        {
            var pixels = SampleLine(_nextLine, width);
            var start = (long)_nextLine;
            _nextLine += _period;
            if (_skippingPhasing)
            {
                // The image starts after three lines in a row that are not phasing: one odd
                // line (the end of the start tone, a fade) must not end the phasing early.
                if (IsPhasing(pixels) && _skipped < _lpm)
                {
                    _skipped++;
                    _pending.Clear();
                    _imageStart = (long)_nextLine;
                    continue;
                }

                // Before any phasing line, an odd line is the rest of the start tone (a fade can
                // end the tone early): drop it, for up to an eighth of a minute.
                if (_skipped < 5 && _discarded < _lpm / 8)
                {
                    _discarded++;
                    _pending.Clear();
                    _imageStart = (long)_nextLine;
                    continue;
                }

                _pending.Add((start, pixels));
                if (_pending.Count < 3 && _skipped < _lpm)
                {
                    continue;
                }

                _skippingPhasing = false;
                _imageStart = _pending[0].Start;
                foreach (var (s, p) in _pending)
                {
                    Add(output, s, p);
                }

                _pending.Clear();
                continue;
            }

            Add(output, start, pixels);
        }
    }

    private void Add(List<WefaxEvent> output, long start, byte[] pixels)
    {
        if (_state != State.Receiving)
        {
            return;
        }

        output.Add(new WefaxLine(start, _lines.Count, pixels));
        _lines.Add(pixels);
        if (_lines.Count >= _options.MaxLines)
        {
            Finish(output, "line limit", null);
        }
    }

    private byte[] SampleLine(double start, int width)
    {
        var pixels = new byte[width];
        var step = _period / width;
        for (var j = 0; j < width; j++)
        {
            var a = start + (j * step);
            var b = a + step;
            var ia = (long)Math.Ceiling(a);
            var ib = (long)Math.Ceiling(b);
            double v;
            if (ib > ia)
            {
                var s = 0.0;
                for (var k = ia; k < ib; k++)
                {
                    s += Lum(k);
                }

                v = s / (ib - ia);
            }
            else
            {
                v = Lum((long)Math.Round((a + b) / 2));
            }

            pixels[j] = (byte)Math.Round(v * 255);
        }

        return pixels;
    }

    private float Lum(long index)
    {
        var i = index - _lumBase;
        return i >= 0 && i < _lum.Count ? _lum[(int)i] : 0;
    }

    /// <summary>
    /// Black apart from a white pulse at the line ends. Medians, not means: fades put clicks
    /// (full-scale spikes) into an FM-detected line.
    /// </summary>
    private static bool IsPhasing(byte[] p)
    {
        var w = p.Length;
        double Median(int from, int to, int step)
        {
            var values = new List<byte>();
            for (var i = from; i < to; i += step)
            {
                values.Add(p[i]);
            }

            values.Sort();
            return values.Count == 0 ? 0 : values[values.Count / 2] / 255.0;
        }

        var middle = Median(w / 20, w - (w / 20), 4);
        var ends = Median(0, w / 50, 1) + Median(w - (w / 50), w, 1);
        return middle < 0.25 && ends / 2 > 0.5;
    }

    private void Finish(List<WefaxEvent> output, string endedBy, long? cutAt)
    {
        _state = State.Idle;
        var lines = _lines.ToList();
        if (cutAt is { } cut)
        {
            // Lines that began once the closing tone had started are the tone, not the chart.
            var keep = (int)Math.Clamp(Math.Floor((cut - _imageStart) / _period), 0, lines.Count);
            lines.RemoveRange(keep, lines.Count - keep);
        }

        _lines.Clear();
        if (lines.Count < _options.MinLines)
        {
            return;
        }

        var end = (long)(_imageStart + (lines.Count * _period));
        output.Add(new WefaxFinished(end, new WefaxImage(_imageStart, end, _lpm, _ioc, WefaxSignal.PixelsPerLine(_ioc), lines,
            _startedBy, endedBy, _alignment, _periodPpm, _offsetHz)));
    }

    private void Trim()
    {
        var keepFrom = _state switch
        {
            State.Phasing => _phasingStart,
            State.Receiving => (long)_nextLine - 2,
            _ => _n - (long)(12 * _rate),
        };

        var drop = (int)Math.Min(_lum.Count, keepFrom - _lumBase);
        if (drop > _rate * 10)
        {
            _lum.RemoveRange(0, drop);
            _lumBase += drop;
        }
    }
}
