using System.Numerics;
using System.Text;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Psk;

/// <summary>A line of text from one PSK trace.</summary>
/// <param name="OffsetHz">Carrier frequency relative to 0 Hz of the browser's input.</param>
/// <param name="Baud">31.25, 62.5 or 125.</param>
/// <param name="StartSample">Input sample at which the line's first character ended.</param>
/// <param name="SnrDb">Signal-to-noise in the symbol-rate bandwidth.</param>
/// <param name="Qpsk">QPSK (the convolutionally coded mode) rather than BPSK.</param>
public sealed record PskLine(double OffsetHz, double Baud, string Text, long StartSample, double SnrDb, bool Qpsk = false);

/// <summary>
/// Finds and decodes every BPSK31/63/125 and QPSK31/63/125 signal in a passband: squaring the
/// signal removes the 180° phase steps and leaves a line at twice each carrier, which marks where
/// the traces are; QPSK text, whose ±90° steps leave no such line, is found as a hump in the
/// spectrum with a line in its fourth power. Each trace gets its own
/// BPSK and QPSK demodulators at the three speeds until one of them shows the envelope rhythm
/// of its own speed; then the BPSK and QPSK demodulators at that speed both run, and BPSK text
/// is taken where the QPSK one is not locked.
/// </summary>
public sealed class PskBrowser
{
    public static readonly double[] Speeds = [31.25, 62.5, 125];

    /// <summary>Traces decoded at once, at most.</summary>
    public const int MaxTraces = 24;

    /// <summary>2 s at 8 kHz: a 0.5 Hz bin, narrow enough for a PSK31 line well below the noise.</summary>
    private const int FftSize = 16384;
    private const double SearchSeconds = 0.5;

    /// <summary>Spectra averaged, at most; more lowers the noise's spread, so the threshold can drop.</summary>
    private const int Averaged = 8;

    /// <summary>A line must stand this far over the median bin: high until a few spectra are averaged.</summary>
    private const double FirstLineDb = 13;
    private const double LineDb = 8;

    private readonly double _rate;
    private readonly double _halfWidthHz;
    private readonly Fft _fft = new(FftSize);
    private readonly float[] _window = Fft.BlackmanHarris(FftSize);
    private readonly Complex[] _ring = new Complex[FftSize];
    private readonly double[] _power = new double[FftSize];
    private readonly double[] _power1 = new double[FftSize];
    private readonly float[] _work = new float[2 * FftSize];
    private readonly List<PskTrace> _traces = [];
    private readonly List<(double Hz, long Until)> _rejected = [];
    private int _ringAt;
    private long _sinceSearch;
    private int _searches;
    private long _created;

    /// <param name="sampleRate">Rate of the complex input.</param>
    /// <param name="halfWidthHz">Traces are looked for within ±this of 0 Hz.</param>
    public PskBrowser(double sampleRate, double halfWidthHz)
    {
        _rate = sampleRate;
        _halfWidthHz = halfWidthHz;
    }

    /// <summary>Input samples so far.</summary>
    public long Samples { get; private set; }

    /// <summary>The traces being decoded now.</summary>
    public IReadOnlyList<PskTrace> Traces => _traces;

    /// <summary>Raised for every line; the browser's caller turns them into messages.</summary>
    public event Action<PskLine>? LineDecoded;

    public void Process(ReadOnlySpan<Complex> input)
    {
        foreach (var x in input)
        {
            _ring[_ringAt] = x;
            _ringAt = (_ringAt + 1) % FftSize;
        }

        Samples += input.Length;
        foreach (var trace in _traces)
        {
            trace.Process(input, Samples - input.Length);
        }

        _sinceSearch += input.Length;
        if (_sinceSearch >= SearchSeconds * _rate && Samples >= FftSize)
        {
            _sinceSearch = 0;
            Search();
        }

        Prune();
    }

    /// <summary>Ends every line and forgets every trace (input broke).</summary>
    public void Flush()
    {
        foreach (var trace in _traces)
        {
            trace.Finish();
        }

        _traces.Clear();
        _rejected.Clear();
        Array.Clear(_ring);
        Array.Clear(_power);
        Array.Clear(_power1);
        _ringAt = 0;
        _sinceSearch = 0;
        _searches = 0;
        Samples = 0;
    }

    internal void Report(PskLine line) => LineDecoded?.Invoke(line);

    /// <summary>Averages the power spectrum of the last FftSize samples raised to a power into <paramref name="power"/>.</summary>
    private void Spectrum(int exponent, double[] power, double alpha)
    {
        for (var i = 0; i < FftSize; i++)
        {
            var x = _ring[(_ringAt + i) % FftSize];
            var y = exponent switch
            {
                1 => x,
                2 => x * x,
                _ => x * x * (x * x),
            };
            y *= _window[i];
            _work[2 * i] = (float)y.Real;
            _work[(2 * i) + 1] = (float)y.Imaginary;
        }

        _fft.Forward(_work);
        for (var i = 0; i < FftSize; i++)
        {
            var p = (_work[2 * i] * (double)_work[2 * i]) + (_work[(2 * i) + 1] * (double)_work[(2 * i) + 1]);
            power[i] += alpha * (p - power[i]);
        }
    }

    /// <summary>Looks for lines in the squared and fourth-power signal and starts a trace on each new one.</summary>
    private void Search()
    {
        _searches++;
        var alpha = 1.0 / Math.Min(_searches, Averaged);
        Spectrum(2, _power, alpha);
        Spectrum(1, _power1, alpha);

        // Bins of the squared signal are at twice the carrier: only ±2 × half-width matters.
        var binHz = _rate / FftSize;
        var reach = Math.Min(FftSize / 2 - 2, (int)(2 * _halfWidthHz / binHz));
        var bins = Enumerable.Range(-reach, (2 * reach) + 1).Select(k => (k + FftSize) % FftSize).ToArray();
        var floor = Median(bins.Select(b => _power[b]));
        if (floor <= 0)
        {
            return;
        }

        var threshold = floor * Math.Pow(10, (_searches < 3 ? FirstLineDb : LineDb) / 10);
        var found = new List<(double Hz, double Power)>();
        for (var k = -reach + 1; k < reach; k++)
        {
            var b = (k + FftSize) % FftSize;
            var p = _power[b];
            var before = _power[(b - 1 + FftSize) % FftSize];
            var after = _power[(b + 1) % FftSize];
            if (p < threshold || p < before || p <= after)
            {
                continue;
            }

            // Parabolic interpolation on the log power, then halve: the line is at 2f.
            double la = Math.Log(before + 1e-30), lb = Math.Log(p), lc = Math.Log(after + 1e-30);
            var denominator = la - (2 * lb) + lc;
            var delta = Math.Abs(denominator) < 1e-12 ? 0 : 0.5 * (la - lc) / denominator;
            found.Add(((k + delta) * binHz / 2, p));
        }

        // Squaring also leaves weaker lines at the carrier ± multiples of half the symbol rate:
        // not signals of their own.
        var lines = new List<(double Hz, double Power)>();
        foreach (var line in found.OrderByDescending(f => f.Power))
        {
            // Two signals squared also give a line half-way between them.
            var midpoint = lines.Any(a => lines.Any(b => b != a && Math.Abs(((a.Hz + b.Hz) / 2) - line.Hz) < 3));
            if (!midpoint && !lines.Any(l => IsSideband(line.Hz - l.Hz) && line.Power < 0.5 * l.Power))
            {
                lines.Add(line);
            }
        }

        Complex[]? history = null;
        foreach (var (hz, power) in lines)
        {
            if (_traces.Count >= MaxTraces)
            {
                break;
            }

            if (Math.Abs(hz) > _halfWidthHz - EdgeHz || _traces.Any(t => Near(t, hz, power)) || IsMidpoint(hz) || _rejected.Any(r => Math.Abs(r.Hz - hz) < 8))
            {
                continue;
            }

            // Start the trace on the last two seconds of samples, so the start of a signal is not lost.
            history ??= [.. Enumerable.Range(0, FftSize).Select(i => _ring[(_ringAt + i) % FftSize])];
            var trace = new PskTrace(this, _rate, hz, Samples - FftSize, power, _created++);
            trace.Process(history, Samples - FftSize);
            _traces.Add(trace);
        }

        SearchFourth(ref history);
    }

    /// <summary>
    /// QPSK text leaves no line in the square, only in the fourth power, at four times the
    /// carrier; over the whole passband the fourth power is mostly noise, so instead each hump of
    /// signal in the plain spectrum is narrowed to about 100 Hz and its fourth power looked at.
    /// </summary>
    private void SearchFourth(ref Complex[]? history)
    {
        var binHz = _rate / FftSize;
        var width = (int)Math.Round(Speeds[0] / binHz);
        var reach = Math.Min(FftSize / 2 - width, (int)(_halfWidthHz / binHz));
        var smooth = new double[(2 * reach) + 1];
        for (var k = -reach; k <= reach; k++)
        {
            smooth[k + reach] = Energy(k * binHz, Speeds[0] / 2);
        }

        var floor = Median(smooth);
        if (floor <= 0)
        {
            return;
        }

        var humps = new List<(double Hz, double Power)>();
        for (var i = 1; i < smooth.Length - 1; i++)
        {
            if (smooth[i] >= HumpOver * floor && smooth[i] >= smooth[i - 1] && smooth[i] > smooth[i + 1]
                && Math.Abs((i - reach) * binHz) <= _halfWidthHz - EdgeHz)
            {
                humps.Add(((i - reach) * binHz, smooth[i]));
            }
        }

        var taken = new List<double>();
        foreach (var (centre, _) in humps.OrderByDescending(h => h.Power))
        {
            if (_traces.Count >= MaxTraces)
            {
                break;
            }

            // Not on a traced signal or its skirt (where the noise makes humps of its own).
            if (_traces.Any(t => Math.Abs(centre - t.FrequencyHz) < 2 * (t.Speed ?? Speeds[^1]))
                || taken.Any(l => Math.Abs(centre - l) < 0.6 * Speeds[^1]))
            {
                continue;
            }

            taken.Add(centre);
            if (FourthPowerLine(centre) is not { } hz
                || _traces.Any(t => Math.Abs(hz - t.FrequencyHz) < 2 * (t.Speed ?? Speeds[^1]))
                || _rejected.Any(r => Math.Abs(r.Hz - hz) < 8))
            {
                continue;
            }

            history ??= [.. Enumerable.Range(0, FftSize).Select(i => _ring[(_ringAt + i) % FftSize])];
            var bin = ((int)Math.Round(2 * hz / binHz) + FftSize) % FftSize;
            var trace = new PskTrace(this, _rate, hz, Samples - FftSize, _power[bin], _created++);
            trace.Process(history, Samples - FftSize);
            _traces.Add(trace);
        }
    }

    /// <summary>
    /// No trace starts this close to the edge of the passband: a signal there is half cut off, and
    /// the skirt of one just outside makes humps and lines of its own (seen on the air at 40 m).
    /// </summary>
    private const double EdgeHz = 50;

    /// <summary>A hump must stand this far over the median (3 dB): its energy is averaged over many bins.</summary>
    private const double HumpOver = 2;

    /// <summary>
    /// The carrier near <paramref name="centreHz"/> from the line in the fourth power of the
    /// signal there, narrowed to about ±50 Hz; null when there is no clear line.
    /// </summary>
    private double? FourthPowerLine(double centreHz)
    {
        // Mix down, then sum blocks of 10 ms (first null at 100 Hz) every 5 ms: 200 Hz out, room
        // for four times ±20 Hz plus the signal's own width, little noise.
        var step = Math.Max(1, (int)Math.Round(_rate / 200));
        var outRate = _rate / step;
        var n = (FftSize / step) - 1;
        var mixed = new Complex[FftSize];
        var turn = Complex.FromPolarCoordinates(1, -2 * Math.PI * centreHz / _rate);
        var phasor = Complex.One;
        for (var i = 0; i < FftSize; i++)
        {
            mixed[i] = _ring[(_ringAt + i) % FftSize] * phasor;
            phasor *= turn;
            if ((i & 1023) == 1023)
            {
                phasor /= phasor.Magnitude;
            }
        }

        var x4 = new Complex[n];
        for (var j = 0; j < n; j++)
        {
            var sum = Complex.Zero;
            for (var i = j * step; i < (j + 2) * step; i++)
            {
                sum += mixed[i];
            }

            x4[j] = sum * sum * (sum * sum);
        }

        // The line at four times the offset, within ±SearchHz, in quarter-hertz steps.
        const double SearchHz = 20;
        var powers = new List<(double Hz, double Power)>();
        for (var f = -SearchHz; f <= SearchHz; f += 0.25)
        {
            var r = Complex.FromPolarCoordinates(1, -2 * Math.PI * 4 * f / outRate);
            var z = Complex.One;
            var acc = Complex.Zero;
            for (var j = 0; j < n; j++)
            {
                acc += x4[j] * z;
                z *= r;
            }

            powers.Add((f, acc.Magnitude * acc.Magnitude));
        }

        var best = powers.MaxBy(p => p.Power);
        var median = Median(powers.Select(p => p.Power));
        return best.Power >= FourthLineOver * median ? centreHz + best.Hz : null;
    }

    /// <summary>The fourth-power line must stand this far over the median of the 161 points looked at (≈ 12 dB).</summary>
    private const double FourthLineOver = 16;

    /// <summary>Plain-spectrum power within ±<paramref name="halfHz"/> of a frequency.</summary>
    private double Energy(double hz, double halfHz)
    {
        var binHz = _rate / FftSize;
        var sum = 0.0;
        for (var k = (int)Math.Round((hz - halfHz) / binHz); k <= (int)Math.Round((hz + halfHz) / binHz); k++)
        {
            sum += _power1[((k % FftSize) + FftSize) % FftSize];
        }

        return sum;
    }

    /// <summary>Drops traces that never locked or have gone, and duplicates of a stronger trace.</summary>
    private void Prune()
    {
        _rejected.RemoveAll(r => r.Until <= Samples);
        for (var i = _traces.Count - 1; i >= 0; i--)
        {
            var t = _traces[i];
            var duplicate = _traces.Any(o => o != t && o.Speed is not null && Covers(o, t));
            if (duplicate || t.Gone(Samples))
            {
                // A duplicate's text is the other trace's too: drop it.
                if (!duplicate)
                {
                    t.Finish();
                }

                _traces.RemoveAt(i);
                if (!duplicate && !t.EverLocked)
                {
                    _rejected.Add((t.FrequencyHz, Samples + (long)(10 * _rate)));
                }
            }
        }
    }

    /// <summary>Whether a frequency is half-way between two traces (where their squared cross term lies).</summary>
    private bool IsMidpoint(double hz) =>
        _traces.Any(a => _traces.Any(b => b != a && Math.Abs(((a.FrequencyHz + b.FrequencyHz) / 2) - hz) < 3));

    /// <summary>
    /// Whether a line at <paramref name="hz"/> belongs to trace <paramref name="t"/>: its carrier,
    /// one of its side lines, or (while its speed is not known) a weaker line within the width
    /// of the fastest speed, which the skirt of a PSK125 signal leaves.
    /// </summary>
    private static bool Near(PskTrace t, double hz, double power)
    {
        var d = hz - t.FrequencyHz;
        if (Math.Abs(d) < Math.Max(8, 0.6 * t.Baud))
        {
            return true;
        }

        if (t.Speed is { } baud)
        {
            return IsSideband(d, baud);
        }

        return Math.Abs(d) < 0.6 * Speeds[^1] && power < 0.25 * t.LinePower;
    }

    /// <summary>
    /// Whether a frequency difference is where a squared PSK signal has side lines: a multiple of
    /// half a symbol rate (of <paramref name="baud"/>, or of any of the speeds).
    /// </summary>
    internal static bool IsSideband(double differenceHz, double? baud = null)
    {
        var d = Math.Abs(differenceHz);
        foreach (var b in baud is { } one ? [one] : Speeds)
        {
            for (var k = 1; k <= 8; k++)
            {
                if (Math.Abs(d - (k * b / 2)) < 2.5)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Whether trace <paramref name="o"/> already decodes the signal <paramref name="t"/> is on:
    /// the same carrier, or a side line of it at the same speed. The stronger is kept, and the
    /// older one when they are about equal, so a running line is not split.
    /// </summary>
    private static bool Covers(PskTrace o, PskTrace t)
    {
        var d = o.FrequencyHz - t.FrequencyHz;
        // A much weaker trace on a side line is the same signal whatever speed it settled on.
        var same = Math.Abs(d) < 0.5 * o.Baud
            || (IsSideband(d, o.Baud) && (t.Speed is null || t.Speed == o.Speed || t.Level < 0.7 * o.Level));
        if (!same)
        {
            return false;
        }

        if (o.Level > 1.5 * t.Level)
        {
            return true;
        }

        if (o.Level * 1.5 < t.Level)
        {
            return false;
        }

        // About equal: the older trace stays; of two started together, the stronger.
        return o.Started != t.Started ? o.Started < t.Started : o.Level != t.Level ? o.Level > t.Level : o.Id < t.Id;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }
}

/// <summary>One PSK signal in the browser's passband.</summary>
public sealed class PskTrace
{
    /// <summary>Decimated rate the demodulators run at: room for PSK125 and the frequency error.</summary>
    private const double TargetRate = 1000;

    private const double DecideSeconds = 2.5;

    /// <summary>
    /// Symbols BPSK characters are held: the QPSK demodulator locks about 10 symbols into QPSK
    /// text and the BPSK one may still be decoding it, so the margin is generous.
    /// </summary>
    private const int HoldSymbols = 40;
    private const double GiveUpSeconds = 6;
    private const double LostSeconds = 8;
    private const double IdleSeconds = 3;
    private const int MaxLine = 100;

    private readonly PskBrowser _browser;
    private readonly double _rate;
    private readonly Nco _nco;
    private readonly ComplexFirDecimator _decimator;
    private readonly double _outRate;
    private readonly PskDemodulator[] _candidates;
    private readonly PskDemodulator[] _qpskCandidates;
    private readonly List<PskCharacter>[] _pending;
    private readonly List<PskCharacter>[] _qpskPending;
    private readonly List<PskCharacter> _qpskChars = [];
    private readonly Queue<PskCharacter> _bpskHeld = new();

    /// <summary>Frequency of the line's latest character, when it was decoded.</summary>
    private double? _lineHz;
    private PskDemodulator? _qpsk;
    private int _lineQpsk;
    private int _lineChars;
    private readonly List<PskCharacter> _chars = [];
    private readonly StringBuilder _line = new();
    private float[] _mixed = [];
    private float[] _decimated = [];
    private Complex[] _complex = [];
    private PskDemodulator? _demod;
    private long _lineStart;
    private long _lastChar;
    private long _lastLocked;
    private double _snrSum;
    private int _snrCount;

    internal PskTrace(PskBrowser browser, double rate, double frequencyHz, long started, double linePower, long id)
    {
        LinePower = linePower;
        Id = id;
        _browser = browser;
        _rate = rate;
        CentreHz = frequencyHz;
        Started = started;
        _lastLocked = started;
        _nco = new Nco(frequencyHz, rate);
        var decimation = Math.Max(1, (int)Math.Floor(rate / TargetRate));
        _outRate = rate / decimation;
        var taps = FirDesign.TapsForTransition(150 / rate);
        _decimator = new ComplexFirDecimator(FirDesign.LowPass(taps, Math.Min(0.45, 300 / rate)), decimation);
        _candidates = [.. PskBrowser.Speeds.Select(b => new PskDemodulator(_outRate, b))];
        _qpskCandidates = [.. PskBrowser.Speeds.Select(b => new PskDemodulator(_outRate, b, qpsk: true))];
        _pending = [.. _candidates.Select(_ => new List<PskCharacter>())];
        _qpskPending = [.. _candidates.Select(_ => new List<PskCharacter>())];
    }

    /// <summary>Where the trace was found, Hz from 0.</summary>
    public double CentreHz { get; }

    /// <summary>The carrier as tracked now.</summary>
    public double FrequencyHz => CentreHz + Active.OffsetHz;

    public long Started { get; }

    /// <summary>Power of the squared-signal line the trace was started on.</summary>
    internal double LinePower { get; }

    internal long Id { get; }

    /// <summary>The speed, once known.</summary>
    public double? Speed => _demod?.Baud;

    public double Baud => Active.Baud;

    public double Quality => Active.Quality;

    public double SnrDb => Active.SnrDb;

    public double Level => Active.Level;

    /// <summary>Locked onto a PSK signal (one that reverses phase, not a plain carrier).</summary>
    public bool Locked => Active.Modulated;

    /// <summary>The QPSK demodulator has the signal (the BPSK one has lost it).</summary>
    public bool IsQpsk => Active.IsQpsk;

    /// <summary>The demodulator that has the signal now: QPSK while it is locked (only QPSK text locks it), else BPSK.</summary>
    private PskDemodulator Active =>
        _demod is null ? Best : _qpsk!.Modulated ? _qpsk : _demod;

    public bool EverLocked { get; private set; }

    private PskDemodulator Best => _candidates.Concat(_qpskCandidates).MaxBy(d => d.Modulated ? d.TimingStrength : -1)!;

    internal void Process(ReadOnlySpan<Complex> input, long firstSample)
    {
        if (_mixed.Length < 2 * input.Length)
        {
            _mixed = new float[2 * input.Length];
            _decimated = new float[2 * input.Length];
            _complex = new Complex[input.Length];
        }

        for (var i = 0; i < input.Length; i++)
        {
            _mixed[2 * i] = (float)input[i].Real;
            _mixed[(2 * i) + 1] = (float)input[i].Imaginary;
        }

        var mixed = _mixed.AsSpan(0, 2 * input.Length);
        _nco.MixDown(mixed, mixed);
        var n = _decimator.Process(mixed, _decimated);
        for (var i = 0; i < n; i++)
        {
            _complex[i] = new Complex(_decimated[2 * i], _decimated[(2 * i) + 1]);
        }

        var block = _complex.AsSpan(0, n);
        var end = firstSample + input.Length;

        if (_demod is null)
        {
            for (var k = 0; k < _candidates.Length; k++)
            {
                _candidates[k].Process(block, _pending[k]);
                _qpskCandidates[k].Process(block, _qpskPending[k]);
            }

            if (_candidates.Concat(_qpskCandidates).Any(d => d.Modulated))
            {
                EverLocked = true;
                _lastLocked = end;
            }

            if (end - Started >= DecideSeconds * _rate && Best.Modulated)
            {
                // The speed whose envelope rhythm is strongest, locked or not: QPSK text does not
                // lock a BPSK demodulator, and the QPSK one takes longer to lock.
                var k = Enumerable.Range(0, _candidates.Length).MaxBy(i => _candidates[i].TimingStrength);
                _demod = _candidates[k];
                _qpsk = _qpskCandidates[k];
                Merge(_pending[k], _qpskPending[k]);
            }

            return;
        }

        _chars.Clear();
        _qpskChars.Clear();
        _demod.Process(block, _chars);
        _qpsk!.Process(block, _qpskChars);
        if (_demod.Modulated || _qpsk.Modulated)
        {
            _lastLocked = end;
        }

        Merge(_chars, _qpskChars);

        if (_line.Length > 0 && end - _lastChar > IdleSeconds * _rate)
        {
            EndLine();
        }
    }

    internal bool Gone(long now) =>
        (!EverLocked && now - Started > GiveUpSeconds * _rate) || (EverLocked && now - _lastLocked > LostSeconds * _rate);

    /// <summary>The trace is dropped: what is held goes out, and the line ends.</summary>
    internal void Finish()
    {
        Merge([], [], flush: true);
        EndLine();
    }

    internal void EndLine()
    {
        var text = _line.ToString().Trim();
        var hz = _lineHz;
        _lineHz = null;
        var snr = _snrCount > 0 ? _snrSum / _snrCount : SnrDb;
        var qpsk = _lineQpsk * 2 > _lineChars;
        _lineQpsk = 0;
        _lineChars = 0;
        _line.Clear();
        _snrSum = 0;
        _snrCount = 0;
        if (text.Count(char.IsAsciiLetterOrDigit) >= 3)
        {
            _browser.Report(new PskLine(hz ?? FrequencyHz, Baud, text, _lineStart, snr, qpsk));
        }
    }

    /// <summary>
    /// The QPSK characters, and the BPSK ones from where the QPSK demodulator was not locked, in
    /// time order. Only QPSK text locks the QPSK demodulator (BPSK fits both its sidebands alike);
    /// the BPSK one stays locked a little into QPSK text after the idle that starts it, decoding nonsense.
    /// BPSK characters wait <see cref="HoldSymbols"/> for that, as long as it takes the QPSK
    /// demodulator to tell its text from BPSK.
    /// </summary>
    private void Merge(List<PskCharacter> bpsk, List<PskCharacter> qpsk, bool flush = false)
    {
        foreach (var c in bpsk)
        {
            _bpskHeld.Enqueue(c);
        }

        var hold = (long)(HoldSymbols * _outRate / (_demod ?? Best).Baud);
        var released = new List<PskCharacter>();
        while (_bpskHeld.Count > 0 && (flush || _bpskHeld.Peek().Sample <= _demod!.Samples - hold))
        {
            var c = _bpskHeld.Dequeue();
            if (_qpsk is null || (!_qpsk.WasModulated(c.Sample) && !_qpsk.WasModulated(c.Sample + hold)))
            {
                released.Add(c);
            }
        }

        var all = released.Select(c => (c, Qpsk: false))
            .Concat(qpsk.Select(c => (c, Qpsk: true)))
            .OrderBy(x => x.c.Sample);
        foreach (var (c, isQpsk) in all)
        {
            _lineChars++;
            if (isQpsk)
            {
                _lineQpsk++;
            }

            Add(c);
        }
    }

    /// <summary>Input sample index of a demodulator sample count (the demodulators count from the trace's start).</summary>
    private long ToInput(long demodSample) =>
        Started + (long)(demodSample * (_rate / _outRate));

    private void Add(PskCharacter ch)
    {
        var (c, sample) = (ch.Value, ToInput(ch.Sample));
        _lineHz = CentreHz + ch.OffsetHz;
        if (_line.Length == 0)
        {
            _lineStart = sample;
        }

        _lastChar = sample;
        _snrSum += ch.SnrDb;
        _snrCount++;
        if (c is '\n' or '\r')
        {
            EndLine();
            return;
        }

        if (c == '\b')
        {
            if (_line.Length > 0)
            {
                _line.Length--;
            }

            return;
        }

        if (!char.IsControl(c))
        {
            _line.Append(c);
            if (_line.Length >= MaxLine)
            {
                EndLine();
            }
        }
    }
}
