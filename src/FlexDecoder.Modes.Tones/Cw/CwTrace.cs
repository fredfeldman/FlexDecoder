using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Tones.Cw;

/// <summary>A line of Morse text from one carrier.</summary>
/// <param name="OffsetHz">Carrier frequency relative to 0 Hz of the browser's input.</param>
/// <param name="Wpm">Speed, words per minute (PARIS).</param>
/// <param name="StartSample">Input sample at which the line's first mark began.</param>
/// <param name="SnrDb">Carrier (key down) over the noise in 500 Hz.</param>
public sealed record CwLine(double OffsetHz, double Wpm, string Text, long StartSample, double SnrDb);

/// <summary>One keyed carrier in the browser's passband: its samples, its speed and the line being received.</summary>
public sealed class CwTrace
{
    /// <summary>Frames a second: 4 ms, a sixth of a dot at 50 WPM.</summary>
    private const double TargetRate = 250;

    /// <summary>Speeds tried, words per minute.</summary>
    internal const double MinWpm = 6;
    internal const double MaxWpm = 50;
    private const double SpeedStep = 1.15;

    /// <summary>The speed is judged on this much of the latest signal.</summary>
    private const double SpeedSeconds = 12;

    /// <summary>Once known, the speed is judged again this often.</summary>
    private const int SpeedEvery = 3;

    /// <summary>Frames a dot, at least, while speeds are compared: more tell no more.</summary>
    private const double CoarseDot = 6;

    /// <summary>
    /// A new speed must be this much more likely (log) than the one in use, and more so the
    /// further it is from it: another operator soon makes that up, a stretch of noise does not.
    /// </summary>
    private const double SpeedMargin = 4;
    private const double JumpMargin = 30;

    /// <summary>Text is settled once this many dots have followed it.</summary>
    private const double SettleDots = 14;

    /// <summary>
    /// Evidence is counted as if the noise were at least this (seconds, over the carrier's power):
    /// a strong signal's elements are not perfect either, and no single one may outweigh the rest.
    /// </summary>
    private const double ModelNoise = 0.0013;

    private const double StepSeconds = 1;

    /// <summary>The first text waits for this much signal: a few letters fit more than one speed.</summary>
    private const double FirstSeconds = 6;
    private const double LongestSeconds = 20;
    private const double IdleSeconds = 4;
    private const double GoneSeconds = 10;
    private const int MaxLine = 100;

    private readonly CwBrowser _browser;
    private readonly double _rate;
    private readonly double _frameRate;
    private readonly ComplexFirDecimator _decimator;
    private readonly Speed[] _speeds;
    private readonly CwTiming _finest;
    private int _readsSinceSpeed;
    private bool _begun;
    private readonly List<Complex> _frames = [];
    private readonly List<Complex> _recent = [];
    private long _recentUpTo;
    private readonly StringBuilder _line = new();
    private readonly List<CwSegment> _segments = [];
    private float[] _mixed = [];
    private float[] _decimated = [];
    private Complex _phasor = Complex.One;
    private long _firstFrame;
    private int _sinceRead;
    private CwTiming? _timing;
    private double _level;
    private long _lineStart;
    private long _lastMark = -1;
    private double _lineLevel;
    private int _lineMarks;
    private int _lineCharacters;
    private double _linePlausibility;
    private double _lineMisfit;
    private double _lineDots;

    internal CwTrace(CwBrowser browser, double rate, double frequencyHz, long started)
    {
        _browser = browser;
        _rate = rate;
        FrequencyHz = frequencyHz;
        Started = started;
        var decimation = Math.Max(1, (int)Math.Round(rate / TargetRate));
        _frameRate = rate / decimation;

        // ±50 Hz: room for 50 WPM keying; the matched window then narrows it to the speed.
        _decimator = new ComplexFirDecimator(FirDesign.LowPass(FirDesign.TapsForTransition(60 / rate), 80 / rate), decimation);
        var count = (int)Math.Ceiling(Math.Log(MaxWpm / MinWpm) / Math.Log(SpeedStep)) + 1;
        _speeds = [.. Enumerable.Range(0, count).Select(k => Speed.Of(CwEncoder.DotSeconds(MaxWpm / Math.Pow(SpeedStep, k)) * _frameRate))];
        _finest = _speeds[0].Timing;
    }

    /// <summary>A speed to compare: its window, and the same speed at a coarser step, which is quicker to read.</summary>
    private sealed record Speed(CwTiming Timing, CwTiming Coarse, int Step)
    {
        public static Speed Of(double dotFrames)
        {
            var step = Math.Max(1, (int)(dotFrames / CoarseDot));
            var timing = new CwTiming(dotFrames);
            return new Speed(timing, step == 1 ? timing : new CwTiming(dotFrames / step), step);
        }
    }

    public double FrequencyHz { get; private set; }

    public long Started { get; }

    /// <summary>Speed, once known.</summary>
    public double? Wpm => _timing is null ? null : CwEncoder.DotSeconds(1) * _frameRate / _timing.DotFrames;

    /// <summary>Carrier over the noise in 500 Hz.</summary>
    public double SnrDb => SnrOf(_level);

    /// <summary>Some text has been read on it.</summary>
    public bool EverRead { get; private set; }

    /// <summary>Marks heard lately.</summary>
    public bool Active { get; private set; }

    /// <summary>Noise power per hertz around the carrier.</summary>
    internal double NoiseDensity { get; set; }

    private double SnrOf(double level) => 10 * Math.Log10(Math.Max(1e-3, level * level / (Math.Max(NoiseDensity, 1e-30) * 500)));

    /// <summary>Follows the carrier; the phase runs on, so nothing is lost.</summary>
    internal void Retune(double hz) => FrequencyHz = hz;

    internal void Process(ReadOnlySpan<Complex> input)
    {
        if (_mixed.Length < 2 * input.Length)
        {
            _mixed = new float[2 * input.Length];
            _decimated = new float[2 * input.Length];
        }

        var turn = Complex.FromPolarCoordinates(1, -2 * Math.PI * FrequencyHz / _rate);
        for (var i = 0; i < input.Length; i++)
        {
            var y = input[i] * _phasor;
            _mixed[2 * i] = (float)y.Real;
            _mixed[(2 * i) + 1] = (float)y.Imaginary;
            _phasor *= turn;
        }

        _phasor /= _phasor.Magnitude;
        var n = _decimator.Process(_mixed.AsSpan(0, 2 * input.Length), _decimated);
        for (var i = 0; i < n; i++)
        {
            _frames.Add(new Complex(_decimated[2 * i], _decimated[(2 * i) + 1]));
            if (++_sinceRead >= StepSeconds * _frameRate)
            {
                _sinceRead = 0;
                Read(finish: false);
            }
        }
    }

    /// <summary>No text for a while, or none at all.</summary>
    internal bool Gone(long now) => now - Math.Max(Started, ToInput(_lastMark)) > GoneSeconds * _rate && !Active && _line.Length == 0;

    internal void Finish()
    {
        // Half a second of silence, so a mark that ended with the input is a whole one.
        for (var i = 0; i < _frameRate / 2; i++)
        {
            _frames.Add(Complex.Zero);
        }

        Read(finish: true);
        EndLine();
    }

    /// <summary>Input sample of a frame counted from the trace's start, less the filter's delay.</summary>
    private long ToInput(long frame) => Started + Math.Max(0, (long)(frame * _rate / _frameRate) - (_decimator.TapCount / 2));

    private void Read(bool finish)
    {
        var frames = CollectionsMarshal.AsSpan(_frames);
        if (frames.Length < _frameRate || NoiseDensity <= 0)
        {
            return;
        }

        if (!finish && !_begun && _firstFrame + frames.Length < FirstSeconds * _frameRate)
        {
            return;
        }

        ChooseSpeed(frames);
        if (_timing is null)
        {
            return;
        }

        _begun = true;

        var likelihood = Likelihood(frames, _timing, Reference(frames), out var levels);
        _timing.Read(likelihood, _segments);

        // Settled: up to the last gap between characters with enough signal after it, or one that
        // is itself long enough (the end of a transmission).
        var settled = finish ? frames.Length : frames.Length - (int)(SettleDots * _timing.DotFrames);
        var last = _segments.FindLastIndex(s =>
            (s.Element == CwElement.CharacterGap && s.End <= settled) || (s.Element == CwElement.WordGap && s.Start <= settled));
        if (finish)
        {
            last = _segments.Count - 1;
        }

        Take(last + 1, levels);
        var waiting = _segments.Skip(last + 1).Any(s => s.Mark);
        var drop = last < 0 ? 0 : finish ? frames.Length : Math.Min(_segments[last].End, settled);
        if (_segments.Count == 0 || (last < 0 && frames.Length > LongestSeconds * _frameRate))
        {
            // Nothing but noise, or a carrier that never makes a character.
            drop = Math.Max(drop, settled);
        }

        _frames.RemoveRange(0, drop);
        _firstFrame += drop;
        var now = _firstFrame + _frames.Count;
        Active = waiting || (_lastMark >= 0 && now - _lastMark < IdleSeconds * _frameRate);
        if (!waiting && _line.Length > 0 && now - _lastMark > IdleSeconds * _frameRate)
        {
            EndLine();
        }
    }

    private void ChooseSpeed(ReadOnlySpan<Complex> frames)
    {
        // The speed is judged on the latest signal, read or not.
        _recent.AddRange(frames[(int)Math.Max(0, _recentUpTo - _firstFrame)..].ToArray());
        _recentUpTo = _firstFrame + frames.Length;
        var keep = (int)(SpeedSeconds * _frameRate);
        if (_recent.Count > keep)
        {
            _recent.RemoveRange(0, _recent.Count - keep);
        }

        if (_timing is not null && ++_readsSinceSpeed < SpeedEvery)
        {
            return;
        }

        _readsSinceSpeed = 0;
        var recent = CollectionsMarshal.AsSpan(_recent);
        var reference = Reference(recent);
        CwTiming? best = null;
        var bestScore = 0.0;
        if (_timing is not null)
        {
            var now = Speed.Of(_timing.DotFrames);
            best = _timing;
            bestScore = Score(recent, now, reference) + SpeedMargin;
        }

        foreach (var speed in _speeds)
        {
            var jump = _timing is null ? 0 : JumpMargin * Math.Abs(Math.Log(speed.Timing.DotFrames / _timing.DotFrames));
            var score = Score(recent, speed, reference) - jump;
            if (score > bestScore)
            {
                (best, bestScore) = (speed.Timing, score);
            }
        }

        if (best is null)
        {
            return;
        }

        // Finer than the steps: how long the elements really are.
        best.Read(Likelihood(recent, best, reference, out _), _segments);
        var sum = 0.0;
        var count = 0;
        foreach (var s in _segments)
        {
            if (s.Element is CwElement.Dot or CwElement.Dash or CwElement.ElementGap)
            {
                sum += Math.Log((s.End - s.Start) / (best.DotFrames * (s.Element == CwElement.Dash ? 3 : 1)));
                count++;
            }
        }

        var correction = count >= 6 ? sum / count : 0;
        _timing = Math.Abs(correction) > 0.03 ? new CwTiming(best.DotFrames * Math.Exp(Math.Clamp(correction, -0.3, 0.3))) : best;
        if (_timing.DotFrames < _finest.DotFrames)
        {
            _timing = _finest;
        }
    }

    private double Score(ReadOnlySpan<Complex> frames, Speed speed, double[] reference) =>
        speed.Coarse.Read(Likelihood(frames, speed.Timing, reference, out _, speed.Step));

    /// <summary>
    /// Log likelihood per frame that the carrier is on (Rician against Rayleigh magnitude), with
    /// the carrier's level followed through fades.
    /// </summary>
    /// <param name="reference">The level at the finest resolution (<see cref="Reference"/>), the same for
    /// every speed, so that a speed too slow, whose window blurs marks and gaps together, gains nothing by it.</param>
    private double[] Likelihood(ReadOnlySpan<Complex> frames, CwTiming timing, double[] reference, out double[] levels, int step = 1)
    {
        var r = timing.Smooth(frames, step);
        levels = Levels(r, timing, step);
        var result = new double[r.Length];
        for (var i = 0; i < r.Length; i++)
        {
            var a = levels[i];
            var density = Math.Max(NoiseDensity, reference[i * step] * reference[i * step] * ModelNoise);
            var noise = density * _frameRate / timing.IntegrationFrames;
            result[i] = (LogBessel(2 * r[i] * a / noise) - (a * a / noise)) * step / timing.IntegrationFrames;
        }

        return result;
    }

    private double[] Reference(ReadOnlySpan<Complex> frames) => Levels(_finest.Smooth(frames), _finest);

    /// <summary>
    /// The carrier's level around each frame: a high percentile of the magnitudes nearby, since
    /// the key is down not quite half the time; never far under the strongest, nor so weak that a
    /// dot of it would be lost in the noise. Where it is well clear of the noise it also falls
    /// away from each peak within a few dots, to follow quick fades.
    /// </summary>
    private double[] Levels(double[] r, CwTiming timing, int every = 1)
    {
        const double Fade = 0.1;
        const double FadeDots = 3;
        const double ClearOfNoise = 14;
        var step = Math.Max(1, (int)(0.25 * _frameRate / every));
        var reach = (int)(Math.Max(0.5 * _frameRate, 8 * timing.DotFrames) / every);
        var points = new double[((r.Length - 1) / step) + 2];
        for (var p = 0; p < points.Length; p++)
        {
            var from = Math.Clamp((p * step) - reach, 0, r.Length - 1);
            var to = Math.Clamp((p * step) + reach, from + 1, r.Length);
            var near = r[from..to];
            Array.Sort(near);
            points[p] = near[(int)(0.82 * (near.Length - 1))];
        }

        var least = Math.Max(Fade * points.Max(), Math.Sqrt(6 * NoiseDensity * _frameRate / timing.DotFrames));
        var levels = new double[r.Length];
        var decay = Math.Exp(-every / (FadeDots * timing.DotFrames));
        var clear = Math.Sqrt(ClearOfNoise * NoiseDensity * _frameRate / timing.IntegrationFrames);
        var forward = 0.0;
        for (var i = 0; i < r.Length; i++)
        {
            levels[i] = forward = Math.Max(r[i], forward * decay);
        }

        var backward = 0.0;
        for (var i = r.Length - 1; i >= 0; i--)
        {
            backward = Math.Max(r[i], backward * decay);
            var (p, f) = (i / step, (i % step) / (double)step);
            var usual = points[p] + (f * (points[p + 1] - points[p]));
            var peaks = Math.Max(clear, Math.Max(levels[i], backward));
            levels[i] = Math.Max(least, Math.Min(usual, peaks));
        }

        return levels;
    }

    /// <summary>ln I₀(x).</summary>
    private static double LogBessel(double x)
    {
        if (x > 8)
        {
            return x - (0.5 * Math.Log(2 * Math.PI * x)) + (1 / (8 * x));
        }

        double term = 1, sum = 1;
        for (var k = 1; k < 30 && term > 1e-9 * sum; k++)
        {
            term *= x * x / (4.0 * k * k);
            sum += term;
        }

        return Math.Log(sum);
    }

    /// <summary>Puts the first <paramref name="count"/> segments into the line.</summary>
    private void Take(int count, double[] levels)
    {
        var code = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            var s = _segments[i];
            if (s.Mark)
            {
                var start = _firstFrame + s.Start;
                if (_line.Length == 0 && code.Length == 0)
                {
                    _lineStart = ToInput(start);
                }

                code.Append(s.Element == CwElement.Dot ? '.' : '-');
                _lastMark = _firstFrame + s.End;
                _level += 0.1 * (levels[(s.Start + s.End) / 2] - _level);
                _lineLevel += levels[(s.Start + s.End) / 2];
                _lineMarks++;
                _lineDots += _timing!.DotFrames;
                _lineMisfit += Math.Abs(Math.Log((s.End - s.Start) / (_timing.DotFrames * (s.Element == CwElement.Dash ? 3 : 1))));
                continue;
            }

            if (s.Element == CwElement.ElementGap && i < count - 1)
            {
                continue;
            }

            Character(code);
            if (s.Element == CwElement.WordGap)
            {
                if (s.End - s.Start > IdleSeconds * _frameRate)
                {
                    EndLine();
                }
                else if (_line.Length > 0)
                {
                    _line.Append(' ');
                    if (_line.Length >= MaxLine)
                    {
                        EndLine();
                    }
                }
            }
        }

        Character(code);
    }

    private void Character(StringBuilder code)
    {
        if (code.Length == 0)
        {
            return;
        }

        var text = Morse.Decode(code.ToString());
        _lineCharacters++;
        _linePlausibility += Morse.Plausibility(code.ToString());
        _line.Append(text ?? Morse.Unknown);
        code.Clear();
    }

    private void EndLine()
    {
        var text = _line.ToString().Trim();
        if (_lineMarks > 0)
        {
            var line = new CwLine(FrequencyHz, 1.2 * _frameRate * _lineMarks / _lineDots, text, _lineStart, SnrOf(_lineLevel / _lineMarks));
            var quality = new CwLineQuality(_lineCharacters, line.Wpm, _linePlausibility, _lineMisfit / _lineMarks);
            if (_browser.Report(line, quality, EverRead))
            {
                EverRead = true;
            }
        }

        _line.Clear();
        _lineLevel = 0;
        _lineMarks = 0;
        _lineCharacters = 0;
        _linePlausibility = 0;
        _lineMisfit = 0;
        _lineDots = 0;
    }
}

/// <summary>How much a line looks like Morse.</summary>
/// <param name="Plausibility">Sum of <see cref="Morse.Plausibility"/> over its characters.</param>
/// <param name="Misfit">Mean deviation of the marks' lengths from a dot or a dash (log).</param>
internal readonly record struct CwLineQuality(int Characters, double Wpm, double Plausibility, double Misfit)
{
    /// <summary>
    /// Marks further off than this on average are hardly keyed by hand or machine: only text that
    /// is Morse beyond doubt passes with more (a close neighbour upsets the timing, not the text),
    /// and not at the top speed, where faster data ends up.
    /// </summary>
    private const double MaxMisfit = 0.21;
    private const double MaxMisfitClearText = 0.3;
    private const double ClearText = 0.6;
    private const double ClearTextMaxWpm = 45;

    private const double MinPlausibility = 5;
    private const double MinPlausibilityEach = 0.45;

    /// <summary>
    /// Marks this close to whole dots and dashes are evidence too: plain words, mostly short
    /// letters that noise also makes, then need less from the text.
    /// </summary>
    private const double ExactMisfit = 0.05;
    private const double LooseMisfit = 0.12;
    private const double ExactPlausibility = 3;
    private const double ExactPlausibilityEach = 0.1;

    /// <summary>Only keyers are this exact: enough characters that are not all dots or all dashes will do.</summary>
    private const double KeyerMisfit = 0.055;
    private const int KeyerCharacters = 8;
    private const double KeyerPlausibilityEach = -0.25;

    /// <param name="known">The signal has sent Morse before: short exchanges ("TU", "R") need no proof of their own.</param>
    public bool IsMorse(bool known)
    {
        if (Misfit <= KeyerMisfit && Characters >= KeyerCharacters && Plausibility >= KeyerPlausibilityEach * Characters)
        {
            return true;
        }

        var loose = Math.Clamp((Misfit - ExactMisfit) / (LooseMisfit - ExactMisfit), 0, 1);
        var least = ExactPlausibility + (loose * (MinPlausibility - ExactPlausibility));
        var leastEach = ExactPlausibilityEach + (loose * (MinPlausibilityEach - ExactPlausibilityEach));
        return Misfit <= (Plausibility >= ClearText * Characters && Wpm < ClearTextMaxWpm ? MaxMisfitClearText : MaxMisfit) && (known
            ? Plausibility >= -0.5 * Characters
            : Plausibility >= Math.Max(least, leastEach * Characters));
    }
}
