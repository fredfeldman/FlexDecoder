using System.Numerics;
using System.Runtime.InteropServices;

namespace FlexDecoder.Modes.Stanag;

/// <summary>The 3G burst waveforms this receiver follows (BW2's spreading generator is not decoded).</summary>
internal enum Ale3GWave
{
    /// <summary>Link set-up PDUs (C.5.1.3).</summary>
    Bw0,

    /// <summary>Traffic management, HDL_ACK and HDL_EOM PDUs (C.5.1.4).</summary>
    Bw1,

    /// <summary>LDL data (C.5.1.6).</summary>
    Bw3,

    /// <summary>LDL_ACK and LDL_EOM (C.5.1.7).</summary>
    Bw4,
}

/// <summary>
/// A decoded burst: its waveform, PDU, SNR, carrier offset and the sample (at 9600 Hz) where its
/// preamble (BW4: its data) began; for BW3 also which encoded block (forward transmission count
/// mod 2) it carried.
/// </summary>
internal sealed record Ale3GBurst(Ale3GWave Wave, Ale3GPdu Pdu, double SnrDb, double FrequencyHz, long Sample, int CodedBlock = 0);

/// <summary>
/// 3G ALE burst receiver on matched-filtered baseband at 4 samples a symbol.
/// <list type="number">
/// <item>Search: each waveform's known symbols (the BW0, BW1 and BW3 preambles; for BW4, which has
/// none, the first half of each of its four data sequences) correlated in 16-symbol pieces, at six
/// trial offsets 50 Hz apart, whose consecutive products are summed (±150 Hz); the carrier refined
/// from the channel fitted to each half.</item>
/// <item>Data (BW0, BW1, BW3): each Walsh block is the one of its 16 sequences that best matches the
/// channel (8 symbol-spaced taps, refitted before every block to the 192 symbols already known or
/// decided). BW0 and BW1 then deinterleave max-log soft bits for a tail-biting Viterbi decoder and
/// the PDU's CRC, the re-encoded bits also having to agree with the received ones. BW3 sends one
/// of the two coded streams alone, so its bits are the stream's inverse, the packet's CRC-32
/// picking the stream; only 64-byte packets are decoded (see <see cref="Ale3G.Bw3DecodedSize"/>),
/// others behind a clear preamble reported undecoded.</item>
/// <item>BW4: the data sequence whose fitted channel leaves the least residual.</item>
/// </list>
/// </summary>
internal sealed class Ale3GReceiver
{
    public const int Sps = 4;
    public const double Rate = Ale3G.SymbolRate * Sps;

    private const int Pre = 2;
    private const int Post = 5;
    private const int Taps = Pre + Post + 1;
    private const int Chunk = 16;
    private static readonly double[] TrialHz = [-125, -75, -25, 25, 75, 125];
    private const int Window = Ale3G.PreambleSymbols * Sps;
    private const int Bw4Known = 640;
    private const int Bw4Symbols = 1280;
    private const double DetectThreshold = 0.1;
    private const double Bw3MinSnrDb = 0;
    private const double Bw4MinMargin = 0.15;
    private const double MaxDisagreementFraction = 14.0 / 52;

    private static readonly Detector[] Detectors =
    [
        new(Ale3GWave.Bw0, 0, Points(Ale3G.Preamble)),
        new(Ale3GWave.Bw1, 0, Points(Ale3G.Bw1Preamble)),
        new(Ale3GWave.Bw3, 0, Points(Ale3G.Bw3Preamble)),
        .. Enumerable.Range(0, 4).Select(v => new Detector(Ale3GWave.Bw4, v, Points(Ale3GEncoder.Bw4Data(v)))),
    ];

    private static readonly int MaxKnown = Detectors.Max(d => d.Searched);

    /// <summary>For each trial offset, its turn over 4, 8 and 12 symbols.</summary>
    private static readonly (Complex, Complex, Complex)[] TrialTurns =
        [.. TrialHz.Select(f => Complex.FromPolarCoordinates(1, -2 * Math.PI * f * 4 / Ale3G.SymbolRate)).Select(r => (r, r * r, r * r * r))];

    private static readonly Complex[] Bw4PnConjugate = [.. Ale3G.Bw4Pn.Take(Bw4Known).Select(n => Complex.Conjugate(Ale3G.Point(n)))];

    /// <summary>BW4 value v's quarter pattern (table C-XVIII) as signs: tribit 4 is −1.</summary>
    private static readonly double[][] Bw4Signs = [.. Enumerable.Range(0, 4).Select(v => Ale3G.Walsh(v)[..4].Select(w => w == 0 ? 1.0 : -1.0).ToArray())];

    private static readonly Complex[][][] Bw0Candidates = BuildCandidates(13, 64, Ale3G.Pn);
    private static readonly Complex[][][] Bw1Candidates = BuildCandidates(36, 64, Ale3G.Pn);
    private static readonly Complex[][][] Bw3Candidates = BuildCandidates(2, 16, Ale3G.Bw3Pn);

    private readonly List<Complex> _buffer = [];
    private long _base;
    private long _searchFrom;
    private Pending? _pending;

    public long SamplesIn => _base + _buffer.Count;

    /// <summary>The last burst's SNR (NaN before one).</summary>
    public double SnrDb { get; private set; } = double.NaN;

    public List<Ale3GBurst> Process(ReadOnlySpan<Complex> samples)
    {
        foreach (var s in samples)
        {
            _buffer.Add(s);
        }

        var bursts = new List<Ale3GBurst>();
        while (Step(bursts))
        {
        }

        var keep = _pending is { } p ? p.At : _searchFrom;
        var drop = (int)Math.Min(Math.Max(0, keep - (64 * Sps) - _base), _buffer.Count);
        if (drop > 0)
        {
            _buffer.RemoveRange(0, drop);
            _base += drop;
        }

        return bursts;
    }

    private long End => _base + _buffer.Count;

    private Complex At(long i) => i >= _base && i < End ? _buffer[(int)(i - _base)] : Complex.Zero;

    private static Complex[] Points(IEnumerable<int> symbols) => [.. symbols.Select(Ale3G.Point)];

    /// <summary>For each block (the PN pattern repeats after <paramref name="blocks"/>) and Walsh value, its symbols after PN spreading.</summary>
    private static Complex[][][] BuildCandidates(int blocks, int length, IReadOnlyList<int> pn)
    {
        var c = new Complex[blocks][][];
        for (var block = 0; block < blocks; block++)
        {
            c[block] = new Complex[16][];
            for (var v = 0; v < 16; v++)
            {
                var w = Ale3G.Walsh(v);
                c[block][v] = [.. Enumerable.Range(0, length).Select(i => Ale3G.Point((w[i % 16] + pn[((length * block) + i) % pn.Count]) % 8))];
            }
        }

        return c;
    }

    private static int Symbols(Ale3GWave wave) => wave switch
    {
        Ale3GWave.Bw0 => Ale3G.PreambleSymbols + Ale3G.DataSymbols,
        Ale3GWave.Bw1 => Ale3G.Bw1Preamble.Count + (36 * 64),
        Ale3GWave.Bw3 => Ale3G.Bw3Preamble.Count + (32 * Ale3G.Bw3DecodedSize) + 256,
        _ => Bw4Symbols,
    };

    private bool Step(List<Ale3GBurst> bursts)
    {
        if (_pending is { } p)
        {
            return Continue(p, bursts);
        }

        _searchFrom = Math.Max(_searchFrom, _base + (Pre * Sps));
        if (End < _searchFrom + Window + (MaxKnown * Sps) + (16 * Sps))
        {
            return false;
        }

        var best = -1.0;
        var bestAt = _searchFrom;
        var bestHz = 0.0;
        var index = -1;
        Span<double> metric = stackalloc double[Detectors.Length];
        Span<double> offset = stackalloc double[Detectors.Length];
        for (var t = _searchFrom; t < _searchFrom + Window; t += 2)
        {
            Score(t, metric, offset);
            for (var d = 0; d < Detectors.Length; d++)
            {
                if (metric[d] > best)
                {
                    (best, bestAt, bestHz, index) = (metric[d], t, offset[d], d);
                }
            }
        }

        // A peak at the window's very end may be the slope of one in the next window: look again there.
        if (best >= DetectThreshold && bestAt >= _searchFrom + Window - (2 * Sps))
        {
            _searchFrom = bestAt - (2 * Sps);
            return true;
        }

        if (best < DetectThreshold)
        {
            _searchFrom += Window;
            return true;
        }

        // The search steps two samples; the peak may be on the one between.
        var found = Detectors[index];
        foreach (var t in (long[])[bestAt - 1, bestAt + 1])
        {
            Score(t, metric, offset);
            if (metric[index] > best)
            {
                (best, bestAt, bestHz) = (metric[index], t, offset[index]);
            }
        }

        // BW3's data may run for seconds: wait for it only behind a preamble clear enough to decode.
        if (found.Wave == Ale3GWave.Bw3
            && (Acquire(bestAt, bestHz, [.. found.Known.Select(k => (Complex?)k)], found.Known.Length) is not { } acquired || acquired.SnrDb < Bw3MinSnrDb))
        {
            _searchFrom = bestAt + (Chunk * Sps);
            return true;
        }

        _pending = new Pending(found, bestAt, bestHz);
        return true;
    }

    private bool Continue(Pending p, List<Ale3GBurst> bursts)
    {
        var symbols = Symbols(p.Detector.Wave);
        if (End < p.At + ((symbols + Post + 16) * Sps))
        {
            return false;
        }

        var burst = p.Detector.Wave switch
        {
            Ale3GWave.Bw0 => DecodeBw0(p.At, p.Hz),
            Ale3GWave.Bw1 => DecodeBw1(p.At, p.Hz),
            Ale3GWave.Bw3 => DecodeBw3(p.At, p.Hz),
            _ => DecodeBw4(p.At, p.Hz, p.Detector.Value),
        };

        _pending = null;
        if (burst is not null)
        {
            SnrDb = burst.SnrDb;
            bursts.Add(burst);
            _searchFrom = p.At + ((symbols - 16) * Sps);
        }
        else
        {
            _searchFrom = p.At + (Chunk * Sps);
        }

        return true;
    }

    /// <summary>
    /// Every detector's metric and carrier offset for a burst starting at <paramref name="t"/>:
    /// the received symbols and their energies are read once and shared, and BW4's four
    /// sequences, which differ only in the signs of their 4-symbol quarters, share their PN products.
    /// </summary>
    private void Score(long t, Span<double> metric, Span<double> hz)
    {
        var buffer = CollectionsMarshal.AsSpan(_buffer);
        Span<Complex> y = stackalloc Complex[MaxKnown];
        Span<double> energy = stackalloc double[MaxKnown / Chunk];
        energy.Clear();
        for (var n = 0; n < MaxKnown; n++)
        {
            var i = t + (n * Sps) - _base;
            var v = i >= 0 && i < buffer.Length ? buffer[(int)i] : Complex.Zero;
            y[n] = v;
            energy[n / Chunk] += (v.Real * v.Real) + (v.Imaginary * v.Imaginary);
        }

        Span<Complex> c = stackalloc Complex[MaxKnown / 4];
        var d = 0;
        for (; d < Detectors.Length && Detectors[d].Wave != Ale3GWave.Bw4; d++)
        {
            var known = Detectors[d].Known;
            var pieces = known.Length / 4;
            for (var k = 0; k < pieces; k++)
            {
                var n = 4 * k;
                c[k] = (y[n] * Complex.Conjugate(known[n])) + (y[n + 1] * Complex.Conjugate(known[n + 1]))
                    + (y[n + 2] * Complex.Conjugate(known[n + 2])) + (y[n + 3] * Complex.Conjugate(known[n + 3]));
            }

            metric[d] = Combine(c[..pieces], energy[..(known.Length / Chunk)], out hz[d]);
        }

        Span<Complex> u = stackalloc Complex[Bw4Known];
        for (var n = 0; n < Bw4Known; n++)
        {
            u[n] = y[n] * Bw4PnConjugate[n];
        }

        for (; d < Detectors.Length; d++)
        {
            var s = Bw4Signs[Detectors[d].Value];
            for (var k = 0; k < Bw4Known / 4; k++)
            {
                var n = 4 * k;
                c[k] = (s[0] * u[n]) + (s[1] * u[n + 1]) + (s[2] * u[n + 2]) + (s[3] * u[n + 3]);
            }

            metric[d] = Combine(c[..(Bw4Known / 4)], energy[..(Bw4Known / Chunk)], out hz[d]);
        }
    }

    /// <summary>
    /// 4-symbol correlations combined, for each trial offset, coherently into 16-symbol pieces
    /// (turned within each piece by the trial) whose consecutive products are summed.
    /// </summary>
    private static double Combine(ReadOnlySpan<Complex> c, ReadOnlySpan<double> energy, out double hz)
    {
        // Measured against what the pieces would give fully matched, at their mean energy.
        var total = 0.0;
        foreach (var e in energy)
        {
            total += e;
        }

        var scale = (energy.Length - 1) * Chunk * total / energy.Length;

        hz = 0;
        var best = 0.0;
        for (var trial = 0; trial < TrialHz.Length; trial++)
        {
            var (r1, r2, r3) = TrialTurns[trial];
            var d = Complex.Zero;
            var previous = Complex.Zero;
            for (var m = 0; m < c.Length / 4; m++)
            {
                var piece = c[4 * m] + (c[(4 * m) + 1] * r1) + (c[(4 * m) + 2] * r2) + (c[(4 * m) + 3] * r3);
                if (m > 0)
                {
                    d += piece * Complex.Conjugate(previous);
                }

                previous = piece;
            }

            if (d.Magnitude > best)
            {
                best = d.Magnitude;
                // The pieces themselves are not turned against each other: their products carry the
                // whole offset, ambiguous by 150 Hz, resolved by the trial nearest to it.
                var expected = 2 * Math.PI * TrialHz[trial] * Chunk / Ale3G.SymbolRate;
                var residual = Math.IEEERemainder(d.Phase - expected, 2 * Math.PI);
                hz = TrialHz[trial] + (residual * Ale3G.SymbolRate / (2 * Math.PI * Chunk));
            }
        }

        return scale <= 0 ? 0 : best / scale;
    }

    /// <summary>Symbols [from, from + count) of the burst at <paramref name="t"/>, turned back by <paramref name="hz"/>.</summary>
    private Received Receive(long t, double hz, int from, int count)
    {
        var z = new Complex[count];
        for (var i = 0; i < count; i++)
        {
            var n = from + i;
            z[i] = At(t + (n * Sps)) * Complex.FromPolarCoordinates(1, -2 * Math.PI * hz * n / Ale3G.SymbolRate);
        }

        return new Received(z, from);
    }

    /// <summary>
    /// The carrier refined from the channels fitted to the known symbols' halves (two passes),
    /// and the channel and SNR over all of them; null if a fit fails.
    /// </summary>
    private (double Hz, Complex[] H, double Noise, double SnrDb)? Acquire(long t, double hz, Complex?[] x, int known)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var z = Receive(t, hz, 0, known + Post);
            var h0 = Fit(z, x, Post, known / 2);
            var h1 = Fit(z, x, known / 2, known - Pre);
            if (h0 is null || h1 is null)
            {
                return null;
            }

            var p = Complex.Zero;
            for (var k = 0; k < Taps; k++)
            {
                p += h1.Value.H[k] * Complex.Conjugate(h0.Value.H[k]);
            }

            hz += p.Phase * Ale3G.SymbolRate / (2 * Math.PI * (known / 2));
        }

        if (Fit(Receive(t, hz, 0, known + Post), x, Post, known - Pre) is not { } first)
        {
            return null;
        }

        var noise = Math.Max(first.Noise, 1e-9);
        var signal = 0.0;
        foreach (var tap in first.H)
        {
            signal += (tap.Real * tap.Real) + (tap.Imaginary * tap.Imaginary);
        }

        return (hz, first.H, noise, 10 * Math.Log10(Math.Max(signal, 1e-12) / noise));
    }

    /// <summary>
    /// Demodulates the Walsh blocks after the preamble: each block's decided value and its 4
    /// max-log soft bits (first fetched first, positive = 0).
    /// </summary>
    private (float[] Soft, int[] Values, double Hz, double SnrDb)? Walsh(long t, double hz, IReadOnlyList<int> preamble, int length, int blocks, Complex[][][] candidates)
    {
        var known = preamble.Count;
        var x = new Complex?[known + (length * blocks)];
        for (var n = 0; n < known; n++)
        {
            x[n] = Ale3G.Point(preamble[n]);
        }

        if (Acquire(t, hz, x, known) is not { } acquired)
        {
            return null;
        }

        hz = acquired.Hz;
        var noise = acquired.Noise;
        var soft = new float[4 * blocks];
        var values = new int[blocks];
        Span<double> metric = stackalloc double[16];
        var previousH = acquired.H;
        for (var block = 0; block < blocks; block++)
        {
            var n0 = known + (length * block);
            var z = Receive(t, hz, n0 - 192, 192 + length);
            if (Fit(z, x, n0 - 192, n0 - Pre) is not { } fit)
            {
                return null;
            }

            var h = fit.H;

            // Follow the carrier from one block's channel to the next.
            var step = Complex.Zero;
            for (var k = 0; k < Taps; k++)
            {
                step += h[k] * Complex.Conjugate(previousH[k]);
            }

            if (block > 0)
            {
                // A fifth of the step per 64 symbols: the fit lags a third of its 192 symbols
                // behind, so shorter blocks take proportionally less or the loop rings.
                var dHz = 0.2 * (length / 64.0) * step.Phase * Ale3G.SymbolRate / (2 * Math.PI * length);
                hz += dHz;
                z = Receive(t, hz, n0 - 192, 192 + length);
                var turn = Complex.FromPolarCoordinates(1, -2 * Math.PI * dHz * n0 / Ale3G.SymbolRate);
                h = [.. h.Select(v => v * turn)];
            }

            // The next block's channel is fitted with the carrier as it now stands: compare it with
            // this one turned the same way, or the turn itself would read as drift.
            previousH = h;

            var set = candidates[block % candidates.Length];
            for (var v = 0; v < 16; v++)
            {
                var candidate = set[v];
                var sum = 0.0;
                for (var n = n0; n < n0 + length - Pre; n++)
                {
                    var y = Complex.Zero;
                    for (var d = -Pre; d <= Post; d++)
                    {
                        var m = n - d;
                        if (m >= n0)
                        {
                            y += h[d + Pre] * candidate[m - n0];
                        }
                        else if (x[m] is { } decided)
                        {
                            y += h[d + Pre] * decided;
                        }
                    }

                    var e = z[n] - y;
                    sum += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
                }

                metric[v] = sum;
            }

            var bestV = 0;
            for (var v = 1; v < 16; v++)
            {
                if (metric[v] < metric[bestV])
                {
                    bestV = v;
                }
            }

            values[block] = bestV;

            for (var k = 0; k < 4; k++)
            {
                double m0 = double.MaxValue, m1 = double.MaxValue;
                for (var v = 0; v < 16; v++)
                {
                    if (((v >> (3 - k)) & 1) == 0)
                    {
                        m0 = Math.Min(m0, metric[v]);
                    }
                    else
                    {
                        m1 = Math.Min(m1, metric[v]);
                    }
                }

                soft[(4 * block) + k] = (float)Math.Clamp((m1 - m0) / noise, -200, 200);
            }

            for (var i = 0; i < length; i++)
            {
                x[n0 + i] = set[bestV][i];
            }
        }

        return (soft, values, hz, acquired.SnrDb);
    }

    /// <summary>Soft bits put back in coded order: fetched position f carried coded bit order[f].</summary>
    private static float[] Deinterleave(float[] soft, int[] order)
    {
        var coded = new float[soft.Length];
        for (var f = 0; f < soft.Length; f++)
        {
            coded[order[f]] = soft[f];
        }

        return coded;
    }

    private static int Disagreements(float[] coded, byte[] recoded)
    {
        var disagree = 0;
        for (var i = 0; i < coded.Length; i++)
        {
            disagree += (coded[i] < 0 ? 1 : 0) != recoded[i] ? 1 : 0;
        }

        return disagree;
    }

    private Ale3GBurst? DecodeBw0(long t, double hz)
    {
        if (Walsh(t, hz, Ale3G.Preamble, 64, 13, Bw0Candidates) is not { } w)
        {
            return null;
        }

        var coded = Deinterleave(w.Soft, Ale3G.InterleaverOrder);
        var payload = TailBitingViterbi.Decode(coded);
        if (Disagreements(coded, Ale3GEncoder.Encode(payload)) > MaxDisagreementFraction * coded.Length || Ale3GPdu.Read(payload) is not { } pdu)
        {
            return null;
        }

        return new Ale3GBurst(Ale3GWave.Bw0, pdu, w.SnrDb, w.Hz, t);
    }

    private Ale3GBurst? DecodeBw1(long t, double hz)
    {
        if (Walsh(t, hz, Ale3G.Bw1Preamble, 64, 36, Bw1Candidates) is not { } w)
        {
            return null;
        }

        var coded = Deinterleave(w.Soft, Ale3G.Bw1InterleaverOrder);
        var payload = Ale3GCodes.DecodeTailBiting(coded, Ale3G.Bw1Code);
        if (Disagreements(coded, Ale3GCodes.EncodeTailBiting(payload, Ale3G.Bw1Code)) > MaxDisagreementFraction * coded.Length
            || Ale3GBw1.Read(payload) is not { } pdu)
        {
            return null;
        }

        return new Ale3GBurst(Ale3GWave.Bw1, pdu, w.SnrDb, w.Hz, t);
    }

    /// <summary>
    /// A BW3 burst behind a clear preamble: its 64-byte packet, or reported undecoded (a larger
    /// packet, whose interleaver table C-XVI does not define, or one received with errors).
    /// </summary>
    private Ale3GBurst? DecodeBw3(long t, double hz)
    {
        const int n = Ale3G.Bw3DecodedSize;
        var blocks = (2 * n) + 16;
        if (Walsh(t, hz, Ale3G.Bw3Preamble, 16, blocks, Bw3Candidates) is not { } w)
        {
            return null;
        }

        var order = Ale3G.Bw3InterleaverOrder(n);
        var chips = new byte[4 * blocks];
        for (var f = 0; f < chips.Length; f++)
        {
            chips[order[f]] = (byte)((w.Values[f / 4] >> (3 - (f % 4))) & 1);
        }

        for (var stream = 0; stream < 2; stream++)
        {
            var bits = Ale3GCodes.Invert(chips, Ale3G.Bw0Code[stream]);
            if (Ale3GLdlData.Read(bits, n) is { } packet)
            {
                return new Ale3GBurst(Ale3GWave.Bw3, packet, w.SnrDb, w.Hz, t, stream);
            }
        }

        return new Ale3GBurst(Ale3GWave.Bw3, new Ale3GLdlUndecoded(), w.SnrDb, w.Hz, t);
    }

    private Ale3GBurst? DecodeBw4(long t, double hz, int value)
    {
        static Complex?[] Known(int v) => [.. Detectors.First(d => d.Wave == Ale3GWave.Bw4 && d.Value == v).Known.Select(c => (Complex?)c)];

        if (Acquire(t, hz, Known(value), Bw4Symbols) is not { } acquired)
        {
            return null;
        }

        var z = Receive(t, acquired.Hz, 0, Bw4Symbols + Post);
        var best = -1;
        var bestNoise = double.MaxValue;
        var secondNoise = double.MaxValue;
        for (var v = 0; v < 4; v++)
        {
            if (Fit(z, Known(v), Post, Bw4Symbols - Pre) is { } fit)
            {
                if (fit.Noise < bestNoise)
                {
                    (best, bestNoise, secondNoise) = (v, fit.Noise, bestNoise);
                }
                else
                {
                    secondNoise = Math.Min(secondNoise, fit.Noise);
                }
            }
        }

        // The other three sequences are orthogonal to the one sent: their residual holds the signal too.
        return best < 0 || secondNoise < bestNoise * (1 + Bw4MinMargin) ? null : new Ale3GBurst(Ale3GWave.Bw4, new Ale3GLdlAck((best & 2) != 0, (best & 1) != 0), acquired.SnrDb, acquired.Hz, t);
    }

    /// <summary>A constant channel fitted to the rows [from, to) whose symbols are all known; null if too few.</summary>
    private static (Complex[] H, double Noise)? Fit(Received z, Complex?[] x, int from, int to)
    {
        var rows = new List<Complex[]>();
        var y = new List<Complex>();
        var first = Math.Max(Math.Max(from, Post), z.From);
        var last = Math.Min(Math.Min(to, x.Length - Pre), z.From + z.Z.Length);
        for (var n = first; n < last; n++)
        {
            var row = new Complex[Taps];
            var ok = true;
            for (var d = -Pre; d <= Post && ok; d++)
            {
                if (x[n - d] is { } v)
                {
                    row[d + Pre] = v;
                }
                else
                {
                    ok = false;
                }
            }

            if (ok)
            {
                rows.Add(row);
                y.Add(z[n]);
            }
        }

        if (rows.Count <= 2 * Taps || ComplexSolver.LeastSquares(rows, y) is not { } fit)
        {
            return null;
        }

        return (fit.X, fit.Residual / (rows.Count - Taps));
    }

    private sealed record Detector(Ale3GWave Wave, int Value, Complex[] Known)
    {
        /// <summary>Symbols the search correlates: the preamble, or BW4's first half.</summary>
        public int Searched => Wave == Ale3GWave.Bw4 ? Bw4Known : Known.Length;
    }

    private sealed record Pending(Detector Detector, long At, double Hz);

    /// <summary>Received symbols from symbol <see cref="From"/> on.</summary>
    private sealed record Received(Complex[] Z, int From)
    {
        public Complex this[int n] => Z[n - From];
    }
}
