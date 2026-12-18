using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Ft8;

/// <summary>One decoded FT8 transmission.</summary>
/// <param name="Text">The message.</param>
/// <param name="FrequencyHz">Tone 0, relative to 0 Hz of the decoder's input.</param>
/// <param name="StartSeconds">Start of the transmission from the start of the samples decoded.</param>
/// <param name="SnrDb">Signal-to-noise in 2500 Hz, as FT8 programs report it.</param>
/// <param name="Payload">The 77 message bits.</param>
/// <param name="Tones">The 79 tones sent, for subtracting the signal.</param>
public sealed record Ft8Decode(string Text, double FrequencyHz, double StartSeconds, double SnrDb, bool[] Payload, int[] Tones);

/// <summary>
/// Decodes every FT8 signal in a span of complex samples (a slot or more), within ±a half-width
/// of 0 Hz: a spectrogram of half-symbol steps and half-tone bins; a search for the three Costas
/// arrays; soft bits from the tone powers (max-log over the Gray code); LDPC belief propagation;
/// CRC-14; unpacking. Implemented from the protocol description (QEX, 2020); the code tables are
/// from ft8_lib (MIT), see <see cref="Ft8Tables"/>.
/// </summary>
public sealed class Ft8Decoder
{
    /// <summary>Candidates tried per pass, strongest first.</summary>
    public const int MaxCandidates = 300;

    /// <summary>Candidates, strongest first, that get the slower fine demodulation when the quick one fails.</summary>
    public const int FineCandidates = 100;

    /// <summary>Sync score (Costas tone power over the mean of its rows, dB) a candidate must reach.</summary>
    public const double MinSyncDb = 0.5;

    private readonly double _rate;
    private readonly int _sps;
    private readonly int _nfft;
    private readonly int _step;
    private readonly double _binHz;
    private readonly int _halfBins;
    private readonly float[] _window;
    private readonly Bluestein _fft;

    /// <param name="sampleRate">Rate of the samples; 0.16 s should be a whole number of samples (12000 Hz: 1920).</param>
    /// <param name="halfWidthHz">Signals are looked for within ±this of 0 Hz.</param>
    /// <param name="hashes">Callsigns heard, shared between decoders; a new table if null.</param>
    /// <param name="protocol">FT8 (the default) or FT4.</param>
    public Ft8Decoder(double sampleRate, double halfWidthHz, CallsignHashes? hashes = null, FtxProtocol? protocol = null)
    {
        Hashes = hashes ?? new CallsignHashes();
        Protocol = protocol ?? FtxProtocol.Ft8;
        _rate = sampleRate;
        _sps = (int)Math.Round(sampleRate * Protocol.SymbolSeconds);
        _nfft = 2 * _sps;
        _step = _sps / 2;
        _binHz = sampleRate / _nfft;
        _halfBins = (int)Math.Ceiling(halfWidthHz / _binHz);
        _window = new float[_nfft];
        for (var i = 0; i < _nfft; i++)
        {
            _window[i] = (float)(0.5 - (0.5 * Math.Cos(2 * Math.PI * i / _nfft)));
        }

        _fft = new Bluestein(_nfft);
    }

    /// <summary>FT8 or FT4.</summary>
    public FtxProtocol Protocol { get; }

    /// <summary>Samples of the ramp symbols before the frame (FT4: one symbol).</summary>
    private int RampSamples => Protocol.RampSymbols * _sps;

    /// <summary>Seconds between spectrogram steps (half a symbol).</summary>
    public double StepSeconds => _step / _rate;

    /// <summary>Callsigns heard, for messages that carry only a hash of one.</summary>
    public CallsignHashes Hashes { get; }

    /// <summary>Decoding passes; each removes what the last decoded so weaker signals under it show.</summary>
    public const int Passes = 3;

    /// <summary>Decodes everything in <paramref name="samples"/>.</summary>
    public IReadOnlyList<Ft8Decode> Decode(ReadOnlySpan<Complex> samples, CancellationToken ct = default)
    {
        var x = samples.ToArray();
        var seen = new HashSet<string>();
        var results = new List<Ft8Decode>();
        for (var pass = 0; pass < Passes; pass++)
        {
            var found = DecodePass(x, seen, ct);
            if (found.Count == 0)
            {
                break;
            }

            results.AddRange(found);
            if (pass < Passes - 1)
            {
                foreach (var d in found)
                {
                    Subtract(x, d);
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Takes a decoded signal out of the samples: its waveform rebuilt from the tones, scaled by
    /// its amplitude and phase measured along it (smoothed over a symbol, so slow fading and
    /// drift are followed), and subtracted.
    /// </summary>
    internal void Subtract(Complex[] x, Ft8Decode d)
    {
        var (at, hz) = Refine(x, d);
        var reference = Ft8Waveform.Generate(Protocol, d.Tones, _rate, hz);
        var n = reference.Length / 2;
        var gain = new Complex[n];
        for (var i = 0; i < n; i++)
        {
            var j = at + i;
            if (j >= 0 && j < x.Length)
            {
                gain[i] = x[j] * Complex.Conjugate(new Complex(reference[2 * i], reference[(2 * i) + 1]));
            }
        }

        // Moving average over one symbol.
        var half = _sps / 2;
        var smooth = new Complex[n];
        var sum = Complex.Zero;
        var count = 0;
        for (var i = -half; i < n + half; i++)
        {
            if (i + half < n)
            {
                sum += gain[i + half];
                count++;
            }

            if (i - half - 1 >= 0)
            {
                sum -= gain[i - half - 1];
                count--;
            }

            if (i >= 0 && i < n && count > 0)
            {
                smooth[i] = sum / count;
            }
        }

        for (var i = 0; i < n; i++)
        {
            var j = at + i;
            if (j >= 0 && j < x.Length)
            {
                x[j] -= smooth[i] * new Complex(reference[2 * i], reference[(2 * i) + 1]);
            }
        }
    }

    /// <summary>
    /// The start sample and frequency of a decoded signal, refined against all its tones: the
    /// energy of the signal matched symbol by symbol, over a fine grid around the decode.
    /// </summary>
    private (int At, double Hz) Refine(Complex[] x, Ft8Decode d)
    {
        var at0 = (int)Math.Round(d.StartSeconds * _rate);
        var bestAt = at0;
        var bestHz = d.FrequencyHz;
        double best = -1;

        // Coarse to fine: ±quarter symbol and ±a quarter tone, then narrower around the best each time.
        var tone = Protocol.ToneSpacingHz;
        foreach (var (spanT, stepT, spanF, stepF) in new[] { (_sps / 4, _sps / 8, tone / 4, tone / 8), (_sps / 16, _sps / 32, tone / 16, tone / 32), (_sps / 64, _sps / 128, tone / 64, tone / 64) })
        {
            var centreAt = bestAt;
            var centreHz = bestHz;
            for (var dt = -spanT; dt <= spanT; dt += Math.Max(1, stepT))
            {
                for (var df = -spanF; df <= spanF + 1e-9; df += stepF)
                {
                    var e = MatchedEnergy(x, d.Tones, centreAt + dt + RampSamples, centreHz + df);
                    if (e > best)
                    {
                        best = e;
                        bestAt = centreAt + dt;
                        bestHz = centreHz + df;
                    }
                }
            }
        }

        return (bestAt, bestHz);
    }

    /// <summary>Sum over symbols of |DFT at the symbol's tone|².</summary>
    private double MatchedEnergy(Complex[] x, int[] tones, int at, double hz)
    {
        double total = 0;
        for (var k = 0; k < tones.Length; k++)
        {
            var start = at + (k * _sps);
            if (start < 0 || start + _sps > x.Length)
            {
                continue;
            }

            var f = hz + (tones[k] * Protocol.ToneSpacingHz);
            // A quarter of the samples is plenty to measure the match.
            var (stepSin, stepCos) = Math.SinCos(-2 * Math.PI * f * 4 / _rate);
            double re = 0, im = 0, cos = 1, sin = 0;
            for (var i = 0; i < _sps; i += 4)
            {
                var v = x[start + i];
                re += (v.Real * cos) - (v.Imaginary * sin);
                im += (v.Real * sin) + (v.Imaginary * cos);
                var c = (cos * stepCos) - (sin * stepSin);
                sin = (sin * stepCos) + (cos * stepSin);
                cos = c;
            }

            total += (re * re) + (im * im);
        }

        return total;
    }

    private List<Ft8Decode> DecodePass(ReadOnlySpan<Complex> samples, HashSet<string> seen, CancellationToken ct)
    {
        var results = new List<Ft8Decode>();
        if (samples.Length < _nfft * 4)
        {
            return results;
        }

        var power = Spectrogram(samples);
        var steps = power.Length;
        var bins = (2 * _halfBins) + 1;

        // dB, and the noise level per bin (median of everything).
        var db = new float[steps][];
        for (var s = 0; s < steps; s++)
        {
            db[s] = new float[bins];
            for (var b = 0; b < bins; b++)
            {
                db[s][b] = (float)(10 * Math.Log10(power[s][b] + 1e-20));
            }
        }

        var noise = Median(power.SelectMany(r => r));
        var fine = new FineDemodulator(samples, _rate, Protocol);
        var candidates = Candidates(power, steps, bins);
        var rank = 0;
        foreach (var (ts, b, _) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var hz = (b - _halfBins) * _binHz;
            var start = StartOf(ts);
            var payload = TryDecode(db, steps, bins, ts, b);
            if (payload is null && rank < FineCandidates)
            {
                payload = fine.TryDecode(hz, start, out hz, out start);
            }

            rank++;

            if (payload is null)
            {
                continue;
            }

            var key = string.Concat(payload.Select(x => x ? '1' : '0'));
            if (!seen.Add(key))
            {
                continue;
            }

            var text = Ft8Message.Unpack(payload, Hashes) ?? $"({Ft8Message.TypeOf(payload)})";
            var tones = Protocol.Tones(payload);
            var snr = Snr(power, steps, bins, ts, b, tones, noise);

            // Reported from the start of the transmission, ramp symbols included.
            results.Add(new Ft8Decode(text, hz, start - (Protocol.RampSymbols * Protocol.SymbolSeconds), snr, payload, tones));
        }

        return results;
    }

    /// <summary>The candidates as (seconds, Hz, score), strongest first (for tests).</summary>
    internal IEnumerable<(double Seconds, double Hz, double Score)> CandidateList(ReadOnlySpan<Complex> samples)
    {
        var power = Spectrogram(samples);
        return Candidates(power, power.Length, (2 * _halfBins) + 1).Select(c => (StartOf(c.Ts), (c.Bin - _halfBins) * _binHz, c.Score)).ToList();
    }

    /// <summary>
    /// When a symbol starts whose best frame starts at step <paramref name="ts"/>: a frame is two
    /// symbols long, so it is centred on a symbol that starts half a symbol after it.
    /// </summary>
    private double StartOf(int ts) => ((ts * _step) + (_sps / 2.0)) / _rate;

    /// <summary>Decodes one signal at a known place (for tests).</summary>
    internal static bool[]? DecodeAt(ReadOnlySpan<Complex> samples, double rate, double hz, double start, FtxProtocol? protocol = null) =>
        new FineDemodulator(samples, rate, protocol ?? FtxProtocol.Ft8).TryDecode(hz, start, out _, out _);

    /// <summary>Power per half-symbol step and half-tone bin (bin <see cref="_halfBins"/> is 0 Hz).</summary>
    private double[][] Spectrogram(ReadOnlySpan<Complex> x)
    {
        var steps = ((x.Length - _nfft) / _step) + 1;
        var result = new double[steps][];
        var frame = new Complex[_nfft];
        for (var s = 0; s < steps; s++)
        {
            var at = s * _step;
            for (var i = 0; i < _nfft; i++)
            {
                frame[i] = x[at + i] * _window[i];
            }

            _fft.Forward(frame);
            var row = new double[(2 * _halfBins) + 1];
            for (var b = -_halfBins; b <= _halfBins; b++)
            {
                var v = frame[(b + _nfft) % _nfft];
                row[b + _halfBins] = (v.Real * v.Real) + (v.Imaginary * v.Imaginary);
            }

            result[s] = row;
        }

        return result;
    }

    /// <summary>
    /// Where the Costas arrays are: for each start step and base bin, how far the expected tone
    /// stands above its eight-tone row: the Costas tones' total power over the rows' mean
    /// power, over the sync symbols inside the samples, in dB. Local maxima, strongest first.
    /// </summary>
    private List<(int Ts, int Bin, double Score)> Candidates(double[][] power, int steps, int bins)
    {
        // Allow a transmission to start a little before or end after the samples.
        var p = Protocol;
        var tones = p.ToneCount;
        var slack = (int)Math.Round(p.SearchSlackSeconds / StepSeconds);
        var minTs = -slack;
        var maxTs = steps - (2 * (p.FrameSymbols - 1)) + slack;
        var maxBin = bins - (2 * (tones - 1)) - 1;
        var syncStarts = p.SyncStarts.ToArray();
        var syncLength = p.SyncLength;
        var minCount = 2 * syncStarts.Length * syncLength / 3;
        var width = maxTs - minTs + 1;
        if (width <= 0 || maxBin <= 0)
        {
            return [];
        }

        var score = new float[width, maxBin];
        for (var ts = minTs; ts <= maxTs; ts++)
        {
            for (var b = 0; b < maxBin; b++)
            {
                double sum = 0, all = 0;
                var count = 0;
                for (var a = 0; a < syncStarts.Length; a++)
                {
                    var pattern = p.SyncPatterns[a];
                    for (var k = 0; k < syncLength; k++)
                    {
                        var s = ts + (2 * (syncStarts[a] + k));
                        if (s < 0 || s >= steps)
                        {
                            continue;
                        }

                        var row = power[s];
                        for (var t = 0; t < tones; t++)
                        {
                            all += row[b + (2 * t)];
                        }

                        sum += row[b + (2 * pattern[k])];
                        count++;
                    }
                }

                score[ts - minTs, b] = count >= minCount && all > 0 ? (float)(10 * Math.Log10(tones * sum / all)) : float.MinValue;
            }
        }

        var found = new List<(int, int, double)>();
        for (var i = 0; i < width; i++)
        {
            for (var b = 0; b < maxBin; b++)
            {
                var v = score[i, b];
                if (v < MinSyncDb)
                {
                    continue;
                }

                var peak = true;
                for (var di = -1; di <= 1 && peak; di++)
                {
                    for (var db2 = -1; db2 <= 1; db2++)
                    {
                        if ((di != 0 || db2 != 0) && i + di >= 0 && i + di < width && b + db2 >= 0 && b + db2 < maxBin && score[i + di, b + db2] > v)
                        {
                            peak = false;
                            break;
                        }
                    }
                }

                if (peak)
                {
                    found.Add((i + minTs, b, v));
                }
            }
        }

        return [.. found.OrderByDescending(f => f.Item3).Take(MaxCandidates)];
    }

    private bool[]? TryDecode(float[][] db, int steps, int bins, int ts, int b)
    {
        var protocol = Protocol;
        var tones = protocol.ToneCount;
        var bits = protocol.BitsPerSymbol;
        var llr = new float[Ft8Codec.CodeBits];
        Span<float> p = stackalloc float[8];
        for (var d = 0; d < protocol.DataSymbols; d++)
        {
            var s = ts + (2 * protocol.DataSymbolIndex(d));
            if (s < 0 || s >= steps)
            {
                continue;
            }

            for (var t = 0; t < tones; t++)
            {
                p[t] = db[s][b + (2 * t)];
            }

            // Max-log likelihood of each bit over the Gray-coded tones.
            for (var bit = 0; bit < bits; bit++)
            {
                float one = float.MinValue, zero = float.MinValue;
                for (var v = 0; v < tones; v++)
                {
                    var tone = p[protocol.Gray[v]];
                    if (((v >> (bits - 1 - bit)) & 1) != 0)
                    {
                        one = Math.Max(one, tone);
                    }
                    else
                    {
                        zero = Math.Max(zero, tone);
                    }
                }

                llr[(bits * d) + bit] = one - zero;
            }
        }

        return DecodeLlr(llr, protocol);
    }

    /// <summary>
    /// Scales soft bits to a standard spread, runs the LDPC decoder, checks the CRC, and returns
    /// the 77 message bits (unscrambled, for FT4).
    /// </summary>
    internal static bool[]? DecodeLlr(float[] llr, FtxProtocol protocol)
    {
        double sum = 0, sum2 = 0;
        foreach (var l in llr)
        {
            sum += l;
            sum2 += l * l;
        }

        var variance = (sum2 / llr.Length) - Math.Pow(sum / llr.Length, 2);
        if (variance <= 0)
        {
            return null;
        }

        var scale = (float)Math.Sqrt(24 / variance);
        for (var i = 0; i < llr.Length; i++)
        {
            llr[i] *= scale;
        }

        var cw = new bool[Ft8Codec.CodeBits];
        if (Ft8Codec.DecodeLdpc(llr, cw) != 0 || !Ft8Codec.CrcOk(cw.AsSpan(0, Ft8Codec.PayloadBits)))
        {
            return null;
        }

        // An all-zero payload passes every check but is never sent.
        if (cw.Take(Ft8Message.Bits).All(x => !x))
        {
            return null;
        }

        return protocol.Scrambled(cw[..Ft8Message.Bits]);
    }

    private double Snr(double[][] power, int steps, int bins, int ts, int b, int[] tones, double noise)
    {
        double sum = 0;
        var count = 0;
        for (var k = 0; k < tones.Length; k++)
        {
            var s = ts + (2 * k);
            if (s >= 0 && s < steps)
            {
                sum += power[s][b + (2 * tones[k])];
                count++;
            }
        }

        if (count == 0 || noise <= 0)
        {
            return -30;
        }

        // Hann window: noise bandwidth 1.5 bins.
        var signal = Math.Max((sum / count) - noise, noise * 1e-3);
        var snr = (10 * Math.Log10(signal / noise)) + (10 * Math.Log10(1.5 * _binHz / 2500));
        return Math.Clamp(Math.Round(snr), -30, 40);
    }

    /// <summary>
    /// Demodulates a candidate properly: the slot is moved to a narrow baseband around it (one
    /// FFT of the whole slot, a small inverse FFT per candidate), the time and frequency are
    /// refined on the Costas arrays, and each symbol's eight tones are measured by a DFT over
    /// exactly that symbol, free of its neighbours.
    /// </summary>
    private sealed class FineDemodulator
    {
        private readonly FtxProtocol _p;
        private readonly double _rate;
        private readonly int _n;
        private readonly int _m;
        private readonly double _outRate;
        private readonly int _sps;
        private readonly ReadOnlyMemory<Complex> _source;
        private float[]? _spectrum;
        private Fft? _small;

        public FineDemodulator(ReadOnlySpan<Complex> samples, double rate, FtxProtocol protocol)
        {
            _p = protocol;
            _rate = rate;
            _n = (int)BitOperations.RoundUpToPowerOf2((uint)samples.Length);
            _m = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(64, _n * protocol.FineRate / rate));
            _outRate = _m * rate / _n;
            _sps = (int)Math.Round(_outRate * protocol.SymbolSeconds);
            _source = samples.ToArray();
        }

        public bool[]? TryDecode(double coarseHz, double coarseStart, out double hz, out double start)
        {
            hz = coarseHz;
            start = coarseStart;
            var p = _p;
            var spacing = p.ToneSpacingHz;
            if (Math.Abs((_sps / _outRate) - p.SymbolSeconds) > 0.002)
            {
                return null; // the rate does not give whole symbols: use the spectrogram
            }

            // Baseband centred on the middle of the tones.
            var centre = coarseHz + ((p.ToneCount - 1) / 2.0 * spacing);
            var (z, shiftHz) = Baseband(centre);
            var tone0 = coarseHz - shiftHz;

            // Refine: ±half a spectrogram step in time, ±0.4 tone in frequency.
            var n0 = (int)Math.Round(coarseStart * _outRate);
            double best = -1;
            int bestN = n0;
            double bestDf = 0;
            for (var dn = -_sps / 4; dn <= _sps / 4; dn += Math.Max(1, _sps / 20))
            {
                for (var df = -0.4 * spacing; df <= (0.4 * spacing) + 1e-9; df += spacing / 12)
                {
                    double e = 0;
                    var a0 = 0;
                    foreach (var s0 in p.SyncStarts)
                    {
                        var pattern = p.SyncPatterns[a0++];
                        for (var k = 0; k < pattern.Length; k++)
                        {
                            e += ToneEnergy(z, n0 + dn + ((s0 + k) * _sps), tone0 + df + (pattern[k] * spacing));
                        }
                    }

                    if (e > best)
                    {
                        best = e;
                        bestN = n0 + dn;
                        bestDf = df;
                    }
                }
            }

            // Soft bits from the tone amplitudes, max-log over the Gray code.
            var llr = new float[Ft8Codec.CodeBits];
            Span<double> a = stackalloc double[8];
            var tones = p.ToneCount;
            var bits = p.BitsPerSymbol;
            for (var d = 0; d < p.DataSymbols; d++)
            {
                var at = bestN + (p.DataSymbolIndex(d) * _sps);
                for (var t = 0; t < tones; t++)
                {
                    a[t] = 10 * Math.Log10(ToneEnergy(z, at, tone0 + bestDf + (t * spacing)) + 1e-20);
                }

                for (var bit = 0; bit < bits; bit++)
                {
                    double one = double.MinValue, zero = double.MinValue;
                    for (var v = 0; v < tones; v++)
                    {
                        var x = a[p.Gray[v]];
                        if (((v >> (bits - 1 - bit)) & 1) != 0)
                        {
                            one = Math.Max(one, x);
                        }
                        else
                        {
                            zero = Math.Max(zero, x);
                        }
                    }

                    llr[(bits * d) + bit] = (float)(one - zero);
                }
            }

            var payload = DecodeLlr(llr, p);
            if (payload is not null)
            {
                hz = coarseHz + bestDf;
                start = bestN / _outRate;
            }

            return payload;
        }

        /// <summary>|DFT|² of one symbol at a frequency of the baseband; 0 outside the samples.</summary>
        private double ToneEnergy(Complex[] z, int at, double hz)
        {
            if (at < 0 || at + _sps > z.Length)
            {
                return 0;
            }

            var (stepSin, stepCos) = Math.SinCos(-2 * Math.PI * hz / _outRate);
            double re = 0, im = 0, cos = 1, sin = 0;
            for (var k = 0; k < _sps; k++)
            {
                var v = z[at + k];
                re += (v.Real * cos) - (v.Imaginary * sin);
                im += (v.Real * sin) + (v.Imaginary * cos);
                var c = (cos * stepCos) - (sin * stepSin);
                sin = (sin * stepCos) + (cos * stepSin);
                cos = c;
            }

            return (re * re) + (im * im);
        }

        /// <summary>The slot moved down by about <paramref name="centreHz"/> at the low rate; returns the exact shift.</summary>
        private (Complex[] Z, double ShiftHz) Baseband(double centreHz)
        {
            if (_spectrum is null)
            {
                var data = new float[2 * _n];
                var src = _source.Span;
                for (var i = 0; i < src.Length; i++)
                {
                    data[2 * i] = (float)src[i].Real;
                    data[(2 * i) + 1] = (float)src[i].Imaginary;
                }

                new Fft(_n).Forward(data);
                _spectrum = data;
                _small = new Fft(_m);
            }

            var binHz = _rate / _n;
            var c = (int)Math.Round(centreHz / binHz);
            var work = new float[2 * _m];
            for (var j = -_m / 2; j < _m / 2; j++)
            {
                var src = ((c + j) % _n + _n) % _n;
                var dst = (j + _m) % _m;

                // Conjugated, for the inverse transform by a forward one.
                work[2 * dst] = _spectrum[2 * src];
                work[(2 * dst) + 1] = -_spectrum[(2 * src) + 1];
            }

            _small!.Forward(work);
            var z = new Complex[_m];
            for (var i = 0; i < _m; i++)
            {
                z[i] = new Complex(work[2 * i], -work[(2 * i) + 1]);
            }

            return (z, c * binHz);
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var a = values.ToArray();
        if (a.Length == 0)
        {
            return 0;
        }

        Array.Sort(a);
        return a[a.Length / 2];
    }

    /// <summary>A DFT of any length through a power-of-two FFT (Bluestein's chirp-z).</summary>
    private sealed class Bluestein
    {
        private readonly int _n;
        private readonly int _m;
        private readonly Fft _fft;
        private readonly Complex[] _chirp;
        private readonly float[] _kernel;
        private readonly float[] _work;

        public Bluestein(int n)
        {
            _n = n;
            _m = (int)BitOperations.RoundUpToPowerOf2((uint)((2 * n) - 1));
            _fft = new Fft(_m);
            _chirp = new Complex[n];
            for (var k = 0; k < n; k++)
            {
                var angle = -Math.PI * ((long)k * k % (2L * n)) / n;
                _chirp[k] = Complex.FromPolarCoordinates(1, angle);
            }

            _kernel = new float[2 * _m];
            for (var k = 0; k < n; k++)
            {
                var c = Complex.Conjugate(_chirp[k]);
                _kernel[2 * k] = (float)c.Real;
                _kernel[(2 * k) + 1] = (float)c.Imaginary;
                if (k > 0)
                {
                    _kernel[2 * (_m - k)] = (float)c.Real;
                    _kernel[(2 * (_m - k)) + 1] = (float)c.Imaginary;
                }
            }

            _fft.Forward(_kernel);
            _work = new float[2 * _m];
        }

        public void Forward(Complex[] x)
        {
            Array.Clear(_work);
            for (var k = 0; k < _n; k++)
            {
                var v = x[k] * _chirp[k];
                _work[2 * k] = (float)v.Real;
                _work[(2 * k) + 1] = (float)v.Imaginary;
            }

            _fft.Forward(_work);
            for (var i = 0; i < _m; i++)
            {
                float ar = _work[2 * i], ai = _work[(2 * i) + 1], br = _kernel[2 * i], bi = _kernel[(2 * i) + 1];

                // Multiply, and conjugate for the inverse transform by a forward one.
                _work[2 * i] = (ar * br) - (ai * bi);
                _work[(2 * i) + 1] = -((ar * bi) + (ai * br));
            }

            _fft.Forward(_work);
            for (var k = 0; k < _n; k++)
            {
                var conv = new Complex(_work[2 * k], -_work[(2 * k) + 1]) / _m;
                x[k] = conv * _chirp[k];
            }
        }
    }
}
