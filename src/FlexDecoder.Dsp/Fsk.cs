using System.Numerics;

namespace FlexDecoder.Dsp;

/// <summary>
/// Non-coherent binary FSK demodulator for complex baseband. Each tone is mixed to 0 Hz and
/// integrated over one symbol (a sliding matched filter). The output, one value per input sample,
/// is (mark − space) / (mark + space) energy: +1 is a clean mark, −1 a clean space, 0 no idea.
/// Mark is the higher tone (centre + shift/2), as transmitted on air.
/// </summary>
public sealed class FskDemodulator
{
    private readonly double _sampleRate;
    private readonly int _window;
    private readonly Complex[] _markHistory;
    private readonly Complex[] _spaceHistory;
    private Complex _markSum;
    private Complex _spaceSum;
    private Complex _markOsc = Complex.One;
    private Complex _spaceOsc = Complex.One;
    private Complex _markStep;
    private Complex _spaceStep;
    private int _index;
    private long _samples;
    private double _markPower;
    private double _spacePower;

    /// <param name="sampleRate">Baseband rate, samples per second.</param>
    /// <param name="baud">Symbol rate: the integration window is one symbol.</param>
    /// <param name="shiftHz">Mark minus space frequency.</param>
    /// <param name="centreHz">Midpoint of the two tones in the baseband.</param>
    public FskDemodulator(double sampleRate, double baud, double shiftHz, double centreHz = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baud);
        _sampleRate = sampleRate;
        Baud = baud;
        _window = Math.Max(2, (int)Math.Round(sampleRate / baud));
        _markHistory = new Complex[_window];
        _spaceHistory = new Complex[_window];
        Tune(centreHz, shiftHz);
    }

    public double Baud { get; }

    public double SampleRate => _sampleRate;

    public double CentreHz { get; private set; }

    public double ShiftHz { get; private set; }

    /// <summary>Samples in one symbol (the integration window).</summary>
    public double SamplesPerSymbol => _sampleRate / Baud;

    /// <summary>Mean tone energy, slowly averaged: mark and space, for level and SNR displays.</summary>
    public (double Mark, double Space) TonePower => (_markPower, _spacePower);

    /// <summary>Moves the tones; the filters keep running.</summary>
    public void Tune(double centreHz, double shiftHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(shiftHz);
        CentreHz = centreHz;
        ShiftHz = shiftHz;
        _markStep = Complex.FromPolarCoordinates(1, -2 * Math.PI * (centreHz + (shiftHz / 2)) / _sampleRate);
        _spaceStep = Complex.FromPolarCoordinates(1, -2 * Math.PI * (centreHz - (shiftHz / 2)) / _sampleRate);
    }

    /// <summary>Demodulates interleaved I/Q; appends one soft value per sample to <paramref name="soft"/>.</summary>
    public void Process(ReadOnlySpan<float> iq, List<float> soft)
    {
        for (var i = 0; i + 1 < iq.Length; i += 2)
        {
            var x = new Complex(iq[i], iq[i + 1]);
            var m = x * _markOsc;
            var s = x * _spaceOsc;
            _markOsc *= _markStep;
            _spaceOsc *= _spaceStep;

            _markSum += m - _markHistory[_index];
            _spaceSum += s - _spaceHistory[_index];
            _markHistory[_index] = m;
            _spaceHistory[_index] = s;
            if (++_index == _window)
            {
                _index = 0;
            }

            if ((++_samples & 0xFFF) == 0)
            {
                Renormalise();
            }

            var em = (_markSum.Real * _markSum.Real) + (_markSum.Imaginary * _markSum.Imaginary);
            var es = (_spaceSum.Real * _spaceSum.Real) + (_spaceSum.Imaginary * _spaceSum.Imaginary);
            _markPower += 0.001 * (em - _markPower);
            _spacePower += 0.001 * (es - _spacePower);
            var total = em + es;
            soft.Add(total > 1e-30 ? (float)((em - es) / total) : 0f);
        }
    }

    /// <summary>Keeps the oscillators on the unit circle and the running sums free of rounding drift.</summary>
    private void Renormalise()
    {
        _markOsc /= _markOsc.Magnitude;
        _spaceOsc /= _spaceOsc.Magnitude;
        _markSum = Complex.Zero;
        _spaceSum = Complex.Zero;
        for (var k = 0; k < _window; k++)
        {
            _markSum += _markHistory[k];
            _spaceSum += _spaceHistory[k];
        }
    }
}

/// <summary>One recovered symbol: its soft value (+ mark, − space) and the input sample it was taken at.</summary>
public readonly record struct FskSymbol(float Soft, long Sample)
{
    public bool Mark => Soft > 0;
}

/// <summary>
/// Symbol timing for synchronous FSK (SITOR, DSC): a phase-locked clock on the demodulator's
/// soft output. A sliding matched filter crosses zero half a symbol after a transition and is
/// best at the end of a symbol, so the clock aims zero crossings at half phase and samples at
/// the wrap.
/// </summary>
public sealed class FskSymbolSync
{
    private readonly double _step;
    private readonly double _gain;
    private double _phase;
    private float _previous;
    private long _sample;
    private int _transitions;

    /// <param name="samplesPerSymbol">Input samples per symbol.</param>
    /// <param name="gain">Fraction of each measured timing error corrected (0.02 slow and steady … 0.2 fast).</param>
    public FskSymbolSync(double samplesPerSymbol, double gain = 0.06)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(samplesPerSymbol, 2.0);
        _step = 1 / samplesPerSymbol;
        _gain = gain;
    }

    /// <summary>Total input samples seen.</summary>
    public long Samples => _sample;

    public void Process(IReadOnlyList<float> soft, List<FskSymbol> symbols)
    {
        for (var i = 0; i < soft.Count; i++)
        {
            var v = soft[i];
            var before = _phase;
            _phase += _step;

            // A transition: where between the two samples did the soft value cross zero?
            if ((v > 0) != (_previous > 0) && Math.Abs(v - _previous) > 0.01f)
            {
                var t = _previous / (_previous - v);
                var at = before + (t * _step);
                var error = at - Math.Floor(at) - 0.5;

                // Fast pull-in over the first transitions, then the steady gain.
                var gain = Math.Max(_gain, 0.6 / (1 + (_transitions / 3.0)));
                _transitions++;
                _phase -= gain * error;
            }

            if (_phase >= 1)
            {
                _phase -= Math.Floor(_phase);
                symbols.Add(new FskSymbol(v, _sample));
            }

            _previous = v;
            _sample++;
        }
    }
}

/// <summary>
/// Finds an FSK signal's two tones in an averaged power spectrum: the centre between them, the
/// shift (from candidates, or known), and how far the weaker tone stands above the noise.
/// </summary>
public sealed class FskToneEstimator
{
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly float[] _buffer;
    private readonly double[] _power;
    private readonly double _sampleRate;
    private readonly float[] _pending;
    private int _filled;
    private int _frames;

    /// <param name="sampleRate">Baseband rate.</param>
    /// <param name="resolutionHz">About the bin spacing wanted.</param>
    public FskToneEstimator(double sampleRate, double resolutionHz = 5)
    {
        _sampleRate = sampleRate;
        var size = 64;
        while (sampleRate / size > resolutionHz && size < 65536)
        {
            size <<= 1;
        }

        _fft = new Fft(size);
        _window = Fft.BlackmanHarris(size);
        _buffer = new float[size * 2];
        _pending = new float[size * 2];
        _power = new double[size];
    }

    public double BinHz => _sampleRate / _fft.Size;

    /// <summary>Spectra averaged since the last <see cref="Reset"/>.</summary>
    public int Frames => _frames;

    public void Reset()
    {
        Array.Clear(_power);
        _frames = 0;
        _filled = 0;
    }

    public void Add(ReadOnlySpan<float> iq)
    {
        var size = _fft.Size;
        var i = 0;
        while (i < iq.Length)
        {
            var take = Math.Min((size * 2) - _filled, iq.Length - i);
            iq.Slice(i, take).CopyTo(_pending.AsSpan(_filled));
            _filled += take;
            i += take;
            if (_filled == size * 2)
            {
                for (var k = 0; k < size; k++)
                {
                    _buffer[2 * k] = _pending[2 * k] * _window[k];
                    _buffer[(2 * k) + 1] = _pending[(2 * k) + 1] * _window[k];
                }

                _fft.Forward(_buffer);
                for (var k = 0; k < size; k++)
                {
                    _power[k] += (_buffer[2 * k] * _buffer[2 * k]) + (_buffer[(2 * k) + 1] * _buffer[(2 * k) + 1]);
                }

                _frames++;

                // Half overlap.
                Array.Copy(_pending, size, _pending, 0, size);
                _filled = size;
            }
        }
    }

    /// <summary>
    /// The best tone pair within ±<paramref name="searchHz"/> of 0 Hz. Null without enough data.
    /// </summary>
    /// <param name="shifts">Shifts to try, Hz (one value when the shift is known).</param>
    /// <param name="searchHz">How far from 0 Hz the centre may be.</param>
    public FskTones? Estimate(IReadOnlyList<double> shifts, double searchHz)
    {
        if (_frames < 2)
        {
            return null;
        }

        var size = _fft.Size;
        double Bin(int k) => _power[((k % size) + size) % size];

        double Power(double hz)
        {
            // Between bins, linearly: tones need not fall on a bin.
            var bin = hz / BinHz;
            var k = (int)Math.Floor(bin);
            var f = bin - k;
            return (Bin(k) * (1 - f)) + (Bin(k + 1) * f);
        }

        // Noise: median over the searched span plus the widest shift.
        var span = searchHz + (shifts.Max() / 2) + (2 * BinHz);
        var bins = new List<double>();
        for (var hz = -span; hz <= span; hz += BinHz)
        {
            var k = (int)Math.Round(hz / BinHz);
            bins.Add(_power[((k % size) + size) % size]);
        }

        bins.Sort();
        var noise = Math.Max(bins[bins.Count / 2], 1e-30);

        double? Centroid(double fromHz, double toHz)
        {
            double sum = 0, moment = 0;
            for (var k = (int)Math.Ceiling(fromHz / BinHz); k * BinHz <= toHz; k++)
            {
                var p = Math.Max(0, Bin(k) - noise);
                sum += p;
                moment += p * k * BinHz;
            }

            return sum > 0 ? moment / sum : null;
        }

        // For each shift, the centre where the two tones together are strongest; then the shift
        // whose weaker tone stands highest (a wrong shift puts one "tone" on noise).
        FskTones? best = null;
        foreach (var shift in shifts)
        {
            var bestCentre = 0.0;
            var bestSum = -1.0;
            for (var centre = -searchHz; centre <= searchHz; centre += BinHz / 8)
            {
                var sum = Power(centre + (shift / 2)) + Power(centre - (shift / 2));
                if (sum > bestSum)
                {
                    bestSum = sum;
                    bestCentre = centre;
                }
            }

            // Refine: each tone's own centroid (noise removed), so the result does not lean
            // towards whichever tone is sent more often (CCIR 476 sends four marks to three spaces).
            for (var pass = 0; pass < 3; pass++)
            {
                var upper = Centroid(bestCentre, bestCentre + shift);
                var lower = Centroid(bestCentre - shift, bestCentre);
                if (upper is null || lower is null)
                {
                    break;
                }

                bestCentre = (upper.Value + lower.Value) / 2;
            }

            var weaker = Math.Min(Power(bestCentre + (shift / 2)), Power(bestCentre - (shift / 2)));
            var db = 10 * Math.Log10(Math.Max(weaker, 1e-30) / noise);
            if (best is null || db > best.WeakerToneDb)
            {
                best = new FskTones(bestCentre, shift, db);
            }
        }

        return best;
    }
}

/// <param name="CentreHz">Midpoint between the tones.</param>
/// <param name="ShiftHz">Mark minus space.</param>
/// <param name="WeakerToneDb">The weaker tone over the median noise bin, dB.</param>
public sealed record FskTones(double CentreHz, double ShiftHz, double WeakerToneDb);

/// <summary>Phase-continuous FSK generator, for tests, encoders and sensitivity sweeps.</summary>
public static class FskModulator
{
    /// <summary>
    /// Interleaved I/Q of <paramref name="bits"/> (true = mark, the higher tone) at
    /// <paramref name="baud"/>, unit amplitude, starting at fractional symbol timing.
    /// </summary>
    public static float[] Modulate(IEnumerable<bool> bits, double sampleRate, double baud, double shiftHz, double centreHz = 0)
    {
        var list = bits as IReadOnlyList<bool> ?? bits.ToList();
        var total = (int)Math.Ceiling(list.Count * sampleRate / baud);
        var iq = new float[total * 2];
        double phase = 0;
        for (var n = 0; n < total; n++)
        {
            var symbol = Math.Min(list.Count - 1, (int)(n * baud / sampleRate));
            var hz = centreHz + (list[symbol] ? shiftHz / 2 : -shiftHz / 2);
            iq[2 * n] = (float)Math.Cos(phase);
            iq[(2 * n) + 1] = (float)Math.Sin(phase);
            phase += 2 * Math.PI * hz / sampleRate;
            if (phase > Math.PI)
            {
                phase -= 2 * Math.PI;
            }
        }

        return iq;
    }
}
