using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>One equalised frame: its 128 data symbols, descrambled, as unbiased estimates with their noise variance.</summary>
/// <param name="Index">Frames since lock (0 = the first).</param>
/// <param name="Symbols">Data symbols, descrambled: ideally the points of symbol numbers 0…7.</param>
/// <param name="Variance">Noise variance of each estimate.</param>
/// <param name="SnrDb">Signal to noise ratio over the known symbols, dB.</param>
/// <param name="FrequencyHz">Carrier offset tracked, Hz.</param>
/// <param name="Lost">Not a frame: lock was lost here (the frames before it were the last of the signal).</param>
internal sealed record Stanag4285Frame(long Index, Complex[] Symbols, double[] Variance, double SnrDb, double FrequencyHz, bool Lost = false);

/// <summary>
/// STANAG 4285 receiver on matched-filtered baseband at 4 samples a symbol (9600 Hz).
/// <list type="number">
/// <item>Search: the 80-symbol sync correlated in ten 8-symbol pieces whose consecutive products
/// are summed, which tolerates ±150 Hz and measures the offset; the strongest point of a frame's
/// span must be matched by the next frame's sync 256 symbols on.</item>
/// <item>Each frame: a channel impulse response of 8 symbol-spaced taps (2 before the main path,
/// 5 after), varying quadratically over the frame, fitted by least squares to every received
/// sample that sees only known symbols (this frame's sync and probes and the next sync). Each
/// 32-symbol data block, which has known symbols either side, is then estimated jointly (block
/// MMSE).</item>
/// <item>Tracking: the carrier from the channel's phase between two syncs, the timing from the
/// centre of the channel's energy. Four frames running whose known symbols fit badly lose lock.</item>
/// </list>
/// The scrambler reading (see <see cref="ScramblerVariant"/>) is picked at lock as the one the
/// first frame's probes match.
/// </summary>
internal sealed class Stanag4285Receiver
{
    public const int Sps = 4;
    public const double Rate = Stanag4285.SymbolRate * Sps;

    private const int Pre = 2;
    private const int Post = 5;
    private const int Taps = Pre + Post + 1;
    private const int Order = 2;
    private const int Span = Stanag4285.FrameSymbols + Stanag4285.SyncSymbols; // this frame and the next sync
    private const int FrameSamples = Stanag4285.FrameSymbols * Sps;
    private const int Chunk = 8;
    private const double DetectThreshold = 0.4;
    private const double FitThreshold = 0.25;
    private const int LostAfter = 4;

    private readonly List<Complex> _buffer = [];
    private long _base;
    private bool _locked;
    private long _frameStart;
    private long _searchFrom;
    private double _frequencyHz;
    private int _badFrames;
    private long _frames;
    private int[] _scrambling = [.. Stanag4285.Scrambling];

    public bool Locked => _locked;

    public double SnrDb { get; private set; } = double.NaN;

    public double FrequencyHz => _frequencyHz;

    /// <summary>The scrambler reading the probes matched at the last lock.</summary>
    public ScramblerVariant Scrambler { get; private set; } = ScramblerVariant.Standard;

    /// <summary>Samples taken in so far.</summary>
    public long SamplesIn => _base + _buffer.Count;

    public List<Stanag4285Frame> Process(ReadOnlySpan<Complex> samples)
    {
        foreach (var s in samples)
        {
            _buffer.Add(s);
        }

        var frames = new List<Stanag4285Frame>();
        while (true)
        {
            if (!_locked)
            {
                if (!Search())
                {
                    break;
                }
            }
            else if (Frame() is { } frame)
            {
                frames.Add(frame);
            }
            else
            {
                break;
            }
        }

        // Keep what the next search or frame still needs.
        var keep = (_locked ? _frameStart : _searchFrom) - (16 * Sps);
        var drop = (int)Math.Min(Math.Max(0, keep - _base), _buffer.Count);
        if (drop > 0)
        {
            _buffer.RemoveRange(0, drop);
            _base += drop;
        }

        return frames;
    }

    private long End => _base + _buffer.Count;

    private Complex At(long i) => i >= _base && i < End ? _buffer[(int)(i - _base)] : Complex.Zero;

    /// <summary>Looks for sync over one frame's span; false when more samples are needed.</summary>
    private bool Search()
    {
        _searchFrom = Math.Max(_searchFrom, _base);
        if (End < _searchFrom + (2 * FrameSamples) + (Span * Sps) + Sps)
        {
            return false;
        }

        var best = -1.0;
        var bestAt = _searchFrom;
        var bestHz = 0.0;
        for (var t = _searchFrom; t < _searchFrom + FrameSamples; t++)
        {
            var m = SyncMetric(t, out var hz);
            if (m > best)
            {
                (best, bestAt, bestHz) = (m, t, hz);
            }
        }

        if (best >= DetectThreshold && SyncMetric(bestAt + FrameSamples, out var nextHz) >= 0.7 * DetectThreshold
            && Math.Abs(nextHz - bestHz) < 20)
        {
            _frameStart = bestAt;
            _frequencyHz = (bestHz + nextHz) / 2;
            _locked = true;
            _badFrames = 0;
            _frames = 0;
            Acquire();
            return true;
        }

        _searchFrom += FrameSamples;
        return true;
    }

    /// <summary>
    /// Sync match at sample <paramref name="t"/>: 1 for a clean sync, near 0 for anything else;
    /// with the frequency offset it implies.
    /// </summary>
    private double SyncMetric(long t, out double hz)
    {
        var d = Complex.Zero;
        var previous = Complex.Zero;
        var energy = 0.0;
        for (var k = 0; k < Stanag4285.SyncSymbols / Chunk; k++)
        {
            var c = Complex.Zero;
            for (var j = 0; j < Chunk; j++)
            {
                var n = (k * Chunk) + j;
                var y = At(t + (n * Sps));
                energy += (y.Real * y.Real) + (y.Imaginary * y.Imaginary);
                c += Stanag4285.Sync[n] == 0 ? y : -y;
            }

            if (k > 0)
            {
                d += c * Complex.Conjugate(previous);
            }

            previous = c;
        }

        hz = d.Phase * Stanag4285.SymbolRate / (2 * Math.PI * Chunk);
        var pieces = (Stanag4285.SyncSymbols / Chunk) - 1;
        return energy <= 0 ? 0 : d.Magnitude * Stanag4285.SyncSymbols / (pieces * Chunk * Chunk * energy);
    }

    /// <summary>At lock: refine the carrier from the first two syncs and pick the scrambler reading the probes match.</summary>
    private void Acquire()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            var z = Received();
            if (SyncTaps(z, 0) is not { } h0 || SyncTaps(z, Stanag4285.FrameSymbols) is not { } h1)
            {
                break;
            }

            _frequencyHz += PhaseStep(h0, h1) * Rate / (2 * Math.PI * FrameSamples);
        }

        var received = Received();
        var bestResidual = double.MaxValue;
        foreach (var v in ScramblerVariant.All)
        {
            var scrambling = Stanag4285.ScramblingSymbols(v);
            var known = Known(scrambling);
            if (Fit(received, known, syncOnly: true) is not { } fit)
            {
                continue;
            }

            // How well the probes match what the syncs' channel predicts.
            var residual = 0.0;
            foreach (var n in KnownRows(known, probesOnly: true))
            {
                var e = received[n] - Predict(fit.H, known, n);
                residual += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
            }

            // Ties go to the standard reading (listed first).
            if (residual < bestResidual * 0.9)
            {
                bestResidual = residual;
                Scrambler = v;
                _scrambling = scrambling;
            }
        }
    }

    private static double PhaseStep(Complex[] h0, Complex[] h1)
    {
        var p = Complex.Zero;
        for (var d = 0; d < Taps; d++)
        {
            p += h1[d] * Complex.Conjugate(h0[d]);
        }

        return p.Phase;
    }

    /// <summary>
    /// The next frame, or null when more samples are needed. A frame that fits badly comes out
    /// erased; when lock is lost a <see cref="Stanag4285Frame.Lost"/> marker comes out instead.
    /// </summary>
    private Stanag4285Frame? Frame()
    {
        if (End < _frameStart + (Span * Sps) + (2 * Sps))
        {
            return null;
        }

        var z = Received();
        var known = Known(_scrambling);
        var fit = Fit(z, known, syncOnly: false);
        var energy = 0.0;
        foreach (var n in KnownRows(known, probesOnly: false))
        {
            energy += (z[n].Real * z[n].Real) + (z[n].Imaginary * z[n].Imaginary);
        }

        if (fit is null || energy <= 0 || 1 - (fit.Value.Residual / energy) < FitThreshold)
        {
            _frameStart += FrameSamples;
            if (++_badFrames >= LostAfter)
            {
                _locked = false;
                _searchFrom = _frameStart - FrameSamples;
                SnrDb = double.NaN;
                return new Stanag4285Frame(_frames, [], [], double.NaN, _frequencyHz, Lost: true);
            }

            // An erased frame keeps the deinterleaver in step.
            var erased = new double[Stanag4285.DataSymbolsPerFrame];
            Array.Fill(erased, 1e6);
            return new Stanag4285Frame(_frames++, new Complex[Stanag4285.DataSymbolsPerFrame], erased, double.NaN, _frequencyHz);
        }

        _badFrames = 0;
        var (h, residual, rows) = fit.Value;
        var noise = Math.Max(residual / Math.Max(1, rows - (Taps * (Order + 1))), 1e-12);
        SnrDb = 10 * Math.Log10(Math.Max((energy - residual) / rows, 1e-12) / noise);

        var symbols = new Complex[Stanag4285.DataSymbolsPerFrame];
        var variance = new double[symbols.Length];
        var at = 0;
        for (var b = Stanag4285.SyncSymbols; b < Stanag4285.FrameSymbols; b += Stanag4285.DataBlock + Stanag4285.ProbeBlock)
        {
            EqualiseBlock(z, known, h, noise, b, symbols.AsSpan(at, Stanag4285.DataBlock), variance.AsSpan(at, Stanag4285.DataBlock));
            at += Stanag4285.DataBlock;
        }

        // Track the carrier (half the step seen between the two syncs) and the timing.
        if (SyncTaps(z, 0) is { } h0 && SyncTaps(z, Stanag4285.FrameSymbols) is { } h1)
        {
            _frequencyHz += 0.5 * PhaseStep(h0, h1) * Rate / (2 * Math.PI * FrameSamples);
            var total = 0.0;
            var moment = 0.0;
            for (var d = 0; d < Taps; d++)
            {
                var e = h1[d].Magnitude * h1[d].Magnitude;
                total += e;
                moment += e * (d - Pre);
            }

            var centre = total > 0 ? moment / total : 0;
            _frameStart += centre > 2 ? 1 : centre < -0.5 ? -1 : 0;
        }

        _frameStart += FrameSamples;
        return new Stanag4285Frame(_frames++, symbols, variance, SnrDb, _frequencyHz);
    }

    /// <summary>The frame's symbol-spaced samples (this frame and the next sync), carrier removed.</summary>
    private Complex[] Received()
    {
        var z = new Complex[Span];
        for (var n = 0; n < Span; n++)
        {
            var i = _frameStart + (n * Sps);
            z[n] = At(i) * Complex.FromPolarCoordinates(1, -2 * Math.PI * _frequencyHz * i / Rate);
        }

        return z;
    }

    /// <summary>The known symbols of the span (sync, probes, next sync); null where data.</summary>
    private static Complex?[] Known(int[] scrambling)
    {
        var x = new Complex?[Span];
        for (var n = 0; n < Span; n++)
        {
            var i = n % Stanag4285.FrameSymbols;
            x[n] = Stanag4285.Layout[i] switch
            {
                Stanag4285.Slot.Sync => Stanag4285.Point(Stanag4285.MapBit(Stanag4285.Sync[i])),
                Stanag4285.Slot.Probe => Stanag4285.Point(scrambling[i - Stanag4285.SyncSymbols]),
                _ => null,
            };
        }

        return x;
    }

    /// <summary>Rows whose every tap sees a known symbol.</summary>
    private static IEnumerable<int> KnownRows(Complex?[] known, bool probesOnly, bool syncOnly = false)
    {
        for (var n = Post; n < Span - Pre; n++)
        {
            var ok = true;
            for (var d = -Pre; d <= Post && ok; d++)
            {
                ok = known[n - d] is not null;
            }

            var inSync = n < Stanag4285.SyncSymbols || n >= Stanag4285.FrameSymbols;
            if (ok && (!probesOnly || !inSync) && (!syncOnly || inSync))
            {
                yield return n;
            }
        }
    }

    private static double Tau(int n) => (n - (Span / 2.0)) / (Span / 2.0);

    /// <summary>Channel taps (d = −Pre…Post) at row <paramref name="n"/> from the fitted coefficients.</summary>
    private static Complex Tap(Complex[] h, int d, int n)
    {
        var tau = Tau(n);
        var value = Complex.Zero;
        var power = 1.0;
        var order = h.Length / Taps;
        for (var q = 0; q < order; q++)
        {
            value += h[(q * Taps) + d + Pre] * power;
            power *= tau;
        }

        return value;
    }

    private static Complex Predict(Complex[] h, Complex?[] known, int n)
    {
        var y = Complex.Zero;
        for (var d = -Pre; d <= Post; d++)
        {
            if (known[n - d] is { } x)
            {
                y += Tap(h, d, n) * x;
            }
        }

        return y;
    }

    /// <summary>
    /// Least-squares channel over the known rows: quadratic in time over the whole span, or (sync
    /// only) linear between the two syncs.
    /// </summary>
    private static (Complex[] H, double Residual, int Rows)? Fit(Complex[] z, Complex?[] known, bool syncOnly)
    {
        var order = syncOnly ? 2 : Order + 1;
        var rows = new List<Complex[]>();
        var y = new List<Complex>();
        foreach (var n in KnownRows(known, probesOnly: false, syncOnly))
        {
            var row = new Complex[Taps * order];
            var tau = Tau(n);
            var power = 1.0;
            for (var q = 0; q < order; q++)
            {
                for (var d = -Pre; d <= Post; d++)
                {
                    row[(q * Taps) + d + Pre] = known[n - d]!.Value * power;
                }

                power *= tau;
            }

            rows.Add(row);
            y.Add(z[n]);
        }

        return ComplexSolver.LeastSquares(rows, y) is { } ls ? (ls.X, ls.Residual, rows.Count) : null;
    }

    /// <summary>Constant channel over one sync (starting at symbol <paramref name="start"/>).</summary>
    private static Complex[]? SyncTaps(Complex[] z, int start)
    {
        var rows = new List<Complex[]>();
        var y = new List<Complex>();
        for (var n = start + Post; n < start + Stanag4285.SyncSymbols - Pre; n++)
        {
            var row = new Complex[Taps];
            for (var d = -Pre; d <= Post; d++)
            {
                row[d + Pre] = Stanag4285.Sync[n - d - start] == 0 ? 1 : -1;
            }

            rows.Add(row);
            y.Add(z[n]);
        }

        return ComplexSolver.LeastSquares(rows, y)?.X;
    }

    /// <summary>Block MMSE estimate of the 32 data symbols starting at <paramref name="b"/>, descrambled.</summary>
    private void EqualiseBlock(Complex[] z, Complex?[] known, Complex[] h, double noise, int b, Span<Complex> output, Span<double> variance)
    {
        const int n = Stanag4285.DataBlock;
        var first = b - Pre;
        var count = n + Pre + Post;
        var hm = new Complex[count, n];
        var r = new Complex[count];
        for (var row = 0; row < count; row++)
        {
            var t = first + row;
            var y = z[t];
            for (var d = -Pre; d <= Post; d++)
            {
                var m = t - d;
                var tap = Tap(h, d, t);
                if (m >= b && m < b + n)
                {
                    hm[row, m - b] = tap;
                }
                else if (known[m] is { } x)
                {
                    y -= tap * x;
                }
            }

            r[row] = y;
        }

        var a = new Complex[n, n];
        var hr = new Complex[n];
        for (var i = 0; i < n; i++)
        {
            for (var row = 0; row < count; row++)
            {
                var c = Complex.Conjugate(hm[row, i]);
                if (c == Complex.Zero)
                {
                    continue;
                }

                hr[i] += c * r[row];
                for (var j = 0; j < n; j++)
                {
                    a[i, j] += c * hm[row, j];
                }
            }

            a[i, i] += noise;
        }

        var inv = ComplexSolver.Invert(a);
        for (var i = 0; i < n; i++)
        {
            var descramble = Complex.Conjugate(Stanag4285.Point(_scrambling[b + i - Stanag4285.SyncSymbols]));
            if (inv is null)
            {
                output[i] = Complex.Zero;
                variance[i] = 1e6;
                continue;
            }

            var u = Complex.Zero;
            for (var j = 0; j < n; j++)
            {
                u += inv[i, j] * hr[j];
            }

            var mu = Math.Clamp(1 - (noise * inv[i, i].Real), 1e-6, 1 - 1e-9);
            output[i] = u / mu * descramble;
            variance[i] = (1 - mu) / mu;
        }
    }
}
