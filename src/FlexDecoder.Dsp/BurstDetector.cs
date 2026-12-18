namespace FlexDecoder.Dsp;

/// <summary>A stretch of channel I/Q where something was transmitting.</summary>
/// <param name="StartSample">Index of the first I/Q pair in <paramref name="Samples"/>, counted from the start of the stream.</param>
/// <param name="Samples">Interleaved I/Q, including a little lead-in before and tail after the burst.</param>
/// <param name="SampleRate">Rate of <paramref name="Samples"/>, Hz.</param>
/// <param name="ActiveDuration">Time the power stayed above the threshold, without lead-in and tail.</param>
/// <param name="PeakSnrDb">Strongest window's power over the noise floor, dB.</param>
/// <param name="MeanSnrDb">Mean power over the noise floor while active, dB.</param>
/// <param name="NoiseDbfs">Noise floor when the burst began, dBFS.</param>
public sealed record Burst(
    long StartSample,
    float[] Samples,
    double SampleRate,
    TimeSpan ActiveDuration,
    double PeakSnrDb,
    double MeanSnrDb,
    double NoiseDbfs)
{
    public int PairCount => Samples.Length / 2;

    public TimeSpan Start => TimeSpan.FromSeconds(StartSample / SampleRate);

    public TimeSpan Duration => TimeSpan.FromSeconds(PairCount / SampleRate);
}

/// <summary>Settings for <see cref="BurstDetector"/>. Defaults suit one HFDL channel at about 12 kHz.</summary>
public sealed record BurstDetectorOptions
{
    /// <summary>Length of each power measurement.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>A burst starts when a window is this far above the noise floor.</summary>
    public double StartThresholdDb { get; init; } = 6;

    /// <summary>A burst continues while windows stay this far above the noise floor (hysteresis).</summary>
    public double ContinueThresholdDb { get; init; } = 3;

    /// <summary>How long the power may stay below the continue threshold before the burst ends (fades).</summary>
    public TimeSpan Hangover { get; init; } = TimeSpan.FromMilliseconds(60);

    /// <summary>Bursts active for less than this are dropped as clicks and noise.</summary>
    public TimeSpan MinDuration { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>A burst is cut off at this length, so a steady carrier cannot grow one without limit.</summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Samples kept before the start, so the demodulator sees the whole preamble.</summary>
    public TimeSpan LeadIn { get; init; } = TimeSpan.FromMilliseconds(40);

    /// <summary>Span of recent windows the noise floor is estimated from.</summary>
    public TimeSpan NoiseHistory { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Percentile of recent window powers taken as the noise floor; low, so busy channels still work.</summary>
    public double NoisePercentile { get; init; } = 0.2;

    /// <summary>No detection until this much history exists.</summary>
    public TimeSpan WarmUp { get; init; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>
/// Finds transmissions in one channel by their power: a burst starts when power rises a set
/// amount above the noise floor and ends when it has fallen back for a short hangover.
/// Needs no knowledge of the HFDL waveform, so it also feeds the preamble search that
/// comes later. Feed it any block sizes; the result does not depend on how input is split.
/// </summary>
public sealed class BurstDetector
{
    private readonly BurstDetectorOptions _options;
    private readonly int _windowPairs;
    private readonly int _hangoverWindows;
    private readonly int _minWindows;
    private readonly int _maxWindows;
    private readonly int _leadInWindows;
    private readonly int _warmUpWindows;
    private readonly double[] _noiseRing;
    private readonly double[] _sortScratch;
    private int _noiseCount;
    private int _noiseNext;

    // The window being measured.
    private readonly float[] _window;
    private int _windowFill;
    private double _windowPower;
    private long _windowStartPair;

    // Recent windows kept for lead-in while idle.
    private readonly Queue<(long Start, float[] Samples)> _leadIn = new();

    // The burst in progress.
    private bool _inBurst;
    private readonly List<float> _burst = [];
    private long _burstStart;
    private int _activeWindows;
    private int _quietWindows;
    private double _peakPower;
    private double _activePowerSum;
    private int _loudWindows;
    private double _burstNoise;

    public BurstDetector(double sampleRate, BurstDetectorOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        SampleRate = sampleRate;
        _options = options ?? new BurstDetectorOptions();

        _windowPairs = Math.Max(1, (int)Math.Round(sampleRate * _options.Window.TotalSeconds));
        var windowSeconds = _windowPairs / sampleRate;
        int Windows(TimeSpan t) => Math.Max(1, (int)Math.Ceiling(t.TotalSeconds / windowSeconds));

        _hangoverWindows = Windows(_options.Hangover);
        _minWindows = Windows(_options.MinDuration);
        _maxWindows = Windows(_options.MaxDuration);
        _leadInWindows = Windows(_options.LeadIn);
        _warmUpWindows = Windows(_options.WarmUp);
        _noiseRing = new double[Windows(_options.NoiseHistory)];
        _sortScratch = new double[_noiseRing.Length];
        _window = new float[_windowPairs * 2];
    }

    public double SampleRate { get; }

    /// <summary>Current noise floor in dBFS, or null before warm-up.</summary>
    public double? NoiseDbfs => _noiseCount >= _warmUpWindows ? PowerDb(NoiseFloor()) : null;

    /// <summary>I/Q pairs processed so far.</summary>
    public long PairsProcessed { get; private set; }

    /// <summary>Processes interleaved I/Q and returns the bursts that ended within it.</summary>
    public IReadOnlyList<Burst> Process(ReadOnlySpan<float> iq)
    {
        if (iq.Length % 2 != 0)
        {
            throw new ArgumentException("I/Q input must hold whole pairs.", nameof(iq));
        }

        List<Burst>? completed = null;
        for (var i = 0; i < iq.Length; i += 2)
        {
            var re = iq[i];
            var im = iq[i + 1];
            _window[_windowFill * 2] = re;
            _window[(_windowFill * 2) + 1] = im;
            _windowPower += (re * (double)re) + (im * (double)im);
            _windowFill++;
            PairsProcessed++;

            if (_windowFill == _windowPairs)
            {
                if (EndWindow() is { } burst)
                {
                    (completed ??= []).Add(burst);
                }
            }
        }

        return completed ?? (IReadOnlyList<Burst>)[];
    }

    /// <summary>Ends a burst still in progress (end of a file, or the source stopping).</summary>
    public Burst? Flush()
    {
        if (!_inBurst)
        {
            return null;
        }

        if (_windowFill > 0)
        {
            _burst.AddRange(_window.AsSpan(0, _windowFill * 2));
        }

        return FinishBurst();
    }

    private Burst? EndWindow()
    {
        var power = _windowPower / _windowPairs;
        var samples = _window.ToArray();
        var start = _windowStartPair;
        _windowStartPair += _windowPairs;
        _windowFill = 0;
        _windowPower = 0;

        var noise = _noiseCount >= _warmUpWindows ? NoiseFloor() : double.NaN;
        AddNoiseSample(power);

        if (double.IsNaN(noise))
        {
            KeepForLeadIn(start, samples);
            return null;
        }

        var snrDb = PowerDb(power) - PowerDb(noise);
        if (!_inBurst)
        {
            if (snrDb < _options.StartThresholdDb)
            {
                KeepForLeadIn(start, samples);
                return null;
            }

            _inBurst = true;
            _burst.Clear();
            _burstStart = _leadIn.Count > 0 ? _leadIn.Peek().Start : start;
            foreach (var (_, lead) in _leadIn)
            {
                _burst.AddRange(lead);
            }

            _leadIn.Clear();
            _activeWindows = 0;
            _quietWindows = 0;
            _peakPower = 0;
            _activePowerSum = 0;
            _loudWindows = 0;
            _burstNoise = noise;
        }

        _burst.AddRange(samples);
        if (snrDb >= _options.ContinueThresholdDb)
        {
            // Quiet windows inside the burst were real fades: count them as active.
            _activeWindows += _quietWindows + 1;
            _quietWindows = 0;
            _activePowerSum += power;
            _loudWindows++;
            _peakPower = Math.Max(_peakPower, power);
        }
        else
        {
            _quietWindows++;
        }

        if (_quietWindows > _hangoverWindows || _activeWindows + _quietWindows >= _maxWindows)
        {
            return FinishBurst();
        }

        return null;
    }

    private Burst? FinishBurst()
    {
        _inBurst = false;
        var active = _activeWindows;
        Burst? result = null;
        if (active >= _minWindows)
        {
            result = new Burst(
                _burstStart,
                [.. _burst],
                SampleRate,
                TimeSpan.FromSeconds(active * _windowPairs / SampleRate),
                PowerDb(_peakPower) - PowerDb(_burstNoise),
                PowerDb(_activePowerSum / Math.Max(1, _loudWindows)) - PowerDb(_burstNoise),
                PowerDb(_burstNoise));
        }

        _burst.Clear();
        _activeWindows = 0;
        _quietWindows = 0;
        return result;
    }

    private void KeepForLeadIn(long start, float[] samples)
    {
        _leadIn.Enqueue((start, samples));
        while (_leadIn.Count > _leadInWindows)
        {
            _leadIn.Dequeue();
        }
    }

    private void AddNoiseSample(double power)
    {
        _noiseRing[_noiseNext] = power;
        _noiseNext = (_noiseNext + 1) % _noiseRing.Length;
        _noiseCount = Math.Min(_noiseCount + 1, _noiseRing.Length);
    }

    private double NoiseFloor()
    {
        var span = _sortScratch.AsSpan(0, _noiseCount);
        _noiseRing.AsSpan(0, _noiseCount).CopyTo(span);
        span.Sort();
        var index = (int)Math.Clamp(Math.Round(_options.NoisePercentile * (_noiseCount - 1)), 0, _noiseCount - 1);
        return Math.Max(span[index], 1e-20);
    }

    private static double PowerDb(double power) => 10 * Math.Log10(Math.Max(power, 1e-20));
}
