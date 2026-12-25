using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Beacon406;

/// <summary>One beacon transmission received.</summary>
/// <param name="StartSample">Sample at which its carrier came on, counted from the start of the stream.</param>
/// <param name="OffsetHz">Its carrier's distance from the centre of the channel.</param>
/// <param name="Bits">The message, corrected.</param>
/// <param name="CorrectedBits">Bits the codes corrected.</param>
/// <param name="SecondFieldValid">The second code of a long message checked (always true for a short one).</param>
/// <param name="CarrierToNoiseDb">Carrier to noise density, dB·Hz.</param>
public sealed record BeaconBurst(long StartSample, double OffsetHz, BeaconBits Bits, int CorrectedBits, bool SecondFieldValid, double CarrierToNoiseDb)
{
    /// <summary>Signal to noise in 3 kHz, about the room one beacon takes, dB.</summary>
    public double SnrDb => CarrierToNoiseDb - (10 * Math.Log10(3000));
}

/// <summary>
/// Finds and reads first-generation beacons anywhere in a channel tens of kHz wide. Beacons send
/// half a second every 50 s, on any of several frequencies and up to 5 kHz off them.
/// <list type="number">
/// <item>Every burst begins with 160 ms of plain carrier: a line that rises out of the noise in a
/// running spectrum, averaged over 130 ms, marks a possible burst.</item>
/// <item>Half a second later, when the burst is complete, the end of that carrier and the 24
/// known synchronisation bits are looked for together, in phase, over time and frequency.</item>
/// <item>The bits are read against the carrier's phase, which is followed from bit to bit, at each
/// bit rate within the ±1 % allowed; the rate that fits best is used.</item>
/// <item>The BCH codes correct errors, trying the least certain bits both ways.</item>
/// <item>A message is believed only if the burst was one: no carrier before, a steady one for
/// 160 ms, and nothing after the last bit. A false distress alert is worse than a missed burst,
/// which the beacon repeats.</item>
/// </list>
/// </summary>
public sealed class BeaconReceiver
{
    /// <summary>Spectra averaged when looking for a carrier, half overlapping: about 130 ms.</summary>
    private const int Averaged = 5;

    /// <summary>Spectra remembered, to tell a carrier that has just come on from one that is always there.</summary>
    private const int Remembered = 48;

    /// <summary>A carrier is noticed at this many times the noise in its bin.</summary>
    private const double DetectRatio = 5.5;

    /// <summary>…and this many times what was there before.</summary>
    private const double RiseRatio = 3;

    /// <summary>Lines closer together than this are taken as one burst (its modulation has lines at ±400 Hz and multiples).</summary>
    private const double SeparationHz = 1300;

    /// <summary>A line may settle this many bins from where it was first noticed (switching on spreads it).</summary>
    private const int TrackBins = 5;

    private const int MaxCandidates = 12;

    /// <summary>How well the carrier and synchronisation must match: the share of the power there that they explain.</summary>
    private const double MinMatch = 0.12;

    private const double WorkingRate = 4800;

    /// <summary>Seconds of samples kept.</summary>
    private const double KeptSeconds = 1.7;

    private readonly double _rate;
    private readonly double _halfWidth;
    private readonly float[] _ring;
    private readonly int _ringPairs;
    private long _samples;

    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly double _windowPower;
    private readonly float[] _spectrum;
    private readonly double _binHz;
    private readonly int _bins;
    private readonly float[][] _history;
    private readonly double[] _average;
    private readonly double[] _sorted;
    private long _frames;
    private double _noise;
    private readonly double[] _noises = new double[Remembered];

    private readonly List<Candidate> _candidates = [];
    private readonly List<(long Start, double Offset, string Hex)> _recent = [];

    private readonly int _decimation;
    private readonly float[] _taps;

    public BeaconReceiver(double sampleRate, double halfWidthHz)
    {
        if (sampleRate < 2 * WorkingRate)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Beacons need at least 9.6 kHz.");
        }

        _rate = sampleRate;
        _halfWidth = Math.Min(halfWidthHz, 0.45 * sampleRate);
        _ringPairs = (int)(KeptSeconds * sampleRate);
        _ring = new float[2 * _ringPairs];

        // A spectrum about 43 ms long, a quarter of the carrier.
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)(0.030 * sampleRate));
        _fft = new Fft(size);
        _spectrum = new float[2 * size];
        _window = new float[size];
        for (var i = 0; i < size; i++)
        {
            _window[i] = (float)(0.5 - (0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / size)));
            _windowPower += _window[i] * _window[i];
        }

        _binHz = sampleRate / size;
        _bins = (2 * (int)(_halfWidth / _binHz)) + 1;
        _history = [.. Enumerable.Range(0, Remembered).Select(_ => new float[_bins])];
        _average = new double[_bins];
        _sorted = new double[_bins];

        _decimation = (int)(sampleRate / WorkingRate);
        _taps = FirDesign.LowPass(FirDesign.TapsForTransition(1200 / sampleRate) | 1, 1800 / sampleRate);
    }

    /// <summary>Samples processed so far.</summary>
    public long Samples => _samples;

    /// <summary>Transmissions whose synchronisation was found, whether or not they could be read.</summary>
    public long Found { get; private set; }

    /// <summary>A carrier that may be a beacon is on.</summary>
    public bool Busy => _candidates.Count > 0;

    private int HopPairs => _fft.Size / 2;

    /// <summary>Seconds after a carrier is noticed before its message is sure to be complete.</summary>
    private const double CompleteSeconds = 0.160 + (144 / (400 * 0.99)) + 0.03;

    public void Process(ReadOnlySpan<float> iq, List<BeaconBurst> bursts)
    {
        var pairs = iq.Length / 2;
        for (var done = 0; done < pairs;)
        {
            // Up to the next spectrum.
            var n = (int)Math.Min(pairs - done, HopPairs - (_samples % HopPairs));
            var at = (int)(_samples % _ringPairs);
            n = Math.Min(n, _ringPairs - at);
            iq.Slice(2 * done, 2 * n).CopyTo(_ring.AsSpan(2 * at));
            done += n;
            _samples += n;
            if (_samples % HopPairs == 0 && _samples >= _fft.Size)
            {
                Look();
                Read(bursts, false);
            }
        }
    }

    /// <summary>The input has ended: reads what is complete, or nearly, and starts afresh.</summary>
    public void Flush(List<BeaconBurst> bursts)
    {
        Read(bursts, true);
        _candidates.Clear();
        _recent.Clear();
        _frames = 0;
        Array.Clear(_ring);
        foreach (var h in _history)
        {
            Array.Clear(h);
        }
    }

    // ---- Finding carriers ---------------------------------------------------------------------

    private void Look()
    {
        var size = _fft.Size;
        var at = (int)(((_samples - size) % _ringPairs + _ringPairs) % _ringPairs);
        for (var i = 0; i < size; i++)
        {
            _spectrum[2 * i] = _ring[2 * at] * _window[i];
            _spectrum[(2 * i) + 1] = _ring[(2 * at) + 1] * _window[i];
            at = at + 1 == _ringPairs ? 0 : at + 1;
        }

        _fft.Forward(_spectrum);
        var now = _history[_frames % Remembered];
        for (var b = 0; b < _bins; b++)
        {
            var k = (b - (_bins / 2) + size) % size;
            now[b] = (_spectrum[2 * k] * _spectrum[2 * k]) + (_spectrum[(2 * k) + 1] * _spectrum[(2 * k) + 1]);
        }

        _frames++;
        if (_frames < Averaged)
        {
            return;
        }

        Array.Clear(_average);
        for (var f = 0; f < Averaged; f++)
        {
            var h = _history[(_frames - 1 - f) % Remembered];
            for (var b = 0; b < _bins; b++)
            {
                _average[b] += h[b] / Averaged;
            }
        }

        // The noise is what the quieter half of the channel holds; its median is a little under its mean.
        _average.CopyTo(_sorted, 0);
        Array.Sort(_sorted);
        _noise = Math.Max(_sorted[_bins * 2 / 5], 1e-30);
        _noises[_frames % Remembered] = _noise;

        foreach (var c in _candidates)
        {
            // The carrier fills the average some frames after it is noticed: keep its best sight.
            if (_frames - c.FirstFrame <= 8)
            {
                for (var b = Math.Max(0, c.FirstBin - TrackBins); b <= Math.Min(_bins - 1, c.FirstBin + TrackBins); b++)
                {
                    if (_average[b] > c.Power)
                    {
                        c.Power = _average[b];
                        c.OffsetHz = OffsetOf(b);
                    }
                }
            }
        }

        var reach = (int)Math.Ceiling(SeparationHz / _binHz);
        for (var b = 1; b < _bins - 1; b++)
        {
            var p = _average[b];
            if (p < DetectRatio * _noise || p < _average[b - 1] || p < _average[b + 1] || !IsHighest(b, 6) || p < RiseRatio * Before(b))
            {
                continue;
            }

            // Lines of a burst already noticed, unless this one is stronger: then both are tried, the stronger first.
            var offset = OffsetOf(b);
            if (_candidates.Any(c => Math.Abs(c.FirstBin - b) <= TrackBins)
                || _candidates.Any(c => Math.Abs(c.OffsetHz - offset) < reach * _binHz && c.Power > p))
            {
                continue;
            }

            _candidates.Add(new Candidate(_samples, _frames, b) { OffsetHz = offset, Power = p, Noise = NoiseBefore() });
        }

        if (_candidates.Count > MaxCandidates)
        {
            _candidates.Sort((x, y) => y.Power.CompareTo(x.Power));
            _candidates.RemoveRange(MaxCandidates, _candidates.Count - MaxCandidates);
        }
    }

    /// <summary>The noise before a strong burst spread over the channel as it switched on.</summary>
    private double NoiseBefore() => _frames >= 2 * Averaged + 2 ? _noises[(_frames - Averaged - 2) % Remembered] : _noise;

    private bool IsHighest(int bin, int reach)
    {
        for (var b = Math.Max(0, bin - reach); b <= Math.Min(_bins - 1, bin + reach); b++)
        {
            if (_average[b] > _average[bin])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Mean power of a bin before anything averaged now: from a quarter of a second to a second ago.</summary>
    private double Before(int bin)
    {
        double sum = 0;
        var n = 0;
        for (var f = Averaged + 4; f < Remembered && f < _frames; f++)
        {
            sum += _history[(_frames - 1 - f) % Remembered][bin];
            n++;
        }

        return n == 0 ? 0 : sum / n;
    }

    /// <summary>A line's frequency between bins, from its neighbours (parabola through the logarithms).</summary>
    private double OffsetOf(int bin)
    {
        double shift = 0;
        if (bin > 0 && bin < _bins - 1)
        {
            var a = Math.Log(_average[bin - 1] + 1e-30);
            var b = Math.Log(_average[bin] + 1e-30);
            var c = Math.Log(_average[bin + 1] + 1e-30);
            var d = a - (2 * b) + c;
            shift = d < 0 ? Math.Clamp(0.5 * (a - c) / d, -0.5, 0.5) : 0;
        }

        return (bin - (_bins / 2) + shift) * _binHz;
    }

    // ---- Reading a burst ----------------------------------------------------------------------

    private void Read(List<BeaconBurst> bursts, bool all)
    {
        var due = _candidates.Where(c => all || _samples - c.Noticed >= CompleteSeconds * _rate).OrderByDescending(c => c.Power).ToList();
        foreach (var c in due)
        {
            if (!_candidates.Remove(c))
            {
                continue;
            }

            if (Demodulate(c) is not { } burst)
            {
                continue;
            }

            // The other lines of the same burst need not be tried.
            _candidates.RemoveAll(o => Math.Abs(o.OffsetHz - burst.OffsetHz) < SeparationHz
                && Math.Abs(o.Noticed - c.Noticed) < 0.5 * _rate);
            _recent.RemoveAll(r => burst.StartSample - r.Start > 2 * _rate);
            var hex = burst.Bits.ToHex();
            if (!_recent.Any(r => r.Hex == hex && Math.Abs(r.Start - burst.StartSample) < 0.3 * _rate))
            {
                _recent.Add((burst.StartSample, burst.OffsetHz, hex));
                bursts.Add(burst);
            }
        }
    }

    private BeaconBurst? Demodulate(Candidate c)
    {
        // From before the carrier can have begun to the last sample.
        var from = Math.Max(Math.Max(0, _samples - _ringPairs + _taps.Length), c.Noticed - (long)((0.16 + (2.5 * HopPairs / _rate)) * _rate));
        var x = Isolate(from, c.OffsetHz);
        var fs = _rate / _decimation;
        if (Synchronise(x, fs, c.OffsetHz) is not { } sync)
        {
            return null;
        }

        // The bit rate that fits best, then the message at it.
        Reading? best = null;
        for (var step = -10; step <= 10; step++)
        {
            var reading = ReadBits(sync, fs, BeaconEncoder.BitRate * (1 + (step * 0.001)), BeaconBits.ShortLength);
            if (reading is not null && (best is null || reading.Quality > best.Quality))
            {
                best = reading;
            }
        }

        if (best is null)
        {
            return null;
        }

        Found++;
        var full = ReadBits(sync, fs, best.BitRate, BeaconBits.LongLength);
        var noisePerHz = c.Noise / (_windowPower * _rate);
        var amplitude = best.Amplitude;
        var start = from + (long)((sync.Start / fs - BeaconEncoder.CarrierSeconds) * _rate);
        return Decode(best, full, sync, fs, Math.Max(0, start), 10 * Math.Log10(Math.Max(1e-9, amplitude * amplitude / noisePerHz)));
    }

    /// <summary>The samples from <paramref name="from"/> on, shifted so the carrier is near 0 Hz, filtered and decimated.</summary>
    private Complex[] Isolate(long from, double offsetHz)
    {
        var half = _taps.Length / 2;
        var pairs = (int)(_samples - from);
        var count = pairs / _decimation;
        var shifted = new float[2 * (pairs + _taps.Length)];
        var step = -2 * Math.PI * offsetHz / _rate;
        var w = Complex.FromPolarCoordinates(1, step);
        var o = Complex.One;
        for (var i = 0; i < pairs; i++)
        {
            var at = (int)((from + i) % _ringPairs);
            double re = _ring[2 * at], im = _ring[(2 * at) + 1];
            shifted[2 * (i + half)] = (float)((re * o.Real) - (im * o.Imaginary));
            shifted[(2 * (i + half)) + 1] = (float)((re * o.Imaginary) + (im * o.Real));
            o *= w;
            if ((i & 1023) == 1023)
            {
                o /= o.Magnitude;
            }
        }

        var x = new Complex[count];
        for (var i = 0; i < count; i++)
        {
            float re = 0, im = 0;
            var p = 2 * i * _decimation;
            foreach (var t in _taps)
            {
                re += t * shifted[p];
                im += t * shifted[p + 1];
                p += 2;
            }

            x[i] = new Complex(re, im);
        }

        return x;
    }

    /// <summary>
    /// Looks for the last 60 ms of carrier and the 24 synchronisation bits in one piece, in phase,
    /// at every start and a few frequencies, for a normal and a self-test burst.
    /// </summary>
    private static Sync? Synchronise(Complex[] x, double fs, double offsetHz)
    {
        const double LeadSeconds = 0.060;
        const int Halves = 2 * BeaconBits.SyncLength;
        var halfBit = fs / BeaconEncoder.BitRate / 2;
        var lead = (int)(LeadSeconds * fs);
        var span = (int)Math.Ceiling(Halves * halfBit);
        var last = x.Length - span - (int)(1.98 * halfBit * (BeaconBits.ShortLength - BeaconBits.SyncLength));
        var up = Complex.FromPolarCoordinates(1, -BeaconEncoder.PhaseRadians);
        var down = Complex.Conjugate(up);
        bool[][] patterns = [BeaconBits.Sync(false), BeaconBits.Sync(true)];
        var energy = new double[x.Length + 1];
        for (var i = 0; i < x.Length; i++)
        {
            var m = x[i].Magnitude;
            energy[i + 1] = energy[i] + (m * m);
        }

        Sync? best = null;
        var halves = new Complex[Halves];
        for (var hz = -12.0; hz <= 12; hz += 2)
        {
            var sums = Sums(x, fs, hz);
            for (var s = lead; s <= last; s++)
            {
                var plain = sums[s] - sums[s - lead];
                for (var h = 0; h < Halves; h++)
                {
                    halves[h] = sums[s + (int)Math.Round((h + 1) * halfBit)] - sums[s + (int)Math.Round(h * halfBit)];
                }

                // The first 15 bits, all ones, are common to both.
                var common = plain;
                for (var h = 0; h < 30; h += 2)
                {
                    common += (halves[h] * up) + (halves[h + 1] * down);
                }

                foreach (var pattern in patterns)
                {
                    var sum = common;
                    for (var b = 15; b < BeaconBits.SyncLength; b++)
                    {
                        sum += pattern[b]
                            ? (halves[2 * b] * up) + (halves[(2 * b) + 1] * down)
                            : (halves[2 * b] * down) + (halves[(2 * b) + 1] * up);
                    }

                    var power = energy[s + span] - energy[s - lead];
                    var match = ((sum.Real * sum.Real) + (sum.Imaginary * sum.Imaginary)) / (Math.Max(power, 1e-30) * (lead + span));
                    if (match > (best?.Match ?? MinMatch))
                    {
                        best = new Sync(s, hz, sum.Phase, match, pattern[16], [], offsetHz + hz);
                    }
                }
            }
        }

        return best is null ? null : best with { Sums = Sums(x, fs, best.Hz) };
    }

    /// <summary>Running sums of the samples turned back by <paramref name="hz"/>, so any stretch adds up in one subtraction.</summary>
    private static Complex[] Sums(Complex[] x, double fs, double hz)
    {
        var sums = new Complex[x.Length + 1];
        for (var i = 0; i < x.Length; i++)
        {
            sums[i + 1] = sums[i] + (x[i] * Complex.FromPolarCoordinates(1, -2 * Math.PI * hz * i / fs));
        }

        return sums;
    }

    /// <summary>Reads <paramref name="count"/> bits at one bit rate, following the carrier's phase; null when the samples end too soon.</summary>
    private static Reading? ReadBits(Sync sync, double fs, double bitRate, int count)
    {
        var perBit = fs / bitRate;
        var sums = sync.Sums;
        if (sync.Start + ((count - 0.5) * perBit) > sums.Length - 1)
        {
            return null;
        }

        Complex At(double i)
        {
            i = Math.Min(i, sums.Length - 1);
            var k = (int)i;
            return k + 1 < sums.Length ? sums[k] + ((sums[k + 1] - sums[k]) * (i - k)) : sums[k];
        }

        var first = new Complex[count];
        var second = new Complex[count];
        for (var b = 0; b < count; b++)
        {
            var a = At(sync.Start + (b * perBit));
            var m = At(sync.Start + ((b + 0.5) * perBit));
            first[b] = m - a;
            second[b] = At(sync.Start + ((b + 1) * perBit)) - m;
        }

        var up = Complex.FromPolarCoordinates(1, -BeaconEncoder.PhaseRadians);
        var down = Complex.Conjugate(up);
        var carrier = new Complex[count];

        // First pass: follow the phase and its drift with decisions already made.
        double phase = sync.Phase, drift = 0;
        for (var b = 0; b < count; b++)
        {
            var one = (first[b] * up) + (second[b] * down);
            var zero = (first[b] * down) + (second[b] * up);
            var turn = Complex.FromPolarCoordinates(1, -phase);
            var z = (one * turn).Real > (zero * turn).Real ? one : zero;
            carrier[b] = z;
            var error = (z * turn).Phase;
            drift += 0.012 * error;
            phase += drift + (0.18 * error);
        }

        // Second pass: the phase at each bit from the bits on both sides of it.
        var soft = new double[count];
        double quality = 0;
        for (var b = 0; b < count; b++)
        {
            var sum = Complex.Zero;
            for (var k = Math.Max(0, b - 8); k <= Math.Min(count - 1, b + 8); k++)
            {
                if (k != b)
                {
                    sum += carrier[k] * (1 - (Math.Abs(k - b) / 9.0));
                }
            }

            var turn = Complex.Conjugate(sum) / Math.Max(sum.Magnitude, 1e-30);
            soft[b] = ((first[b] - second[b]) * turn).Imaginary;
            var pilot = ((first[b] + second[b]) * turn).Real;
            quality += (pilot * Math.Cos(BeaconEncoder.PhaseRadians)) + (Math.Abs(soft[b]) * Math.Sin(BeaconEncoder.PhaseRadians));
        }

        return new Reading(bitRate, soft, quality, quality / (count * perBit));
    }

    // ---- Error correction ---------------------------------------------------------------------

    /// <summary>Synchronisation bits that may be wrong.</summary>
    private const int MaxSyncErrors = 3;

    /// <summary>Bits of a field that may be corrected: what its code guarantees, however certain the others were.</summary>
    private const int MaxFirstCorrections = 3;

    private const int MaxSecondCorrections = 2;

    /// <summary>Below this, dB·Hz, a message with more than one bit corrected is as likely to be another one.</summary>
    private const double WeakDb = 30;

    /// <summary>Share of the certainty that may lie in the bits corrected.</summary>
    private const double MaxDoubt = 0.045;

    /// <summary>How much less certainty the next best message must fit with: nearer than this, either could be the right one.</summary>
    private const double FirstMargin = 0.02;

    private const double SecondMargin = 0.03;

    /// <param name="r">The first 112 bits: a short message, or the first part of a long one.</param>
    /// <param name="full">All 144 bits, if the samples reach that far.</param>
    private static BeaconBurst? Decode(Reading r, Reading? full, Sync sync, double fs, long start, double carrierToNoise)
    {
        var soft = r.Soft;
        var expected = BeaconBits.Sync(sync.SelfTest);
        var syncErrors = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            syncErrors += soft[i] > 0 != expected[i] ? 1 : 0;
        }

        if (syncErrors > MaxSyncErrors || Correct(BchCode.First, soft, 24, 5) is not { } one || one.Doubt > MaxDoubt || one.Margin < FirstMargin || one.Flipped > MaxFirstCorrections)
        {
            return null;
        }

        var isLong = ((one.Word >> (BchCode.First.Length - 1)) & 1) != 0;
        var bitCount = isLong ? BeaconBits.LongLength : BeaconBits.ShortLength;
        if (!IsBurst(r, sync, fs, bitCount))
        {
            return null;
        }

        if (isLong && full is not null)
        {
            soft = full.Soft;
        }

        var length = soft.Length;
        var bits = new bool[length];
        expected.CopyTo(bits, 0);
        for (var i = 24; i < length; i++)
        {
            bits[i] = soft[i] > 0;
        }

        Put(bits, 24, BchCode.First, one.Word);
        var corrected = one.Flipped;
        var secondValid = !isLong;
        if (isLong && length == BeaconBits.LongLength && Correct(BchCode.Second, soft, 106, 4) is { } two && two.Doubt <= MaxDoubt && two.Margin >= SecondMargin && two.Flipped <= MaxSecondCorrections)
        {
            Put(bits, 106, BchCode.Second, two.Word);
            corrected += two.Flipped;
            secondValid = true;
        }

        if (isLong && length != BeaconBits.LongLength)
        {
            // Cut short by the end of the stream: the first field stands, the rest is unknown.
            Array.Resize(ref bits, BeaconBits.LongLength);
        }

        // Corrected bits may have been corrected into another message: that one must make sense.
        var message = new BeaconBits(bits);
        if (one.Flipped > 1 && carrierToNoise < WeakDb)
        {
            return null;
        }

        if (one.Flipped > 0 && !BeaconParser.IsPlausible(message))
        {
            return null;
        }

        secondValid = secondValid && (!isLong || corrected == one.Flipped || BeaconParser.IsSecondFieldPlausible(message));
        return new BeaconBurst(start, sync.OffsetHz, message, corrected, secondValid, carrierToNoise);
    }

    /// <summary>
    /// Whether the carrier came on 160 ms before the first bit, held steady, and went off after
    /// the last. Parts the samples do not reach are taken on trust.
    /// </summary>
    private static bool IsBurst(Reading r, Sync sync, double fs, int bitCount)
    {
        // Mean amplitude in step with the carrier, between two times in seconds from the first bit.
        double? Level(double from, double to)
        {
            var a = sync.Start + (int)(from * fs);
            var b = sync.Start + (int)(to * fs);
            return a < 0 || b >= sync.Sums.Length ? null : (sync.Sums[b] - sync.Sums[a]).Magnitude / (b - a);
        }

        const double Lead = BeaconEncoder.CarrierSeconds;
        var end = bitCount / r.BitRate;
        return !(Level(-Lead - 0.045, -Lead - 0.007) > 0.55 * r.Amplitude)
            && !(Level(end + 0.006, end + 0.030) > 0.6 * r.Amplitude)
            && !(Level(-Lead + 0.010, -0.110) < 0.6 * r.Amplitude)
            && !(Level(-0.055, -0.005) < 0.6 * r.Amplitude);
    }

    private static void Put(bool[] bits, int at, BchCode code, UInt128 word)
    {
        for (var i = 0; i < code.Length; i++)
        {
            bits[at + i] = ((word >> (code.Length - 1 - i)) & 1) != 0;
        }
    }

    /// <summary>
    /// The codeword that fits the soft bits best among those found by turning over every
    /// combination of the <paramref name="weak"/> least certain bits and correcting the rest (Chase).
    /// </summary>
    private static (UInt128 Word, int Flipped, double Doubt, double Margin)? Correct(BchCode code, double[] soft, int at, int weak)
    {
        var received = UInt128.Zero;
        double total = 0;
        for (var i = 0; i < code.Length; i++)
        {
            received = (received << 1) | (soft[at + i] > 0 ? UInt128.One : UInt128.Zero);
            total += Math.Abs(soft[at + i]);
        }

        var weakest = Enumerable.Range(0, code.Length).OrderBy(i => Math.Abs(soft[at + i])).Take(weak).ToArray();
        (UInt128 Word, int Flipped, double Doubt, double Margin)? best = null;
        var next = double.PositiveInfinity;
        for (var pattern = 0; pattern < 1 << weak; pattern++)
        {
            var trial = received;
            for (var k = 0; k < weak; k++)
            {
                if ((pattern >> k & 1) != 0)
                {
                    trial ^= UInt128.One << (code.Length - 1 - weakest[k]);
                }
            }

            if (code.Correct(trial) is not { } found)
            {
                continue;
            }

            var changed = found.Codeword ^ received;
            double doubt = 0;
            for (var i = 0; i < code.Length; i++)
            {
                if (((changed >> (code.Length - 1 - i)) & 1) != 0)
                {
                    doubt += Math.Abs(soft[at + i]);
                }
            }

            doubt /= Math.Max(total, 1e-30);
            if (best is null || doubt < best.Value.Doubt)
            {
                next = best?.Doubt ?? next;
                best = (found.Codeword, (int)UInt128.PopCount(changed), doubt, 0);
            }
            else if (found.Codeword != best.Value.Word)
            {
                next = Math.Min(next, doubt);
            }
        }

        return best is { } b ? b with { Margin = next - b.Doubt } : null;
    }

    private sealed class Candidate(long noticed, long firstFrame, int firstBin)
    {
        public long Noticed { get; } = noticed;

        public long FirstFrame { get; } = firstFrame;

        public int FirstBin { get; } = firstBin;

        public double OffsetHz { get; set; }

        public double Power { get; set; }

        public double Noise { get; init; }
    }

    /// <param name="Start">Sample (at the working rate) at which bit 1 begins.</param>
    /// <param name="Hz">Correction to the carrier's frequency.</param>
    /// <param name="Sums">Running sums of the samples at that frequency.</param>
    private sealed record Sync(int Start, double Hz, double Phase, double Match, bool SelfTest, Complex[] Sums, double OffsetHz);

    /// <param name="Soft">Each bit: positive for a 1, larger when surer.</param>
    /// <param name="Quality">How well the samples fit the reading.</param>
    private sealed record Reading(double BitRate, double[] Soft, double Quality, double Amplitude);
}
