using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Psk;

/// <summary>A character and when its last bit arrived (sample index at the demodulator's input).</summary>
/// <param name="OffsetHz">The demodulator's frequency when the character was decoded.</param>
/// <param name="SnrDb">Its signal-to-noise then.</param>
public readonly record struct PskCharacter(char Value, long Sample, double OffsetHz = 0, double SnrDb = 0);

/// <summary>
/// Demodulates one BPSK signal near 0 Hz at one symbol rate: a low-pass filter about one symbol
/// rate wide, symbol timing from the envelope (a PSK31 signal is strongest mid-symbol and dips
/// to zero where the phase reverses), differential detection (no reversal = 1, reversal = 0),
/// frequency tracking from the squared symbol-to-symbol phase step, and Varicode. In QPSK mode
/// the steps are tracked on their fourth power (which removes the ±90° steps as well) and go
/// through a Viterbi decoder of the QPSK31 code, run for both sidebands; the one the code
/// explains better gives the text.
/// </summary>
public sealed class PskDemodulator
{
    private const int TimingBins = 16;

    /// <summary>Quality above which bits are believed: the mean of cos 2Δφ over the recent symbols.</summary>
    public const double LockQuality = 0.45;

    /// <summary>
    /// The same for QPSK's mean of cos 4Δφ: e^(−8/SNR) is 0.25 at the SNR where e^(−2/SNR) is
    /// about 0.7, so it locks at a similar signal-to-noise as BPSK.
    /// </summary>
    public const double QpskLockQuality = 0.12;

    private readonly double _rate;
    private readonly double _sps;
    private readonly float[] _taps;
    private readonly Complex[] _history;
    private readonly double[] _envelope = new double[TimingBins];
    private readonly VaricodeDecoder _varicode = new();
    private readonly QpskViterbi[]? _viterbi;
    private readonly VaricodeDecoder[] _qpskVaricode = [new(), new()];

    /// <summary>Lock and input sample of the recent symbols, for the bits the Viterbi decoder gives out later.</summary>
    private readonly (bool Locked, long Sample)[] _recent = new (bool, long)[64];

    /// <summary>Whether it was locked onto a PSK signal, by symbol, for the last 512 symbols.</summary>
    private readonly (bool Modulated, long Sample)[] _lockHistory = new (bool, long)[512];
    private int _at;
    private double _symbolPhase;
    private Complex _previous;
    private double _rotation;
    private double _peakLevel;
    private long _samples;

    /// <summary>Input samples so far.</summary>
    public long Samples => _samples;

    /// <param name="sampleRate">Rate of the complex samples it is given, at least 8 × <paramref name="baud"/>.</param>
    /// <param name="qpsk">Demodulate QPSK31 (the convolutionally coded mode) rather than BPSK.</param>
    public PskDemodulator(double sampleRate, double baud, bool qpsk = false)
    {
        IsQpsk = qpsk;
        _viterbi = qpsk ? [new(false), new(true)] : null;
        _rate = sampleRate;
        Baud = baud;
        _sps = sampleRate / baud;
        _taps = FirDesign.LowPass(((int)(2 * _sps) | 1) + 2, Math.Min(0.45, 0.9 * baud / sampleRate));
        _history = new Complex[_taps.Length];
    }

    public double Baud { get; }

    public bool IsQpsk { get; }

    /// <summary>QPSK: the signal is mirrored (sent on the other sideband).</summary>
    public bool Inverted => _viterbi is { } v && v[1].Fit > v[0].Fit;

    /// <summary>Frequency correction found so far, Hz (the signal is this far above 0 Hz).</summary>
    public double OffsetHz { get; private set; }

    /// <summary>How clean the phase steps are, −1…1 (1: exact 0° or 180° steps, or 90° ones for QPSK; noise ≈ 0).</summary>
    public double Quality { get; private set; }

    /// <summary>Signal-to-noise estimate in the symbol-rate bandwidth, dB, from the spread of the phase steps.</summary>
    /// <remarks>
    /// Each phase step carries the noise of two samples, so with phase noise of variance 1/SNR
    /// per step, E[cos 2Δφ] = e^(−2/SNR).
    /// </remarks>
    /// <remarks>QPSK: E[cos 4Δφ] = e^(−8/SNR).</remarks>
    public double SnrDb => Quality >= 0.9999 ? 40 : Math.Clamp(10 * Math.Log10(Math.Max(1e-3, (IsQpsk ? -8 : -2) / Math.Log(Math.Max(1e-6, Quality)))), -10, 40);

    /// <remarks>
    /// QPSK also needs the code to explain the steps (a Viterbi fit about 0.4 on noise, 0.75 and
    /// up on a signal) on one sideband better than the other: BPSK's 0° and 180° steps fit both alike.
    /// </remarks>
    public bool Locked => _viterbi is { } v
        ? Decodable && Math.Abs(v[0].Fit - v[1].Fit) >= MinSidebandGap && _slow4 - _slow2 >= 0.1 && _slowTiming >= MinQpskTiming
        : Quality >= LockQuality;

    private double _slow2;
    private double _slow4;
    private double _slowTiming;

    /// <summary>QPSK: clean steps the code explains, so the decoded bits are worth keeping.</summary>
    private bool Decodable => Quality >= QpskLockQuality && Math.Max(_viterbi![0].Fit, _viterbi[1].Fit) >= 0.5;

    /// <summary>
    /// QPSK: how much better one sideband's fit must be. Idle (all 180° steps) fits both alike, so
    /// it is judged when the text comes out, 25 symbols after the steps that made it; so is
    /// whether cos 4Δφ is clearly above cos 2Δφ, which only QPSK text makes so.
    /// </summary>
    private const double MinSidebandGap = 0.05;

    /// <summary>
    /// QPSK: the envelope must dip at the symbol rate (its slow mean about 0.09 on QPSK, clean or weak). FSK
    /// with tones a quarter of the symbol rate apart, as Olivia's are, steps by multiples of 90°
    /// too, but its envelope is flat (0.01 to 0.03); seen on the air at 40 m.
    /// </summary>
    private const double MinQpskTiming = 0.05;

    /// <summary>
    /// How strongly the envelope dips once per symbol, 0…1. High only at the signal's own speed:
    /// a slower demodulator sees two dips per symbol and a faster one sees dips at random places.
    /// </summary>
    public double TimingStrength { get; private set; }

    /// <summary>
    /// Fraction of recent symbols that reversed the phase. Text has at least the two reversals of
    /// each character's "00" (about 15 % or more), idle is all reversals, a plain carrier none.
    /// </summary>
    public double Reversals { get; private set; }

    /// <summary>Locked onto something that reverses phase: a PSK signal, not a plain carrier.</summary>
    public bool Modulated => Locked && Reversals >= 0.08;

    /// <summary>Mean amplitude at the symbol centres (filtered, recent symbols).</summary>
    public double Level { get; private set; }

    /// <summary>Symbols since the start.</summary>
    public long Symbols { get; private set; }

    /// <summary>Processes samples; characters decoded while locked are added to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<Complex> input, List<PskCharacter>? output)
    {
        foreach (var x in input)
        {
            _samples++;

            // Remove the frequency offset found so far.
            _rotation -= 2 * Math.PI * OffsetHz / _rate;
            if (_rotation < -Math.PI)
            {
                _rotation += 2 * Math.PI;
            }

            _history[_at] = x * Complex.FromPolarCoordinates(1, _rotation);
            _at = (_at + 1) % _history.Length;
            var y = Filter();

            // Envelope by position within the symbol; the strongest position is where to sample.
            var before = _symbolPhase;
            _symbolPhase += 1 / _sps;
            var bin = (int)(_symbolPhase * TimingBins) % TimingBins;
            _envelope[bin] += 0.02 * (y.Magnitude - _envelope[bin]);
            if (before < 0.5 && _symbolPhase >= 0.5)
            {
                Symbol(y, output);
            }

            if (_symbolPhase >= 1)
            {
                // Between symbols: nudge the timing so the envelope peak falls mid-symbol.
                _symbolPhase -= 1 + TimingError();
            }
        }
    }

    public void Reset()
    {
        Array.Clear(_history);
        Array.Clear(_envelope);
        _varicode.Reset();
        foreach (var v in _viterbi ?? [])
        {
            v.Reset();
        }

        foreach (var v in _qpskVaricode)
        {
            v.Reset();
        }

        Array.Clear(_recent);
        _slow2 = 0;
        _slow4 = 0;
        _slowTiming = 0;
        Array.Clear(_lockHistory);
        _previous = Complex.Zero;
        Quality = 0;
        TimingStrength = 0;
        Reversals = 0;
        Level = 0;
        _peakLevel = 0;
        OffsetHz = 0;
        Symbols = 0;
    }

    /// <summary>Whether it was locked onto a PSK signal at an input sample (false if too long ago to tell).</summary>
    public bool WasModulated(long sample)
    {
        for (var k = 0; k < _lockHistory.Length && k < Symbols; k++)
        {
            var (modulated, at) = _lockHistory[(Symbols - k) % _lockHistory.Length];
            if (at <= sample)
            {
                return modulated;
            }
        }

        return false;
    }

    /// <summary>Starts from a frequency known from elsewhere (the squared-signal line).</summary>
    public void SetOffset(double hz) => OffsetHz = hz;

    /// <summary>
    /// Where the envelope peak lies relative to mid-symbol, as a fraction of a symbol, scaled by
    /// how pronounced it is: an unmodulated carrier has a flat envelope and says nothing.
    /// </summary>
    private double TimingError()
    {
        double re = 0, im = 0, sum = 0;
        for (var b = 0; b < TimingBins; b++)
        {
            var angle = 2 * Math.PI * (b + 0.5) / TimingBins;
            re += _envelope[b] * Math.Cos(angle);
            im += _envelope[b] * Math.Sin(angle);
            sum += _envelope[b];
        }

        if (sum <= 0)
        {
            return 0;
        }

        var peak = Math.Atan2(im, re) / (2 * Math.PI);
        var error = peak - 0.5;
        error -= Math.Round(error);
        TimingStrength = Math.Sqrt((re * re) + (im * im)) / sum;
        var strength = Math.Min(1, 4 * TimingStrength);
        return 0.1 * strength * error;
    }

    private Complex Filter()
    {
        double re = 0, im = 0;
        var n = _history.Length;
        for (var k = 0; k < n; k++)
        {
            var h = _history[(_at + k) % n];
            re += _taps[k] * h.Real;
            im += _taps[k] * h.Imaginary;
        }

        return new Complex(re, im);
    }

    private void Symbol(Complex y, List<PskCharacter>? output)
    {
        Symbols++;
        Level += 0.05 * (y.Magnitude - Level);
        if (_previous == Complex.Zero || y == Complex.Zero)
        {
            _previous = y;
            return;
        }

        var d = y * Complex.Conjugate(_previous);
        _previous = y;

        // Squaring removes the 180° steps (the fourth power the ±90° ones too): what is left is
        // the drift over one symbol.
        var power = IsQpsk ? 4 : 2;
        var dp = IsQpsk ? d * d * d * d : d * d;
        var drift = Math.Atan2(dp.Imaginary, dp.Real) / power;
        Quality += 0.05 * (Math.Cos(power * drift) - Quality);
        if (IsQpsk)
        {
            // Slow means of cos 2Δφ and cos 4Δφ: the first is never below the second on BPSK (or
            // QPSK idle), while on QPSK text, half its steps ±90°, it is near 0.
            var square = d * d;
            _slow2 += 0.02 * (Math.Cos(Math.Atan2(square.Imaginary, square.Real)) - _slow2);
            _slow4 += 0.02 * (Math.Cos(4 * drift) - _slow4);
            _slowTiming += 0.02 * (TimingStrength - _slowTiming);
        }

        // Hold the frequency while the signal has faded or gone, rather than chase the noise.
        _peakLevel = Math.Max(Level, _peakLevel * 0.999);
        if (Level > 0.3 * _peakLevel)
        {
            var gain = Locked ? 0.03 : 0.08;
            OffsetHz = Math.Clamp(OffsetHz + (gain * drift * Baud / (2 * Math.PI)), -Baud, Baud);
        }

        Reversals += 0.05 * ((d.Real < 0 ? 1 : 0) - Reversals);
        _recent[Symbols % _recent.Length] = (_viterbi is null ? Locked : Decodable, _samples);
        _lockHistory[Symbols % _lockHistory.Length] = (Modulated, _samples);
        if (_viterbi is not null)
        {
            DecodeQpsk(d, output);
            return;
        }

        if (!Locked)
        {
            _varicode.Reset();
            return;
        }

        if (_varicode.Add(d.Real > 0) is { } c)
        {
            output?.Add(new PskCharacter(c, _samples, OffsetHz, SnrDb));
        }
    }

    /// <summary>QPSK: both sidebands' Viterbi decoders; a bit comes out of each for the symbol 25 back.</summary>
    private void DecodeQpsk(Complex step, List<PskCharacter>? output)
    {
        var use = Inverted ? 1 : 0;
        for (var k = 0; k < 2; k++)
        {
            if (_viterbi![k].Add(step) is not { } bit)
            {
                continue;
            }

            var (wasLocked, sample) = _recent[(Symbols - Modes.Psk.Qpsk.DecisionDelay) % _recent.Length];
            if (!wasLocked)
            {
                _qpskVaricode[k].Reset();
            }
            else if (_qpskVaricode[k].Add(bit) is { } c && k == use && Locked)
            {
                output?.Add(new PskCharacter(c, sample, OffsetHz, SnrDb));
            }
        }
    }
}
