namespace FlexDecoder.Dsp;

/// <summary>One averaged power spectrum.</summary>
/// <param name="PowerDb">Power per bin, dBFS (a full-scale tone reads about 0), lowest frequency first.</param>
/// <param name="LowHz">Frequency of the first bin.</param>
/// <param name="HighHz">Frequency just past the last bin.</param>
public sealed record SpectrumFrame(float[] PowerDb, double LowHz, double HighHz)
{
    public double BinWidthHz => (HighHz - LowHz) / PowerDb.Length;

    /// <summary>Frequency at the centre of bin <paramref name="index"/>.</summary>
    public double FrequencyOf(int index) => LowHz + ((index + 0.5) * BinWidthHz);

    /// <summary>
    /// Equivalent noise bandwidth of the analysis window, in bins: N·Σw²/(Σw)². Levels are
    /// scaled so a tone reads its own power, so noise and band power read this much high
    /// unless divided by it. 1 when the window is not known.
    /// </summary>
    public double NoiseBandwidthBins { get; init; } = 1;
}

/// <summary>
/// Turns a sample stream into averaged power spectra at a steady frame rate for display.
/// Complex I/Q gives centre ± rate/2; real audio gives dial to dial + rate/2. Only as many
/// samples are transformed as the frame rate needs; the rest are skipped.
/// </summary>
public sealed class SpectrumAnalyzer
{
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly float[] _buffer;
    private readonly float[] _work;
    private readonly double[] _sum;
    private readonly double _windowGain;
    private readonly double _noiseBandwidthBins;
    private int _filled;
    private int _averaged;
    private long _skip;
    private double _rate;
    private double _centre;
    private bool _complex;

    /// <param name="fftSize">Bins per frame (power of two).</param>
    /// <param name="framesPerSecond">Frames produced per second of signal.</param>
    /// <param name="averaging">FFTs averaged into each frame.</param>
    public SpectrumAnalyzer(int fftSize = 4096, double framesPerSecond = 15, int averaging = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(framesPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(averaging);
        _fft = new Fft(fftSize);
        _window = Fft.BlackmanHarris(fftSize);
        _buffer = new float[fftSize * 2];
        _work = new float[fftSize * 2];
        _sum = new double[fftSize];
        _windowGain = _window.Sum(w => (double)w);
        _noiseBandwidthBins = fftSize * _window.Sum(w => (double)w * w) / (_windowGain * _windowGain);
        FramesPerSecond = framesPerSecond;
        Averaging = averaging;
    }

    public int FftSize => _fft.Size;

    public double FramesPerSecond { get; }

    public int Averaging { get; }

    /// <summary>
    /// Adds samples (interleaved I/Q when <paramref name="complex"/>, else real) and returns the
    /// frames completed by them, usually none or one.
    /// </summary>
    public IReadOnlyList<SpectrumFrame> Process(ReadOnlySpan<float> samples, bool complex, double sampleRate, double centreHz)
    {
        if (sampleRate <= 0)
        {
            return [];
        }

        if (complex != _complex || sampleRate != _rate || centreHz != _centre)
        {
            _complex = complex;
            _rate = sampleRate;
            _centre = centreHz;
            Reset();
        }

        var frames = new List<SpectrumFrame>();
        var count = complex ? samples.Length / 2 : samples.Length;
        var i = 0;
        while (i < count)
        {
            if (_skip > 0)
            {
                var skipped = (int)Math.Min(_skip, count - i);
                _skip -= skipped;
                i += skipped;
                continue;
            }

            var take = Math.Min(FftSize - _filled, count - i);
            for (var k = 0; k < take; k++)
            {
                var n = _filled + k;
                if (complex)
                {
                    _buffer[2 * n] = samples[2 * (i + k)];
                    _buffer[(2 * n) + 1] = samples[(2 * (i + k)) + 1];
                }
                else
                {
                    _buffer[2 * n] = samples[i + k];
                    _buffer[(2 * n) + 1] = 0;
                }
            }

            _filled += take;
            i += take;
            if (_filled < FftSize)
            {
                break;
            }

            _filled = 0;
            Accumulate();
            if (++_averaged >= Averaging)
            {
                frames.Add(Emit());
                _averaged = 0;
                Array.Clear(_sum);
            }

            // Space the FFTs so Averaging of them span one frame period.
            var hop = sampleRate / FramesPerSecond / Averaging;
            _skip = Math.Max(0, (long)hop - FftSize);
        }

        return frames;
    }

    private void Reset()
    {
        _filled = 0;
        _averaged = 0;
        _skip = 0;
        Array.Clear(_sum);
    }

    private void Accumulate()
    {
        for (var n = 0; n < FftSize; n++)
        {
            _work[2 * n] = _buffer[2 * n] * _window[n];
            _work[(2 * n) + 1] = _buffer[(2 * n) + 1] * _window[n];
        }

        _fft.Forward(_work);
        for (var n = 0; n < FftSize; n++)
        {
            var re = _work[2 * n];
            var im = _work[(2 * n) + 1];
            _sum[n] += (re * re) + (im * im);
        }
    }

    private SpectrumFrame Emit()
    {
        // A full-scale complex tone has |X| = window gain; a real one has half that in each of its two bins.
        var reference = _windowGain * _windowGain * Averaging;
        if (_complex)
        {
            var db = new float[FftSize];
            var half = FftSize / 2;
            for (var n = 0; n < FftSize; n++)
            {
                var src = (n + half) % FftSize; // negative frequencies first
                db[n] = ToDb(_sum[src] / reference);
            }

            return new SpectrumFrame(db, _centre - (_rate / 2), _centre + (_rate / 2)) { NoiseBandwidthBins = _noiseBandwidthBins };
        }
        else
        {
            var half = FftSize / 2;
            var db = new float[half];
            for (var n = 0; n < half; n++)
            {
                db[n] = ToDb(4 * _sum[n] / reference);
            }

            return new SpectrumFrame(db, _centre, _centre + (_rate / 2)) { NoiseBandwidthBins = _noiseBandwidthBins };
        }
    }

    private static float ToDb(double power) => (float)(10 * Math.Log10(Math.Max(power, 1e-20)));
}
