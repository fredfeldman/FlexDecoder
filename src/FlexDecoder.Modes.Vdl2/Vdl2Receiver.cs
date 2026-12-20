using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Vdl2;

/// <summary>A burst's octets as received (data then RS parity, unscrambled), before error correction.</summary>
/// <param name="Sample">Input sample (at the channel rate, counted from the first given) where the training sequence starts.</param>
/// <param name="LengthBits">The header's transmission length.</param>
/// <param name="Octets">Data then parity octets, as sent.</param>
/// <param name="SnrDb">Signal-to-noise estimate from the spread of the symbols about their ideal phases.</param>
/// <param name="HeaderCorrected">The header's FEC corrected a bit.</param>
internal sealed record Vdl2Burst(long Sample, int LengthBits, byte[] Octets, double SnrDb, bool HeaderCorrected = false)
{
    public int DataOctets => (LengthBits + 7) / 8;
}

/// <summary>
/// The VDL Mode 2 modem, receive side: D8PSK at 10 500 symbols/s, raised-cosine shaped. The
/// channel is resampled to 105 kHz (10 samples a symbol) and low-passed; bursts are found by
/// correlating the symbol-to-symbol phase steps with the 16-symbol training sequence, then
/// demodulated coherently with a decision-directed phase-locked loop (data-aided over the
/// training sequence) and differentially decoded, which reads about twice as many bursts at
/// low SNR as plain differential detection. Some transmitters' phase wanders faster than the
/// loop can follow, however strong they are, so a burst with a clean training sequence that
/// gives no valid frame that way is read again by differential detection.
/// </summary>
internal sealed class Vdl2Receiver
{
    public const double SymbolRate = 10_500;
    public const int Sps = 10;
    public const double WorkRate = SymbolRate * Sps;

    /// <summary>The training sequence, 16 symbols.</summary>
    public const string TrainingBits = "000010011110000001101110001100011111101111100010";

    /// <summary>Gray map: phase step k·π/4 carries these 3 bits (MSB first).</summary>
    public static readonly int[] Gray = [0, 1, 3, 2, 6, 7, 5, 4];

    /// <summary>Phase steps (multiples of π/4) of the training sequence.</summary>
    public static readonly int[] TrainingSteps = StepsFor(TrainingBits);

    private const int TrainingSymbols = 16;
    private const int HeaderSymbols = 9; // 27 bits ≥ 25
    private const int ChunkSamples = 105;
    private const int PeakWindow = 2 * Sps;

    /// <summary>Share of the past symbols kept in the differential detector's reference (about three symbols).</summary>
    private const double ReferenceMemory = 0.7;

    private static readonly Complex[] TrainingRef = [.. TrainingSteps.Select(k => Complex.FromPolarCoordinates(1, -k * Math.PI / 4))];

    private readonly RationalResampler? _resampler;
    private readonly double _inputRate;
    private readonly double[] _taps;       // reversed, so newest-last history lines up
    private readonly double[] _firRe;
    private readonly double[] _firIm;
    private int _firIndex;

    private Complex[] _y = new Complex[1 << 16];
    private Complex[] _d = new Complex[1 << 16];
    private long _base;            // absolute work-rate index of _y[0]
    private int _count;            // samples held in _y
    private int _dCount;           // differentials held in _d (aligned with _y)
    private long _scan;            // next candidate sync position
    private long? _sync;           // a burst being read
    private readonly List<Reading> _readings = []; // its header as read each way, until tried; none until read

    private double _chunkPower;
    private int _chunkFill;
    private double _floor = double.NaN;

    public Vdl2Receiver(double inputRate)
    {
        _inputRate = inputRate;
        var rate = (int)Math.Round(inputRate);
        if (rate != (int)WorkRate)
        {
            var g = Gcd((int)WorkRate, rate);
            var up = (int)WorkRate / g;
            var down = rate / g;
            if (up > 2000 || down > 2000 || inputRate < 2 * 8_500)
            {
                throw new NotSupportedException($"VDL2 cannot be resampled from {inputRate:0} Hz.");
            }

            _resampler = new RationalResampler(up, down, inputRate, 8_500);
        }

        _taps = [.. FirDesign.LowPass(81, 8_500 / WorkRate).Reverse().Select(t => (double)t)];
        _firRe = new double[_taps.Length * 2];
        _firIm = new double[_taps.Length * 2];
    }

    /// <summary>Lowest training-sequence correlation (0–1) taken as a burst.</summary>
    public double SyncThreshold { get; init; } = 0.55;

    /// <summary>Power over the training sequence needed above the noise floor, as a ratio.</summary>
    public double PowerRatio { get; init; } = 3;

    /// <summary>Lowest SNR (from the symbols' spread over training and header) taken as a burst, dB.</summary>
    public double MinSnrDb { get; init; } = 8;

    /// <summary>
    /// Largest phase error (rms over the training sequence, radians) for a burst to be read
    /// differentially. Real bursts show under about 0.2; noise about 1.8.
    /// </summary>
    public double MaxTrainingError { get; init; } = 0.35;

    /// <summary>A burst is being read.</summary>
    public bool Busy => _sync is not null;

    /// <summary>Training sequences found whose header read.</summary>
    public long BurstsFound { get; private set; }

    /// <summary>Of those, headers read only after the FEC corrected a bit.</summary>
    public long HeadersCorrected { get; private set; }

    /// <summary>Feeds channel I/Q (interleaved) and adds any burst completed that holds a valid frame to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<float> iq, List<Vdl2Burst> output)
    {
        var work = _resampler is null ? iq.ToArray() : _resampler.Process(iq);
        for (var i = 0; i + 1 < work.Length; i += 2)
        {
            Append(Filter(new Complex(work[i], work[i + 1])));
        }

        Run(output);
    }

    /// <summary>The input ended: drops a burst not yet complete and starts afresh.</summary>
    public void Reset()
    {
        _base += _count;
        _count = 0;
        _dCount = 0;
        _scan = _base;
        _sync = null;
        _readings.Clear();
        Array.Clear(_firRe);
        Array.Clear(_firIm);
    }

    private Complex Filter(Complex x)
    {
        var n = _taps.Length;
        _firRe[_firIndex] = _firRe[_firIndex + n] = x.Real;
        _firIm[_firIndex] = _firIm[_firIndex + n] = x.Imaginary;
        _firIndex = (_firIndex + 1) % n;

        // The doubled history from _firIndex runs oldest to newest.
        var re = _firRe.AsSpan(_firIndex, n);
        var im = _firIm.AsSpan(_firIndex, n);
        double accRe = 0, accIm = 0;
        for (var j = 0; j < n; j++)
        {
            accRe += _taps[j] * re[j];
            accIm += _taps[j] * im[j];
        }

        return new Complex(accRe, accIm);
    }

    private void Append(Complex y)
    {
        if (_count == _y.Length)
        {
            Compact();
        }

        _y[_count++] = y;
        if (_count > Sps)
        {
            var d = _y[_count - 1] * Complex.Conjugate(_y[_count - 1 - Sps]);
            var m = d.Magnitude;
            _d[_dCount++] = m > 0 ? new Complex(d.Real / m, d.Imaginary / m) : Complex.Zero;
        }

        _chunkPower += (y.Real * y.Real) + (y.Imaginary * y.Imaginary);
        if (++_chunkFill == ChunkSamples)
        {
            var p = _chunkPower / ChunkSamples;
            _floor = double.IsNaN(_floor) || p < _floor ? p : _floor * 1.0005;
            _chunkPower = 0;
            _chunkFill = 0;
        }
    }

    private void Compact()
    {
        var keep = _sync ?? _scan;
        var drop = (int)Math.Clamp(keep - _base - Sps, 0, _count);
        if (drop < _y.Length / 4)
        {
            Array.Resize(ref _y, _y.Length * 2);
            Array.Resize(ref _d, _d.Length * 2);
            return;
        }

        Array.Copy(_y, drop, _y, 0, _count - drop);
        _count -= drop;
        var dDrop = Math.Min(drop, _dCount);
        Array.Copy(_d, dDrop, _d, 0, _dCount - dDrop);
        _dCount -= dDrop;
        _base += drop;
    }

    private void Run(List<Vdl2Burst> output)
    {
        while (true)
        {
            if (_sync is null && !Search())
            {
                return;
            }

            var sync = _sync!.Value;
            var at = (int)(sync - _base);
            if (_readings.Count == 0)
            {
                if (at + (Sps * (TrainingSymbols + 1 + HeaderSymbols)) >= _count)
                {
                    return;
                }

                ReadHeaders(at);
                if (_readings.Count == 0)
                {
                    _sync = null;
                    _scan = sync + Sps;
                    continue;
                }

                BurstsFound++;
                if (_readings[0].HeaderCorrected)
                {
                    HeadersCorrected++;
                }
            }

            // Shortest first, so a misread length does not hold up the right one.
            var reading = _readings.MinBy(r => r.Symbols)!;
            if (at + (Sps * (TrainingSymbols + 1 + reading.Symbols)) >= _count)
            {
                return;
            }

            _readings.Remove(reading);
            var (bits, snr) = reading.Differential ? DemodulateDifferential(at, reading.Symbols, out _) : Demodulate(at, reading.Symbols);
            Vdl2Coding.Scramble(bits);
            var octets = Vdl2Coding.ToOctets(bits.AsSpan(Vdl2Coding.HeaderBits, 8 * Vdl2Coding.TotalOctets(reading.LengthBits)));
            if (Vdl2DecoderMode.Frames(octets, reading.LengthBits, out _, out _).Count > 0)
            {
                output.Add(new Vdl2Burst((long)Math.Round(sync * _inputRate / WorkRate), reading.LengthBits, octets, snr, reading.HeaderCorrected));
                _readings.Clear();
            }

            if (_readings.Count == 0)
            {
                // Not past the whole burst: if it was not one, a real one may start inside it.
                _scan = sync + (Sps * (TrainingSymbols + 1 + HeaderSymbols));
                _sync = null;
            }
        }
    }

    /// <summary>Reads the header both ways; each reading that makes sense goes into <see cref="_readings"/>.</summary>
    private void ReadHeaders(int at)
    {
        var (coherent, headerSnr) = Demodulate(at, HeaderSymbols);
        if (headerSnr >= MinSnrDb)
        {
            AddReading(coherent, differential: false);
        }

        var (differential, _) = DemodulateDifferential(at, HeaderSymbols, out var trainingError);
        if (trainingError <= MaxTrainingError)
        {
            AddReading(differential, differential: true);
        }
    }

    private void AddReading(byte[] header, bool differential)
    {
        Vdl2Coding.Scramble(header);
        if (Vdl2Coding.ReadHeader(header, out var fixedBit) is { } length)
        {
            var symbols = ((Vdl2Coding.HeaderBits + (8 * Vdl2Coding.TotalOctets(length))) + 2) / 3;
            _readings.Add(new Reading(differential, length, symbols, fixedBit >= 0));
        }
    }

    /// <summary>Looks for a training sequence from <see cref="_scan"/>; true when one is found (<see cref="_sync"/> set).</summary>
    private bool Search()
    {
        var span = Sps * TrainingSymbols;
        _scan = Math.Max(_scan, _base);
        while (true)
        {
            var at = (int)(_scan - _base);
            if (at + span + PeakWindow >= _dCount)
            {
                return false;
            }

            if (Correlation(at) >= SyncThreshold && WindowPower(at) >= PowerRatio * _floor)
            {
                var best = at;
                var bestC = 0.0;
                for (var k = at; k <= at + PeakWindow; k++)
                {
                    var c = Correlation(k);
                    if (c > bestC)
                    {
                        bestC = c;
                        best = k;
                    }
                }

                _sync = _base + best;
                return true;
            }

            _scan++;
        }
    }

    /// <summary>
    /// How well the phase steps from <paramref name="at"/> match the training sequence, 0–1.
    /// _d[m] is the step from _y[m] to _y[m + Sps], so a match puts the reference symbol (the
    /// one before the training sequence) at _y[at].
    /// </summary>
    private double Correlation(int at)
    {
        Complex acc = 0;
        for (var i = 0; i < TrainingSymbols; i++)
        {
            acc += _d[at + (i * Sps)] * TrainingRef[i];
        }

        return acc.Magnitude / TrainingSymbols;
    }

    private double WindowPower(int at)
    {
        var sum = 0.0;
        var n = Sps * (TrainingSymbols + 1);
        for (var i = at; i < at + n; i++)
        {
            sum += _y[i].Real * _y[i].Real + (_y[i].Imaginary * _y[i].Imaginary);
        }

        return sum / n;
    }

    /// <summary>
    /// Coherent demodulation from the reference symbol at <paramref name="at"/>: frequency from
    /// the training steps refined by the 8th power of every step, phase from the training
    /// symbols, then a second-order PLL, data-aided over the training sequence and
    /// decision-directed after it. Returns <paramref name="count"/> data symbols' bits
    /// (differentially decoded, still scrambled) and an SNR estimate over every symbol, dB.
    /// </summary>
    private (byte[] Bits, double SnrDb) Demodulate(int at, int count)
    {
        var total = TrainingSymbols + 1 + count;
        Complex Z(int i) => _y[at + (Sps * i)];

        Complex train = 0;
        for (var i = 1; i <= TrainingSymbols; i++)
        {
            train += Z(i) * Complex.Conjugate(Z(i - 1)) * TrainingRef[i - 1];
        }

        Complex eighth = 0;
        for (var i = 1; i < total; i++)
        {
            var u = Z(i) * Complex.Conjugate(Z(i - 1));
            var m = u.Magnitude;
            if (m > 0)
            {
                u /= m;
                var u2 = u * u;
                var u4 = u2 * u2;
                eighth += u4 * u4;
            }
        }

        var step = Math.PI / 4;
        var wTrain = train.Phase;
        var w8 = eighth.Phase / 8;
        var w = w8 + (Math.Round((wTrain - w8) / step) * step);

        var phases = new int[TrainingSymbols + 1];
        for (var i = 1; i <= TrainingSymbols; i++)
        {
            phases[i] = (phases[i - 1] + TrainingSteps[i - 1]) & 7;
        }

        Complex start = 0;
        for (var i = 0; i <= TrainingSymbols; i++)
        {
            start += Z(i) * Complex.FromPolarCoordinates(1, -((phases[i] * step) + (w * i)));
        }

        var theta = start.Phase;
        var freq = w;
        const double a1 = 0.08;
        const double a2 = 0.002;
        var bits = new byte[3 * count];
        var prev = 0;
        double amplitude = 0, errorPower = 0;
        var rotated = new Complex[total];
        var decided = new int[total];
        for (var i = 0; i < total; i++)
        {
            var z = Z(i) * Complex.FromPolarCoordinates(1, -theta);
            var q = i <= TrainingSymbols ? phases[i] : ((int)Math.Round(z.Phase / step) % 8 + 8) % 8;
            var e = (z * Complex.FromPolarCoordinates(1, -q * step)).Phase;
            theta += freq + (a1 * e);
            freq += a2 * e;
            if (i > TrainingSymbols)
            {
                var k = i - TrainingSymbols - 1;
                var g = Gray[(q - prev + 8) & 7];
                bits[3 * k] = (byte)((g >> 2) & 1);
                bits[(3 * k) + 1] = (byte)((g >> 1) & 1);
                bits[(3 * k) + 2] = (byte)(g & 1);
            }

            rotated[i] = z;
            decided[i] = q;
            amplitude += z.Magnitude;

            prev = q;
        }

        amplitude /= total;
        if (amplitude > 0)
        {
            for (var k = 0; k < total; k++)
            {
                var err = (rotated[k] / amplitude) - Complex.FromPolarCoordinates(1, decided[k] * step);
                errorPower += (err.Real * err.Real) + (err.Imaginary * err.Imaginary);
            }
        }

        var snr = errorPower > 0 ? -10 * Math.Log10(errorPower / total) : 99;
        return (bits, snr);
    }

    /// <summary>
    /// Decision-feedback differential detection from the reference symbol at <paramref name="at"/>:
    /// each symbol is compared with the last few, turned by their decided steps and averaged.
    /// Needs a stronger signal than <see cref="Demodulate"/> but holds through phase wander.
    /// <paramref name="trainingError"/> is the rms phase error over the training sequence, radians.
    /// </summary>
    private (byte[] Bits, double SnrDb) DemodulateDifferential(int at, int count, out double trainingError)
    {
        const double step = Math.PI / 4;
        const double gain = 0.03;
        Complex Z(int i) => _y[at + (Sps * i)];

        Complex train = 0;
        for (var i = 1; i <= TrainingSymbols; i++)
        {
            train += Z(i) * Complex.Conjugate(Z(i - 1)) * TrainingRef[i - 1];
        }

        var w = train.Phase;
        var reference = Z(0);
        var bits = new byte[3 * count];
        double error = 0;
        trainingError = 0;
        for (var i = 1; i <= TrainingSymbols + count; i++)
        {
            var z = Z(i);
            var turned = (z * Complex.Conjugate(reference)).Phase - w;
            var q = i <= TrainingSymbols ? TrainingSteps[i - 1] : (int)Math.Round(turned / step) & 7;
            var e = Math.IEEERemainder(turned - (q * step), 2 * Math.PI);
            error += e * e;
            w += gain * e;
            reference = z + (ReferenceMemory * reference * Complex.FromPolarCoordinates(1, w + (q * step)));
            if (i == TrainingSymbols)
            {
                trainingError = Math.Sqrt(error / TrainingSymbols);
            }
            else if (i > TrainingSymbols)
            {
                var k = 3 * (i - TrainingSymbols - 1);
                var g = Gray[q];
                bits[k] = (byte)((g >> 2) & 1);
                bits[k + 1] = (byte)((g >> 1) & 1);
                bits[k + 2] = (byte)(g & 1);
            }
        }

        // The phase error holds the symbol's noise and the averaged reference's.
        const double noise = 1 + ((1 - ReferenceMemory) / (1 + ReferenceMemory));
        var variance = error / (TrainingSymbols + count);
        return (bits, variance > 0 ? -10 * Math.Log10(2 * variance / noise) : 99);
    }

    /// <summary>One way of reading the burst at <see cref="_sync"/>, its header read.</summary>
    private sealed record Reading(bool Differential, int LengthBits, int Symbols, bool HeaderCorrected);

    /// <summary>Phase steps (multiples of π/4) that carry <paramref name="bits"/> (3 per symbol, MSB first).</summary>
    public static int[] StepsFor(string bits)
    {
        var steps = new int[bits.Length / 3];
        for (var i = 0; i < steps.Length; i++)
        {
            var v = Convert.ToInt32(bits.Substring(3 * i, 3), 2);
            steps[i] = Array.IndexOf(Gray, v);
        }

        return steps;
    }

    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
}
