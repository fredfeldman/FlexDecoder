using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>What the receiver found: a preamble, a frame's soft bits, or the end of the signal.</summary>
internal abstract record MilStd110AEvent;

/// <summary>A preamble: the rate it announced (short also stands for the zero setting) and the segments seen.</summary>
internal sealed record MilStd110APreamble(MilStd110AMode Mode, int D1, int D2, int SegmentsLeft, double FrequencyHz) : MilStd110AEvent;

/// <summary>A preamble whose D1/D2 this decoder does not decode (2400 bps secure voice, reserved values).</summary>
internal sealed record MilStd110AUnsupported(int D1, int D2) : MilStd110AEvent;

/// <summary>Soft channel bits (positive = 0) of one frame's unknown symbols, in transmission order.</summary>
internal sealed record MilStd110ASoft(float[] Bits, double SnrDb) : MilStd110AEvent;

/// <summary>The signal was lost (or ended).</summary>
internal sealed record MilStd110ALost : MilStd110AEvent;

/// <summary>
/// MIL-STD-188-110A serial-tone receiver on matched-filtered baseband at 4 samples a symbol.
/// <list type="number">
/// <item>Search: each preamble segment opens with 288 known symbols (channel symbols 0 1 3 0 1 3
/// 1 2 0); they are correlated in 8-symbol pieces whose consecutive products are summed
/// (±150 Hz). At the best point the channel is fitted to them and D1, D2 and the count read
/// symbol by symbol: valid values place the start of the data exactly.</item>
/// <item>Data: per frame, a channel of 8 symbol-spaced taps varying linearly, fitted by least
/// squares to the probes and the symbols already decided; the frame's unknown symbols estimated
/// jointly (block MMSE) between the probes either side, then decided and used as reference for
/// the next fit. At 75 bps (no probes) each 32-symbol set is the one of its four patterns that
/// best matches the channel.</item>
/// <item>Tracking: carrier from the channel's phase across each frame, timing from its energy
/// centre; probes that fit badly for several frames running lose the signal.</item>
/// </list>
/// </summary>
internal sealed class MilStd110AReceiver
{
    public const int Sps = 4;
    public const double Rate = MilStd110A.SymbolRate * Sps;

    private const int Pre = 2;
    private const int Post = 5;
    private const int Taps = Pre + Post + 1;
    private const int Known = 9 * 32;
    private const int Chunk = 8;
    private const int SegmentSamples = MilStd110A.SegmentSymbols * Sps;
    private const double DetectThreshold = 0.35;
    private const double FitThreshold = 0.2;
    private const int LostAfter = 6;

    private static readonly Complex[] PreambleKnown = BuildPreambleKnown();

    private readonly List<Complex> _buffer = [];
    private long _base;
    private long _searchFrom;
    private double _frequencyHz;

    // Data phase.
    private MilStd110AMode? _mode;
    private long _dataSample;           // sample of data symbol 0
    private long _next;                 // next frame's first data symbol
    private int _badFrames;
    private readonly Dictionary<long, Complex> _reference = []; // known or decided symbols by data index (negative: preamble tail)
    private int[][] _demap = [];
    private Complex[]? _previousTaps;   // 75 bps: the last set's channel, for the carrier
    private double _previousHz;         // the carrier it was measured with

    public bool Locked => _mode is not null;

    public double SnrDb { get; private set; } = double.NaN;

    public double FrequencyHz => _frequencyHz;

    public long SamplesIn => _base + _buffer.Count;

    public List<MilStd110AEvent> Process(ReadOnlySpan<Complex> samples)
    {
        foreach (var s in samples)
        {
            _buffer.Add(s);
        }

        var events = new List<MilStd110AEvent>();
        while (_mode is null ? Search(events) : Frame(events))
        {
        }

        var keep = (_mode is null ? _searchFrom : SampleOf(_next - (3 * 64))) - (32 * Sps);
        var drop = (int)Math.Min(Math.Max(0, keep - _base), _buffer.Count);
        if (drop > 0)
        {
            _buffer.RemoveRange(0, drop);
            _base += drop;
        }

        return events;
    }

    /// <summary>The signal ended: drop back to searching.</summary>
    public void Reset()
    {
        _mode = null;
        _reference.Clear();
        _searchFrom = Math.Max(_searchFrom, SampleOf(_next));
        SnrDb = double.NaN;
    }

    private long End => _base + _buffer.Count;

    private Complex At(long i) => i >= _base && i < End ? _buffer[(int)(i - _base)] : Complex.Zero;

    private Complex Derotated(long i) => At(i) * Complex.FromPolarCoordinates(1, -2 * Math.PI * _frequencyHz * i / Rate);

    private long SampleOf(long n) => _dataSample + (n * Sps);

    private static Complex[] BuildPreambleKnown()
    {
        var x = new Complex[Known];
        for (var i = 0; i < Known; i++)
        {
            var t = MilStd110A.PreambleSymbol(MilStd110A.SegmentStart[i / 32])[i % 32];
            x[i] = Stanag4285.Point((t + MilStd110A.SyncScrambler[i % 32]) % 8);
        }

        return x;
    }

    /// <summary>The 32 symbols for preamble channel symbol <paramref name="value"/>, scrambled.</summary>
    private static Complex[] PreambleSymbol(int value) =>
        [.. MilStd110A.PreambleSymbol(value).Select((t, i) => Stanag4285.Point((t + MilStd110A.SyncScrambler[i]) % 8))];

    private bool Search(List<MilStd110AEvent> events)
    {
        _searchFrom = Math.Max(_searchFrom, _base);
        if (End < _searchFrom + (2 * SegmentSamples) + Sps)
        {
            return false;
        }

        var best = -1.0;
        var bestAt = _searchFrom;
        var bestHz = 0.0;
        for (var t = _searchFrom; t < _searchFrom + SegmentSamples; t++)
        {
            var m = Metric(t, out var hz);
            if (m > best)
            {
                (best, bestAt, bestHz) = (m, t, hz);
            }
        }

        _searchFrom += SegmentSamples;
        if (best < DetectThreshold)
        {
            return true;
        }

        _frequencyHz = bestHz;
        if (!ReadSegment(bestAt, out var d1, out var d2, out var count))
        {
            return true;
        }

        if (MilStd110A.FromDesignators(d1, d2) is not { } mode)
        {
            events.Add(new MilStd110AUnsupported(d1, d2));
            _searchFrom = bestAt + ((count + 1) * (long)SegmentSamples);
            return true;
        }

        _mode = mode;
        _demap = MilStd110A.Demap(mode.BitsPerSymbol);
        _dataSample = bestAt + ((count + 1) * (long)SegmentSamples);
        _next = 0;
        _badFrames = 0;
        _previousTaps = null;
        _reference.Clear();

        // The preamble's last channel symbol (0) is known: reference for the first frame.
        var last = PreambleSymbol(0);
        for (var i = 0; i < 32; i++)
        {
            _reference[i - 32] = last[i];
        }

        events.Add(new MilStd110APreamble(mode, d1, d2, count, _frequencyHz));
        return true;
    }

    private double Metric(long t, out double hz)
    {
        var d = Complex.Zero;
        var previous = Complex.Zero;
        var energy = 0.0;
        for (var k = 0; k < Known / Chunk; k++)
        {
            var c = Complex.Zero;
            for (var j = 0; j < Chunk; j++)
            {
                var n = (k * Chunk) + j;
                var y = At(t + (n * Sps));
                energy += (y.Real * y.Real) + (y.Imaginary * y.Imaginary);
                c += y * Complex.Conjugate(PreambleKnown[n]);
            }

            if (k > 0)
            {
                d += c * Complex.Conjugate(previous);
            }

            previous = c;
        }

        hz = d.Phase * MilStd110A.SymbolRate / (2 * Math.PI * Chunk);
        var pieces = (Known / Chunk) - 1;
        return energy <= 0 ? 0 : d.Magnitude * Known / (pieces * Chunk * Chunk * energy);
    }

    /// <summary>Reads D1, D2 and the count of the segment starting at sample <paramref name="t"/>, refining the carrier.</summary>
    private bool ReadSegment(long t, out int d1, out int d2, out int count)
    {
        d1 = d2 = count = -1;
        Complex[] Received(int from, int length) =>
            [.. Enumerable.Range(from, length).Select(n => Derotated(t + (n * Sps)))];

        // Refine the carrier from the phase between the halves of the known part.
        for (var pass = 0; pass < 2; pass++)
        {
            var z = Received(0, Known);
            var h0 = Taps0(z, PreambleKnown, 0, Known / 2);
            var h1 = Taps0(z, PreambleKnown, Known / 2, Known);
            if (h0 is null || h1 is null)
            {
                return false;
            }

            var p = Complex.Zero;
            for (var k = 0; k < Taps; k++)
            {
                p += h1[k] * Complex.Conjugate(h0[k]);
            }

            _frequencyHz += p.Phase * MilStd110A.SymbolRate / (2 * Math.PI * (Known / 2));
        }

        var all = Received(0, MilStd110A.SegmentSymbols);
        if (Taps0(all, PreambleKnown, 0, Known) is not { } h)
        {
            return false;
        }

        // Each of the next six channel symbols: the value whose 32 symbols fit best.
        var x = new Complex[MilStd110A.SegmentSymbols];
        Array.Copy(PreambleKnown, x, Known);
        var values = new int[6];
        for (var c = 0; c < 6; c++)
        {
            var bestResidual = double.MaxValue;
            for (var v = 0; v < 8; v++)
            {
                var candidate = PreambleSymbol(v);
                Array.Copy(candidate, 0, x, Known + (32 * c), 32);
                var residual = 0.0;
                for (var n = Known + (32 * c) + Post; n < Known + (32 * c) + 32 - Pre; n++)
                {
                    var e = all[n] - Convolve(h, x, n);
                    residual += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
                }

                if (residual < bestResidual)
                {
                    (bestResidual, values[c]) = (residual, v);
                }
            }

            Array.Copy(PreambleSymbol(values[c]), 0, x, Known + (32 * c), 32);
        }

        d1 = values[0];
        d2 = values[1];
        count = MilStd110A.Count(values[2], values[3], values[4]);
        return values[5] == 0 && count is >= 0 and <= 23 && d1 >= 4 && d2 >= 4;
    }

    private static Complex Convolve(Complex[] h, Complex[] x, int n)
    {
        var y = Complex.Zero;
        for (var d = -Pre; d <= Post; d++)
        {
            var m = n - d;
            if (m >= 0 && m < x.Length)
            {
                y += h[d + Pre] * x[m];
            }
        }

        return y;
    }

    /// <summary>Constant channel fitted over rows [from + Post, to − Pre) of known symbols.</summary>
    private static Complex[]? Taps0(Complex[] z, Complex[] x, int from, int to)
    {
        var rows = new List<Complex[]>();
        var y = new List<Complex>();
        for (var n = from + Post; n < to - Pre; n++)
        {
            var row = new Complex[Taps];
            for (var d = -Pre; d <= Post; d++)
            {
                row[d + Pre] = x[n - d];
            }

            rows.Add(row);
            y.Add(z[n]);
        }

        return rows.Count > Taps ? ComplexSolver.LeastSquares(rows, y)?.X : null;
    }

    /// <summary>The known (probe) symbol at data index <paramref name="n"/>, scrambled.</summary>
    private Complex ProbeAt(long n)
    {
        var mode = _mode!;
        var inFrame = (int)(n % mode.FrameSymbols) - mode.UnknownSymbols;
        var framesPerBlock = mode.BlockSymbols / mode.FrameSymbols;
        var frameInBlock = (int)(n / mode.FrameSymbols % framesPerBlock);
        var tribit = 0;
        if ((frameInBlock == framesPerBlock - 2 || frameInBlock == framesPerBlock - 1) && inFrame < 16)
        {
            var (d1, d2) = mode.Designators;
            tribit = MilStd110A.DesignatorProbe(frameInBlock == framesPerBlock - 2 ? d1 : d2)[inFrame];
        }

        return Scrambled(tribit, n);
    }

    private static Complex Scrambled(int tribit, long n) => Stanag4285.Point((tribit + MilStd110A.DataScrambler[(int)(n % 160)]) % 8);

    private bool Frame(List<MilStd110AEvent> events)
    {
        var mode = _mode!;
        var f = mode.FrameSymbols;
        var u = mode.UnknownSymbols;
        var n0 = _next;
        if (End < SampleOf(n0 + f + Post + 2) + Sps)
        {
            return false;
        }

        // Probes of this frame are references.
        for (var n = n0 + u; n < n0 + f; n++)
        {
            _reference[n] = ProbeAt(n);
        }

        var first = n0 - Math.Max(f, 64);
        var z = new Dictionary<long, Complex>();
        Complex Z(long n) => z.TryGetValue(n, out var v) ? v : z[n] = Derotated(SampleOf(n));

        // Channel from every row that sees only references: linear in time across the probes, or
        // constant at 75 bps, where all references lie behind the set and a slope would be extrapolated.
        var linear = mode.KnownSymbols > 0;
        var width = linear ? 2 * Taps : Taps;
        var centre = n0 + (u / 2.0);
        var span = Math.Max(f, 64);
        var rows = new List<Complex[]>();
        var y = new List<Complex>();
        var probeEnergy = 0.0;
        for (var n = first; n < n0 + f - Pre; n++)
        {
            var row = new Complex[width];
            var ok = true;
            var tau = (n - centre) / span;
            for (var d = -Pre; d <= Post && ok; d++)
            {
                if (_reference.TryGetValue(n - d, out var x))
                {
                    row[d + Pre] = x;
                    if (linear)
                    {
                        row[Taps + d + Pre] = x * tau;
                    }
                }
                else
                {
                    ok = false;
                }
            }

            if (ok)
            {
                rows.Add(row);
                y.Add(Z(n));
                probeEnergy += Z(n).Magnitude * Z(n).Magnitude;
            }
        }

        var fit = rows.Count > width ? ComplexSolver.LeastSquares(rows, y) : null;
        var good = fit is { } g && probeEnergy > 0 && 1 - (g.Residual / probeEnergy) >= FitThreshold;
        _next = n0 + f;
        if (!good)
        {
            events.Add(new MilStd110ASoft(new float[BitsPerFrame(mode)], double.NaN));
            for (var n = n0; n < n0 + u; n++)
            {
                _reference.Remove(n);
            }

            if (++_badFrames >= LostAfter)
            {
                events.Add(new MilStd110ALost());
                Reset();
            }

            Trim(n0);
            return true;
        }

        _badFrames = 0;
        var (h, residual) = fit!.Value;
        var noise = Math.Max(residual / Math.Max(1, rows.Count - width), 1e-9);
        SnrDb = 10 * Math.Log10(Math.Max((probeEnergy - residual) / rows.Count, 1e-12) / noise);
        Complex Tap(int d, long n) => linear ? h[d + Pre] + (h[Taps + d + Pre] * ((n - centre) / span)) : h[d + Pre];

        var soft = mode.BitRate == 75 ? Walsh(n0, Z, Tap, noise) : Equalise(n0, u, Z, Tap, noise);
        events.Add(new MilStd110ASoft(soft, SnrDb));

        // Carrier: the channel's phase step over the frame (half of it), or at 75 bps from one set's
        // channel to the next (a fifth of it); timing: the channel's energy centre. Samples are
        // derotated by absolute index, so a carrier change since the last set turned its channel
        // by 2π·Δf·(sample)/rate: undo that before comparing.
        var fittedHz = _frequencyHz; // the carrier this set's channel was fitted with
        var rotation = Complex.FromPolarCoordinates(1, -2 * Math.PI * (_frequencyHz - _previousHz) * SampleOf(n0 - 32) / Rate);
        var step = Complex.Zero;
        var total = 0.0;
        var moment = 0.0;
        for (var d = -Pre; d <= Post; d++)
        {
            var a = linear ? Tap(d, n0) : (_previousTaps?[d + Pre] ?? Complex.Zero) * rotation;
            var b = linear ? Tap(d, n0 + f) : h[d + Pre];
            step += b * Complex.Conjugate(a);
            var e = b.Magnitude * b.Magnitude;
            total += e;
            moment += e * d;
        }

        _frequencyHz += (linear ? 0.5 : 0.2) * step.Phase * MilStd110A.SymbolRate / (2 * Math.PI * f);
        _previousTaps = linear ? null : h;
        _previousHz = fittedHz;
        var energyCentre = total > 0 ? moment / total : 0;
        _dataSample += energyCentre > 2 ? 1 : energyCentre < -0.5 ? -1 : 0;
        Trim(n0);
        return true;
    }

    private void Trim(long n0)
    {
        foreach (var key in _reference.Keys.Where(k => k < n0 - 256).ToList())
        {
            _reference.Remove(key);
        }
    }

    private static int BitsPerFrame(MilStd110AMode mode) => mode.BitRate == 75 ? 2 : mode.UnknownSymbols * mode.BitsPerSymbol;

    /// <summary>Block MMSE of the frame's unknown symbols; their soft bits; decisions kept as reference.</summary>
    private float[] Equalise(long n0, int u, Func<long, Complex> z, Func<int, long, Complex> tap, double noise)
    {
        var mode = _mode!;
        var count = u + Pre + Post;
        var hm = new Complex[count, u];
        var r = new Complex[count];
        for (var row = 0; row < count; row++)
        {
            var n = n0 - Pre + row;
            var v = z(n);
            for (var d = -Pre; d <= Post; d++)
            {
                var m = n - d;
                if (m >= n0 && m < n0 + u)
                {
                    hm[row, (int)(m - n0)] = tap(d, n);
                }
                else if (_reference.TryGetValue(m, out var x))
                {
                    v -= tap(d, n) * x;
                }
            }

            r[row] = v;
        }

        var a = new Complex[u, u];
        var hr = new Complex[u];
        for (var i = 0; i < u; i++)
        {
            for (var row = 0; row < count; row++)
            {
                var c = Complex.Conjugate(hm[row, i]);
                if (c == Complex.Zero)
                {
                    continue;
                }

                hr[i] += c * r[row];
                for (var j = 0; j < u; j++)
                {
                    a[i, j] += c * hm[row, j];
                }
            }

            a[i, i] += noise;
        }

        var inv = ComplexSolver.Invert(a);
        var bits = mode.BitsPerSymbol;
        var soft = new float[u * bits];
        Span<float> llr = stackalloc float[3];
        for (var i = 0; i < u; i++)
        {
            var n = n0 + i;
            if (inv is null)
            {
                continue;
            }

            var e = Complex.Zero;
            for (var j = 0; j < u; j++)
            {
                e += inv[i, j] * hr[j];
            }

            var mu = Math.Clamp(1 - (noise * inv[i, i].Real), 1e-6, 1 - 1e-9);
            var descramble = Complex.Conjugate(Stanag4285.Point(MilStd110A.DataScrambler[(int)(n % 160)]));
            var symbol = e / mu * descramble;
            PskSoft.Llr(symbol, (1 - mu) / mu, bits, _demap, llr);
            llr[..bits].CopyTo(soft.AsSpan(i * bits, bits));

            // Decision: the nearest point of the constellation in use.
            var step = 8 >> bits;
            var k = (int)Math.Round(symbol.Phase / (Math.PI / 4) / step) * step;
            _reference[n] = Scrambled(((k % 8) + 8) % 8, n);
        }

        return soft;
    }

    /// <summary>75 bps: the set's dibit by which of its four patterns fits best; soft bits by max-log.</summary>
    private float[] Walsh(long n0, Func<long, Complex> z, Func<int, long, Complex> tap, double noise)
    {
        var mode = _mode!;
        var set = n0 / 32;
        var exceptional = (set + 1) % (mode.BlockSymbols / 32) == 0;
        Span<double> metric = stackalloc double[4];
        var candidates = new Complex[4][];
        for (var v = 0; v < 4; v++)
        {
            var pattern = MilStd110A.WalshSet(v, exceptional);
            candidates[v] = [.. pattern.Select((t, i) => Scrambled(t, n0 + i))];
            var sum = 0.0;
            for (var n = n0; n < n0 + 32; n++)
            {
                var p = Complex.Zero;
                for (var d = -Pre; d <= Post; d++)
                {
                    var m = n - d;
                    if (m >= n0 && m < n0 + 32)
                    {
                        p += tap(d, n) * candidates[v][m - n0];
                    }
                    else if (_reference.TryGetValue(m, out var x))
                    {
                        p += tap(d, n) * x;
                    }
                }

                var e = z(n) - p;
                sum += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
            }

            metric[v] = sum;
        }

        // Walsh index = modified-Gray value of the dibit: bits 00, 01, 10, 11 → 0, 1, 3, 2.
        int[] index = [0, 1, 3, 2];
        var soft = new float[2];
        for (var k = 0; k < 2; k++)
        {
            double m0 = double.MaxValue, m1 = double.MaxValue;
            for (var b = 0; b < 4; b++)
            {
                var bit = (b >> (1 - k)) & 1;
                if (bit == 0)
                {
                    m0 = Math.Min(m0, metric[index[b]]);
                }
                else
                {
                    m1 = Math.Min(m1, metric[index[b]]);
                }
            }

            soft[k] = (float)Math.Clamp((m1 - m0) / Math.Max(noise, 1e-9), -50, 50);
        }

        var best = 0;
        for (var v = 1; v < 4; v++)
        {
            if (metric[v] < metric[best])
            {
                best = v;
            }
        }

        for (var i = 0; i < 32; i++)
        {
            _reference[n0 + i] = candidates[best][i];
        }

        return soft;
    }
}
