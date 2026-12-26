using System.Collections.Concurrent;
using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Radiosonde;

/// <summary>One frame received.</summary>
/// <param name="StartSample">Of its first header bit, at the receiver's input rate.</param>
/// <param name="OffsetHz">Its frequency from the channel's centre.</param>
/// <param name="CorrectedBytes">Bytes the Reed-Solomon code put right.</param>
/// <param name="SnrDb">In 3 kHz.</param>
public sealed record SondeFrame(long StartSample, double OffsetHz, IReadOnlyList<Rs41Block> Blocks, int CorrectedBytes, double SnrDb);

/// <summary>
/// Finds and receives every RS41 in a piece of the band.
/// <list type="bullet">
/// <item>Once a second the averaged spectrum is searched for signals a few kHz wide. Each gets a
/// tracker of its own, which stays while the signal does.</item>
/// <item>A tracker looks for the 64 header bits (and the end of the preamble) in the
/// demodulated frequency.</item>
/// <item>The header, being known, gives the exact frequency, bit timing and deviation.</item>
/// <item>Each bit is then decided on the I/Q itself, from which of the 32 waveforms of the five
/// bits around it fits best. The phase runs on from bit to bit, so its neighbours help
/// where deciding on the demodulated frequency would not use them.</item>
/// </list>
/// </summary>
public sealed class SondeReceiver
{
    private const int MaxTrackers = 8;

    /// <summary>A signal's power over the noise in <see cref="SignalHz"/>, averaged over a second, to be looked at.</summary>
    private const double MinExcess = 0.35;

    /// <summary>Bandwidth a signal is taken to have, one side.</summary>
    private const double SignalHz = 4000;

    /// <summary>Seconds without its signal after which a tracker is dropped.</summary>
    private const int Patience = 15;

    private readonly double _rate;
    private readonly double _halfWidth;
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly float[] _block;
    private readonly double[] _power;
    private readonly int _framesPerLook;
    private readonly List<Tracker> _trackers = [];
    private int _fill;
    private int _looks;
    private long _samples;

    /// <param name="sampleRate">Of the I/Q, Hz.</param>
    /// <param name="halfWidthHz">Signals are looked for this far either side of the centre.</param>
    public SondeReceiver(double sampleRate, double halfWidthHz)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, Tracker.MinRate);
        _rate = sampleRate;
        _halfWidth = halfWidthHz;
        var size = 64;
        while (sampleRate / size > 500)
        {
            size *= 2;
        }

        _fft = new Fft(size);
        _window = Fft.BlackmanHarris(size);
        _block = new float[2 * size];
        _power = new double[size];
        _framesPerLook = Math.Max(1, (int)(sampleRate / size));
    }

    public long Samples => _samples;

    /// <summary>Headers seen.</summary>
    public long Found { get; private set; }

    /// <summary>Signals being followed.</summary>
    public int Signals => _trackers.Count;

    /// <summary>Processes interleaved I/Q; frames are added as they are completed.</summary>
    public void Process(ReadOnlySpan<float> iq, List<SondeFrame> frames)
    {
        // Trackers get the input up to each look at the spectrum, so that what comes out does not
        // depend on how the input is cut up.
        while (iq.Length >= 2)
        {
            var take = Math.Min(iq.Length / 2, _fft.Size - _fill);
            var part = iq[..(2 * take)];
            part.CopyTo(_block.AsSpan(2 * _fill));
            foreach (var t in _trackers)
            {
                t.Process(part, frames);
                Found += t.TakeFound();
            }

            _fill += take;
            _samples += take;
            iq = iq[(2 * take)..];
            if (_fill == _fft.Size)
            {
                _fill = 0;
                Look();
            }
        }
    }

    /// <summary>Input ended: frames that are complete, but wait for what may follow, are read.</summary>
    public void Flush(List<SondeFrame> frames)
    {
        foreach (var t in _trackers)
        {
            t.Flush(frames);
        }

        _trackers.Clear();
        _fill = 0;
        _looks = 0;
        Array.Clear(_power);
    }

    private double BinHz => _rate / _fft.Size;

    private void Look()
    {
        for (var i = 0; i < _fft.Size; i++)
        {
            _block[2 * i] *= _window[i];
            _block[(2 * i) + 1] *= _window[i];
        }

        _fft.Forward(_block);
        for (var i = 0; i < _fft.Size; i++)
        {
            _power[i] += (_block[2 * i] * (double)_block[2 * i]) + (_block[(2 * i) + 1] * (double)_block[(2 * i) + 1]);
        }

        if (++_looks < _framesPerLook)
        {
            return;
        }

        _looks = 0;
        Search();
        Array.Clear(_power);
    }

    private void Search()
    {
        // Bins from the lowest frequency up, as far as signals at the edge reach.
        var reach = Math.Min((int)((_halfWidth + SignalHz) / BinHz), (_fft.Size / 2) - 1);
        var bins = new double[(2 * reach) + 1];
        for (var i = -reach; i <= reach; i++)
        {
            bins[i + reach] = _power[(i + _fft.Size) % _fft.Size];
        }

        var sorted = bins.ToArray();
        Array.Sort(sorted);
        var noise = sorted[sorted.Length / 5];
        var side = Math.Max(1, (int)(SignalHz / BinHz));
        foreach (var t in _trackers)
        {
            t.Missing++;
        }

        // Strongest first; what lies under one already taken is part of it.
        if (noise > 0)
        {
            var total = new double[bins.Length];
            for (var i = 0; i < bins.Length; i++)
            {
                double sum = 0;
                var n = 0;
                for (var j = Math.Max(0, i - side); j <= Math.Min(bins.Length - 1, i + side); j++, n++)
                {
                    sum += bins[j];
                }

                total[i] = (sum / n / noise) - 1;
            }

            for (var found = 0; found < MaxTrackers; found++)
            {
                var top = 0;
                for (var i = 1; i < total.Length; i++)
                {
                    top = total[i] > total[top] ? i : top;
                }

                if (total[top] < MinExcess)
                {
                    break;
                }

                double weight = 0, moment = 0;
                for (var j = Math.Max(0, top - side); j <= Math.Min(bins.Length - 1, top + side); j++)
                {
                    var w = Math.Max(0, bins[j] - (1.2 * noise));
                    weight += w;
                    moment += w * (j - reach) * BinHz;
                }

                for (var j = Math.Max(0, top - (2 * side)); j <= Math.Min(bins.Length - 1, top + (2 * side)); j++)
                {
                    total[j] = 0;
                }

                if (weight > 0)
                {
                    Follow(moment / weight);
                }
            }
        }

        _trackers.RemoveAll(t => t.Missing > Patience);
    }

    private void Follow(double hz)
    {
        if (_trackers.MinBy(t => Math.Abs(t.OffsetHz - hz)) is { } near && Math.Abs(near.OffsetHz - hz) < SignalHz)
        {
            near.Missing = 0;
            near.Suggest(hz);
            return;
        }

        if (Math.Abs(hz) > _halfWidth)
        {
            return;
        }

        if (_trackers.Count >= MaxTrackers)
        {
            // One that has given frames, or whose signal is still there, stays.
            if (_trackers.Where(t => t.Missing > 0 && t.Frames == 0).MaxBy(t => t.Missing) is not { } idle)
            {
                return;
            }

            _trackers.Remove(idle);
        }

        _trackers.Add(new Tracker(_rate, hz, _samples));
    }

    /// <summary>Receives one signal.</summary>
    private sealed class Tracker
    {
        /// <summary>At least four samples a bit.</summary>
        public const double MinRate = 19_200;

        private const int HeaderBits = 64;
        private const int PreambleBits = 16;

        /// <summary>Least correlation of the demodulated frequency with the header.</summary>
        private const double MinMatch = 0.45;

        /// <summary>Least correlation of the I/Q with the header.</summary>
        private const double MinFit = 0.45;

        /// <summary>Limit on the frequency, so that noise's clicks do not drown the bits.</summary>
        private const double MaxDeviationHz = 5000;

        private static readonly bool[] Known =
            [.. Enumerable.Range(0, PreambleBits).Select(i => i % 2 == 1), .. Gfsk.Bits(Rs41Frame.Header.ToArray())];

        private readonly double _inputRate;
        private readonly long _firstSample;
        private readonly ComplexFirDecimator _filter;
        private readonly int _decimation;
        private readonly double _delay;
        private readonly double _noiseBandwidth;
        private readonly double _rate;
        private readonly double _bit; // samples
        private Nco _nco;
        private float[] _mixed = [];
        private float[] _low = [];
        private readonly List<float> _iq = [];
        private long _base; // position of the first kept
        private readonly double[] _frequency = new double[1024];
        private readonly double[] _smoothed = new double[1024];
        private double _i = 1, _q;
        private double _suggested;
        private int _suggestions;
        private long _found;
        private readonly List<(long Position, double Match)> _headers = [];

        public Tracker(double inputRate, double offsetHz, long firstSample)
        {
            _inputRate = inputRate;
            _firstSample = firstSample;
            OffsetHz = offsetHz;
            _nco = new Nco(offsetHz, inputRate);
            _decimation = Math.Max(1, (int)(inputRate / MinRate));
            _rate = inputRate / _decimation;
            _bit = _rate / Rs41Frame.BitRate;
            var taps = FirDesign.LowPass(FirDesign.TapsForTransition(4500 / inputRate), 5500 / inputRate);
            _filter = new ComplexFirDecimator(taps, _decimation);
            _delay = (taps.Length - 1) / 2.0;
            _noiseBandwidth = inputRate * taps.Sum(t => (double)t * t) / Math.Pow(taps.Sum(t => (double)t), 2);
        }

        public double OffsetHz { get; private set; }

        public int Missing { get; set; }

        public long Frames { get; private set; }

        public long TakeFound()
        {
            var n = _found;
            _found = 0;
            return n;
        }

        /// <summary>Where the spectrum shows the signal: used until a frame has shown it better.</summary>
        public void Suggest(double hz)
        {
            _suggested = Math.Abs(hz - OffsetHz) > 600 ? _suggested + hz : 0;
            _suggestions = Math.Abs(hz - OffsetHz) > 600 ? _suggestions + 1 : 0;
            if (_suggestions == 3)
            {
                Tune(_suggested / 3);
            }
        }

        private void Tune(double hz)
        {
            OffsetHz = hz;
            _nco = new Nco(hz, _inputRate);
            _suggested = 0;
            _suggestions = 0;
        }

        public void Process(ReadOnlySpan<float> iq, List<SondeFrame> frames)
        {
            if (_mixed.Length < iq.Length)
            {
                _mixed = new float[iq.Length];
                _low = new float[(2 * (iq.Length / 2 / _decimation)) + 4];
            }

            _nco.MixDown(iq, _mixed.AsSpan(0, iq.Length));
            var n = _filter.Process(_mixed.AsSpan(0, iq.Length), _low);
            for (var k = 0; k < n; k++)
            {
                Add(_low[2 * k], _low[(2 * k) + 1]);
            }

            Read(frames, false);
        }

        public void Flush(List<SondeFrame> frames) => Read(frames, true);

        private long End => _base + (_iq.Count / 2);

        private void Add(float i, float q)
        {
            var at = End;
            _iq.Add(i);
            _iq.Add(q);
            var hz = Math.Atan2((q * _i) - (i * _q), (i * _i) + (q * _q)) * _rate / (2 * Math.PI);
            (_i, _q) = (i, q);
            var mask = _frequency.Length - 1;
            _frequency[at & mask] = Math.Clamp(hz, -MaxDeviationHz, MaxDeviationHz);

            // Averaged over about a bit, so that one value a bit holds nearly all of it.
            var width = (int)Math.Round(_bit);
            double sum = 0;
            for (var k = 0; k < width; k++)
            {
                sum += _frequency[(at - k) & mask];
            }

            _smoothed[at & mask] = sum / width;
            var span = (Known.Length - 1) * _bit;
            if (at < span + width)
            {
                return;
            }

            double cross = 0, total = 0, square = 0, ones = 0;
            for (var k = 0; k < Known.Length; k++)
            {
                var y = _smoothed[(at - (long)Math.Round(span - (k * _bit))) & mask];
                cross += Known[k] ? y : -y;
                ones += Known[k] ? 1 : -1;
                total += y;
                square += y * y;
            }

            var spread = square - (total * total / Known.Length);
            if (spread <= 0)
            {
                return;
            }

            // Either sense: a receiver or a recording may have its I and Q the other way round.
            var match = Math.Abs(cross - (ones * total / Known.Length)) / Math.Sqrt(spread * (Known.Length - (ones * ones / Known.Length)));
            if (match < MinMatch)
            {
                return;
            }

            // The middle of the last header bit is half an average back; its start is 63.5 bits earlier.
            var start = at - ((width - 1) / 2) - (long)Math.Round((HeaderBits - 0.5) * _bit);
            if (_headers.Count > 0 && start - _headers[^1].Position < 40 * _bit)
            {
                if (match > _headers[^1].Match)
                {
                    _headers[^1] = (start, match);
                }

                return;
            }

            _headers.Add((start, match));
        }

        private void Read(List<SondeFrame> frames, bool ended)
        {
            var slack = (int)(8 * _bit);
            while (_headers.Count > 0)
            {
                var start = _headers[0].Position;
                var available = End - start - slack;
                var bits = 8 * Rs41Frame.Length;
                if (available < bits * _bit && (!ended || End - start < bits * _bit))
                {
                    break;
                }

                if (start - slack >= _base && Measure(start) is { } header)
                {
                    _found++;
                    var (bytes, confidence) = Bytes(header, Rs41Frame.Length);
                    if (Rs41Frame.IsExtended(bytes))
                    {
                        if (End - start < 8 * Rs41Frame.ExtendedLength * _bit)
                        {
                            if (!ended)
                            {
                                _found--; // measured again when all of it is in
                                break;
                            }
                        }
                        else
                        {
                            (bytes, confidence) = Bytes(header, Rs41Frame.ExtendedLength);
                        }
                    }

                    if (Rs41Frame.Decode(bytes, confidence, out var corrected) is { } blocks)
                    {
                        Frames++;
                        var offset = OffsetHz + header.OffsetHz;
                        frames.Add(new SondeFrame(_firstSample + (long)Math.Round((header.Start * _decimation) + (_decimation - 1) - _delay),
                            offset, blocks, corrected, header.SnrDb));
                        _headers.RemoveAll(h => h.Position < start + (8 * bytes.Length * _bit) - slack);
                        if (Math.Abs(header.OffsetHz) > 250)
                        {
                            Tune(offset);
                        }

                        continue;
                    }
                }

                _headers.RemoveAt(0);
            }

            // Kept from the oldest header not yet read, or as far back as one may still be found.
            var keep = _headers.Count > 0 ? _headers[0].Position - (2 * slack) : End - (long)((HeaderBits + 40) * _bit);
            if (keep - _base > 4 * _rate / 10)
            {
                _iq.RemoveRange(0, (int)(2 * (keep - _base)));
                _base = keep;
            }
        }

        private readonly record struct HeaderFit(double Start, double OffsetHz, double Index, bool Inverted, double SnrDb);

        private Complex Sample(long position)
        {
            var k = (int)(position - _base);
            return (uint)k < (uint)(_iq.Count / 2) ? new Complex(_iq[2 * k], _iq[(2 * k) + 1]) : Complex.Zero;
        }

        /// <summary>Fits the header's waveform to the I/Q: the best start, frequency, deviation and sense.</summary>
        private HeaderFit? Measure(long start)
        {
            var samples = (int)(HeaderBits * _bit);
            var margin = (int)Math.Ceiling(_bit) + 1;
            var x = new Complex[samples + (2 * margin)];
            for (var k = 0; k < x.Length; k++)
            {
                x[k] = Sample(start - margin + k);
            }

            var best = (Fit: 0.0, Delay: 0.0, Hz: 0.0, Index: 0.0, Inverted: false);
            void Try(double delay, double index, bool inverted, double from, double to, double step)
            {
                // Sums over two bits each, then over the frequencies that far apart they can still tell.
                const int Parts = HeaderBits / 2;
                Span<Complex> part = stackalloc Complex[Parts];
                part.Clear();
                var first = (int)Math.Ceiling(delay);
                double energy = 0;
                var phase = Header(index, first - delay, samples);
                for (var k = 0; k < samples; k++)
                {
                    var y = x[margin + first + k];
                    energy += (y.Real * y.Real) + (y.Imaginary * y.Imaginary);
                    part[Math.Min(Parts - 1, (int)(k / (2 * _bit)))] += y * (inverted ? phase[k] : Complex.Conjugate(phase[k]));
                }

                if (energy <= 0)
                {
                    return;
                }

                for (var hz = from; hz <= to; hz += step)
                {
                    var turn = Complex.FromPolarCoordinates(1, -2 * Math.PI * hz * 2 / Rs41Frame.BitRate);
                    var sum = Complex.Zero;
                    for (var p = Parts - 1; p >= 0; p--)
                    {
                        sum = (sum * turn) + part[p];
                    }

                    var fit = sum.Magnitude / Math.Sqrt(energy * samples);
                    if (fit > best.Fit)
                    {
                        best = (fit, delay, hz, index, inverted);
                    }
                }
            }

            foreach (var inverted in new[] { false, true })
            {
                for (var d = -4; d <= 4; d++)
                {
                    foreach (var index in new[] { 0.55, 0.75, 0.95 })
                    {
                        Try(d * _bit / 6, index, inverted, -1100, 1100, 40);
                    }
                }
            }

            if (best.Fit < MinFit * 0.8)
            {
                return null;
            }

            var (_, delay0, hz0, index0, inverted0) = best;
            for (var d = -2; d <= 2; d++)
            {
                for (var h = -2; h <= 2; h++)
                {
                    Try(delay0 + (d * _bit / 24), index0 + (h * 0.05), inverted0, hz0 - 40, hz0 + 40, 5);
                }
            }

            if (best.Fit < MinFit)
            {
                return null;
            }

            var share = Math.Min(best.Fit * best.Fit, 0.9999);
            var snr = 10 * Math.Log10(share / (1 - share) * _noiseBandwidth / 3000);
            return new HeaderFit(start + best.Delay, best.Hz, best.Index, best.Inverted, snr);
        }

        /// <summary>The header's waveform from <paramref name="from"/> samples after its start.</summary>
        private Complex[] Header(double index, double from, int samples)
        {
            var w = new Complex[samples];
            for (var k = 0; k < samples; k++)
            {
                var t = (from + k) / _bit;
                double phase = 0;
                var whole = Math.Clamp((int)(t - 2.5) + PreambleBits, 0, Known.Length);
                phase = Sums[whole];
                for (var b = whole; b < Known.Length && t - (b - PreambleBits) - 0.5 > -2; b++)
                {
                    phase += (Known[b] ? 1 : -1) * Gfsk.Step(t - (b - PreambleBits) - 0.5);
                }

                w[k] = Complex.FromPolarCoordinates(1, Math.PI * index * phase);
            }

            return w;
        }

        private static readonly int[] Sums = [.. Enumerable.Range(0, Known.Length + 1).Select(n => Known.Take(n).Sum(b => b ? 1 : -1))];

        /// <summary>Bits whose waveform is fitted together.</summary>
        private const int Together = 5;

        /// <summary>Steps per sample the waveforms are worked out for.</summary>
        private const int Steps = 8;

        private static readonly ConcurrentDictionary<(double Bit, int Index), float[][]> Waveforms = new();

        /// <summary>
        /// For each fraction of a sample, the 32 waveforms of five bits one after the other, as
        /// conjugated I/Q. What the bits outside are is not known, so they count for nothing.
        /// </summary>
        private static float[][] WaveformsFor(double bit, int index100)
        {
            var samples = (int)Math.Ceiling(Together * bit);
            var all = new float[Steps][];
            for (var s = 0; s < Steps; s++)
            {
                var w = all[s] = new float[(1 << Together) * samples * 2];
                for (var pattern = 0; pattern < 1 << Together; pattern++)
                {
                    for (var k = 0; k < samples; k++)
                    {
                        var t = (k + (s / (double)Steps)) / bit;
                        double phase = 0;
                        for (var b = 0; b < Together; b++)
                        {
                            phase += (((pattern >> b) & 1) == 1 ? 1 : -1) * Gfsk.Step(t - b - 0.5);
                        }

                        var (sin, cos) = Math.SinCos(Math.PI * index100 / 100 * phase);
                        var at = 2 * ((pattern * samples) + k);
                        var inside = t <= Together ? 1 : 0;
                        w[at] = (float)(inside * cos);
                        w[at + 1] = (float)(-inside * sin);
                    }
                }
            }

            return all;
        }

        /// <summary>Reads a frame's bytes, whitening off, and how certain the least certain bit of each is.</summary>
        private (byte[] Bytes, float[] Confidence) Bytes(HeaderFit header, int length)
        {
            var bits = 8 * length;
            var samples = (int)Math.Ceiling(Together * _bit);
            var waveforms = Waveforms.GetOrAdd((_bit, (int)Math.Round(header.Index * 20) * 5), k => WaveformsFor(k.Bit, k.Index));

            // The frame's I/Q with its frequency offset taken off, and the right way round.
            var first = (long)Math.Floor(header.Start) - samples;
            var count = (int)(bits * _bit) + (3 * samples);
            var re = new float[count];
            var im = new float[count];
            var turn = Complex.FromPolarCoordinates(1, -2 * Math.PI * header.OffsetHz / _rate);
            var phase = Complex.One;
            for (var k = 0; k < count; k++)
            {
                var y = Sample(first + k) * phase;
                re[k] = (float)y.Real;
                im[k] = (float)(header.Inverted ? -y.Imaginary : y.Imaginary);
                phase *= turn;
                if ((k & 255) == 0)
                {
                    phase /= phase.Magnitude;
                }
            }

            // Best fit with the middle bit a zero and a one.
            (float Zero, float One) Fits(int bit, double shift)
            {
                var from = header.Start - first + ((bit - (Together / 2)) * _bit) + shift;
                var at = (int)Math.Ceiling(from);
                var step = (int)Math.Round((at - from) * Steps);
                if (step == Steps)
                {
                    step = 0;
                    at--;
                }

                if (at < 0 || at + samples > count)
                {
                    return (0, 0);
                }

                var w = waveforms[step];
                float zero = 0, one = 0;
                for (var pattern = 0; pattern < 1 << Together; pattern++)
                {
                    float i = 0, q = 0;
                    var p = 2 * pattern * samples;
                    for (var k = 0; k < samples; k++)
                    {
                        var (c, s) = (w[p + (2 * k)], w[p + (2 * k) + 1]);
                        i += (re[at + k] * c) - (im[at + k] * s);
                        q += (re[at + k] * s) + (im[at + k] * c);
                    }

                    var fit = MathF.Sqrt((i * i) + (q * q));
                    if (((pattern >> (Together / 2)) & 1) == 1)
                    {
                        one = Math.Max(one, fit);
                    }
                    else
                    {
                        zero = Math.Max(zero, fit);
                    }
                }

                return (zero, one);
            }

            var bytes = new byte[length];
            var confidence = new float[length];
            Array.Fill(confidence, float.MaxValue);
            const int Stretch = 256;
            double drift = 0;
            for (var bit = 0; bit < bits; bit++)
            {
                if (bit % Stretch == 0 && bit > 0)
                {
                    // The sonde's clock and the receiver's differ a little: follow the bits.
                    double early = 0, late = 0, now = 0;
                    var nudge = _bit / 12;
                    for (var k = bit; k < Math.Min(bits, bit + 48); k++)
                    {
                        var e = Fits(k, drift - nudge);
                        var l = Fits(k, drift + nudge);
                        var n = Fits(k, drift);
                        early += Math.Max(e.Zero, e.One);
                        late += Math.Max(l.Zero, l.One);
                        now += Math.Max(n.Zero, n.One);
                    }

                    var curve = early + late - (2 * now);
                    drift += curve < 0 ? Math.Clamp((early - late) / (2 * curve), -1, 1) * nudge * 0.5 : 0;
                }

                var (zero, one) = Fits(bit, drift);
                if (one > zero)
                {
                    bytes[bit / 8] |= (byte)(1 << (bit % 8));
                }

                confidence[bit / 8] = Math.Min(confidence[bit / 8], Math.Abs(one - zero));
            }

            Rs41Frame.Whiten(bytes);
            return (bytes, confidence);
        }
    }
}
