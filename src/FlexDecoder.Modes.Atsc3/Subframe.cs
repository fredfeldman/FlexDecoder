using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The test-signal side of the PLP data path: a whole frame (bootstrap, preamble, subframes) with
/// each PLP's cells multiplexed into its subframe (A/322 §7.2), dummy cells elsewhere, pilots
/// inserted (§8.1) and OFDM symbols formed (§8.3, §8.5).
/// </summary>
public static class FrameModulator
{
    /// <summary>
    /// Builds a frame. <paramref name="plpCells"/> gives each PLP's cells for a subframe (it may
    /// set the PLP's FEC Block fields, as <see cref="PlpTransmitter.Next"/> does) and is called
    /// once per PLP per subframe, in order. The L1-Basic fields describing the first subframe are
    /// taken from <paramref name="detail"/>. Returns the samples at the post-bootstrap rate, where
    /// the preamble starts and the frame's layout.
    /// </summary>
    public static (Complex[] Samples, int PreambleStart, FrameLayout Layout) Frame(
        BootstrapInfo info, L1Basic basic, L1Detail detail, Func<int, L1DetailPlp, Complex[]> plpCells, int seed)
    {
        var p = info.Preamble!;
        var random = new Random(seed);
        var layout = Prepare(info, basic, detail);

        var subframeCells = new Complex[layout.Subframes.Length][];
        for (int s = 0; s < subframeCells.Length; s++)
        {
            var cells = CellMultiplexer.Dummy(layout.SubframeCells(s));
            foreach (var plp in detail.Subframes[s].Plps)
            {
                var data = plpCells(s, plp);
                var at = CellMultiplexer.Indices(plp);
                if (data.Length != at.Length || (at.Length > 0 && at[^1] >= cells.Length))
                    throw new ArgumentException($"PLP {plp.Id} does not fit subframe {s}.");
                for (int k = 0; k < at.Length; k++)
                    cells[at[k]] = data[k];
            }
            subframeCells[s] = cells;
        }

        var preamble = PreambleModulator.Cells(p, basic, detail, random, subframeCells[0][..layout.PreambleSpareCells]);
        var preambleLayouts = PreambleMapping.Layouts(p, preamble.Length, basic.PreambleReducedCarriers);
        var samples = new List<Complex>(PreambleModulator.BootstrapSamples(info));
        int start = samples.Count;
        for (int l = 0; l < preamble.Length; l++)
            samples.AddRange(PreambleModulator.Symbol(preambleLayouts[l], l, preamble[l]));
        for (int s = 0; s < layout.Subframes.Length; s++)
        {
            var sf = layout.Subframes[s];
            int n = s == 0 ? layout.PreambleSpareCells : 0;
            double scale = SymbolScale(sf);
            for (int j = 0; j < sf.Symbols; j++)
            {
                var symbol = sf.Symbol(j);
                var x = new Complex[symbol.DataCarriers.Length];
                Array.Copy(subframeCells[s], n, x, symbol.NullHead, symbol.ActiveCells);
                n += symbol.ActiveCells;
                samples.AddRange(Symbol(sf, j, x, scale));
            }
        }
        return ([.. samples], start, layout);
    }

    /// <summary>
    /// Copies the first subframe's description into L1-Basic, sizes the L1 signalling and returns
    /// the frame's layout, so PLP sizes can be set before <see cref="Frame"/>. Field values do not
    /// change the size of L1-Detail; the number of subframes and PLPs and the options present do.
    /// </summary>
    public static FrameLayout Prepare(BootstrapInfo info, L1Basic basic, L1Detail detail)
    {
        var p = info.Preamble ?? throw new ArgumentException("Not an ATSC 3.0 preamble structure.");
        var first = detail.Subframes[0];
        basic.NumSubframes = detail.Subframes.Count - 1;
        basic.FirstSubMimo = first.Mimo;
        basic.FirstSubMiso = first.Miso;
        basic.FirstSubFftSize = first.FftSize;
        basic.FirstSubReducedCarriers = first.ReducedCarriers;
        basic.FirstSubGuardInterval = first.GuardInterval;
        basic.FirstSubNumOfdmSymbols = first.NumOfdmSymbols;
        basic.FirstSubScatteredPilotPattern = first.ScatteredPilotPattern;
        basic.FirstSubScatteredPilotBoost = first.ScatteredPilotBoost;
        basic.FirstSubSbsFirst = first.SbsFirst;
        basic.FirstSubSbsLast = first.SbsLast;
        basic.FirstSubMimoMixed = first.MimoMixed;
        PreambleModulator.Cells(p, basic, detail, new Random(0)); // sizes the L1 signalling
        return FrameLayout.Create(p, basic, detail, out var problem) ?? throw new ArgumentException(problem);
    }

    /// <summary>The scale that gives a data symbol of unit-power cells unit mean power in time.</summary>
    public static double SymbolScale(SubframeLayout sf)
    {
        var symbol = sf.Symbol(sf.SbsFirst ? Math.Min(1, sf.Symbols - 1) : 0);
        double power = symbol.DataCarriers.Length + symbol.Pilots.Sum(p => p.Value * p.Value);
        return sf.FftSize / Math.Sqrt(power);
    }

    /// <summary>One subframe symbol from its data cells in framing order (null cells included), guard interval first.</summary>
    public static Complex[] Symbol(SubframeLayout sf, int j, IReadOnlyList<Complex> x, double scale)
    {
        var layout = sf.Symbol(j);
        var a = sf.FrequencyInterleaved ? FrequencyInterleaver.Interleave(x, sf.FftSize, sf.FiSymbolOffset + j) : x.ToArray();
        var spectrum = new Complex[sf.FftSize];
        for (int i = 0; i < a.Length; i++)
            spectrum[layout.Bin(layout.DataCarriers[i])] = a[i];
        foreach (var (k, v) in layout.Pilots)
            spectrum[layout.Bin(k)] = v;
        var time = Ofdm.Inverse(spectrum);
        int prefix = sf.SymbolSamples - sf.FftSize;
        var output = new Complex[sf.SymbolSamples];
        for (int t = 0; t < output.Length; t++)
            output[t] = time[(t - prefix + sf.FftSize) % sf.FftSize] * scale;
        return output;
    }
}

/// <summary>
/// Demodulates the symbols of one subframe in order (A/322 §8.1): FFT, common phase from the
/// continual pilots, channel estimate from the scattered pilots interpolated in time across the
/// D_Y symbols of the pattern and then in frequency, equalisation, and the data cells taken out
/// in framing order with their reliabilities. A symbol comes out once the D_Y − 1 after it are in.
/// </summary>
public sealed class SubframeDemodulator
{
    private sealed class Received
    {
        public int Index;
        public Complex[] Spectrum = [];   // by relative carrier, common phase removed
        public Complex?[] Grid = [];      // channel at carriers g·D_X where this symbol has a pilot
    }

    private readonly SubframeLayout _sf;
    private readonly List<Received> _window = [];
    private readonly int[] _continual;
    private readonly double[] _continualValue;
    private readonly int _grid;
    private readonly Dictionary<SymbolLayout, double[]> _gridPilots = [];
    private Complex[]? _lastContinual;
    private double _phase;
    private double _noiseSum;
    private int _noiseCount;
    private int _next;      // next symbol to come in
    private int _emitted;   // next symbol to go out

    public SubframeDemodulator(SubframeLayout sf)
    {
        _sf = sf;
        _grid = ((sf.Carriers - 1) / sf.Dx) + 1;
        var pilotValues = sf.Symbol(sf.SbsFirst && sf.Symbols > 1 ? 1 : 0).Pilots.ToDictionary(p => p.Carrier, p => p.Value);
        _continual = [.. sf.CommonContinual.Concat(sf.AdditionalContinual).Distinct().Order()];
        _continualValue = [.. _continual.Select(k => pilotValues[k])];
    }

    /// <summary>Signal to noise ratio of the subframe so far, from the continual pilots, dB.</summary>
    public double SnrDb { get; private set; }

    /// <summary>Takes the next symbol's samples (guard interval first, <see cref="SubframeLayout.SymbolSamples"/> long).</summary>
    public void Push(ReadOnlySpan<Complex> samples)
    {
        int n = _sf.FftSize;
        int backoff = (_sf.SymbolSamples - n) / 4;
        var y = Ofdm.Forward(samples.Slice(_sf.SymbolSamples - n - backoff, n));
        var spectrum = new Complex[_sf.Carriers];
        var layout = _sf.Symbol(_next);
        for (int k = 0; k < spectrum.Length; k++)
            spectrum[k] = y[layout.Bin(k)];

        // Common phase and noise from the continual pilots, which every symbol of the subframe has.
        var cp = new Complex[_continual.Length];
        for (int i = 0; i < cp.Length; i++)
            cp[i] = spectrum[_continual[i]];
        if (_lastContinual is not null)
        {
            Complex turn = 0;
            for (int i = 0; i < cp.Length; i++)
                turn += cp[i] * Complex.Conjugate(_lastContinual[i]);
            double step = Math.Atan2(turn.Imaginary, turn.Real);
            var unturn = Complex.FromPolarCoordinates(1, -step);
            for (int i = 0; i < cp.Length; i++)
            {
                var d = (cp[i] * unturn) - _lastContinual[i];
                _noiseSum += (d.Real * d.Real) + (d.Imaginary * d.Imaginary);
            }
            _noiseCount += cp.Length;
            _phase += step;
        }
        _lastContinual = cp;
        var derotate = Complex.FromPolarCoordinates(1, -_phase);
        for (int k = 0; k < spectrum.Length; k++)
            spectrum[k] *= derotate;

        if (!_gridPilots.TryGetValue(layout, out var values))
        {
            // Pilot value at each grid carrier, 0 where the symbol has none there.
            values = new double[_grid];
            foreach (var (k, v) in layout.Pilots)
                if (k % _sf.Dx == 0)
                    values[k / _sf.Dx] = v;
            _gridPilots[layout] = values;
        }
        var grid = new Complex?[_grid];
        for (int g = 0; g < _grid; g++)
            if (values[g] != 0)
                grid[g] = spectrum[g * _sf.Dx] / values[g];
        _window.Add(new Received { Index = _next, Spectrum = spectrum, Grid = grid });
        _next++;
    }

    /// <summary>
    /// Symbols ready to come out, each as its active data cells in framing order. With
    /// <paramref name="final"/> the subframe is over and everything left comes out.
    /// </summary>
    public List<(int Symbol, SoftCell[] Cells)> Take(bool final = false)
    {
        var output = new List<(int, SoftCell[])>();
        while (_emitted < _next && (final || _next - 1 >= _emitted + _sf.Dy - 1))
        {
            output.Add((_emitted, Equalise(_emitted)));
            _emitted++;
            _window.RemoveAll(r => r.Index < _emitted - _sf.Dy);
        }
        return output;
    }

    private SoftCell[] Equalise(int j)
    {
        var current = _window.First(r => r.Index == j);
        var layout = _sf.Symbol(j);
        double noise = _noiseCount > 0 ? _noiseSum / (2.0 * _noiseCount) : 1e-3;

        // Time interpolation on the pilot grid.
        var points = new List<(int Carrier, Complex H)>(_grid + _continual.Length + 1);
        for (int g = 0; g < _grid; g++)
        {
            Received? before = null, after = null;
            foreach (var r in _window)
            {
                if (r.Grid[g] is null) continue;
                if (r.Index <= j && (before is null || r.Index > before.Index)) before = r;
                if (r.Index >= j && (after is null || r.Index < after.Index)) after = r;
            }
            Complex h;
            if (before is not null && after is not null)
                h = before.Index == after.Index ? before.Grid[g]!.Value
                    : before.Grid[g]!.Value + ((after.Grid[g]!.Value - before.Grid[g]!.Value) * (j - before.Index) / (after.Index - before.Index));
            else if (before is not null) h = before.Grid[g]!.Value;
            else if (after is not null) h = after.Grid[g]!.Value;
            else continue;
            points.Add((g * _sf.Dx, h));
        }

        // Remove the phase slope (window position, delay) before smoothing and interpolating in frequency.
        Complex step = 0;
        for (int i = 1; i < points.Count; i++)
            if (points[i].Carrier - points[i - 1].Carrier == _sf.Dx)
                step += points[i].H * Complex.Conjugate(points[i - 1].H);
        double theta = Math.Atan2(step.Imaginary, step.Real) / _sf.Dx;
        var turn = new Complex[_sf.Carriers];   // e^{-iθk}, by recurrence (renormalised now and then)
        var unit = Complex.FromPolarCoordinates(1, -theta);
        turn[0] = 1;
        for (int k = 1; k < turn.Length; k++)
            turn[k] = (k & 1023) == 0 ? Complex.FromPolarCoordinates(1, -theta * k) : turn[k - 1] * unit;
        Complex Flat(int k, Complex h) => h * turn[k];
        var grid = new List<(int Carrier, Complex H)>(points.Count);
        foreach (var p in points)
            grid.Add((p.Carrier, Flat(p.Carrier, p.H)));

        // Light smoothing along the grid, merged in carrier order with the continual pilots off the
        // grid and the edge pilot, which this symbol gives directly.
        int edge = _sf.Carriers - 1;
        var extra = new List<(int Carrier, Complex H)>(_continual.Length + 1);
        for (int i = 0; i < _continual.Length; i++)
            if (_continual[i] % _sf.Dx != 0)
                extra.Add((_continual[i], Flat(_continual[i], current.Spectrum[_continual[i]] / _continualValue[i])));
        if (edge % _sf.Dx != 0)
        {
            double v = layout.Pilots[^1].Carrier == edge ? layout.Pilots[^1].Value : layout.Pilots.First(p => p.Carrier == edge).Value;
            extra.Add((edge, Flat(edge, current.Spectrum[edge] / v)));
        }
        var carriers = new int[grid.Count + extra.Count];
        var flat = new Complex[carriers.Length];
        for (int i = 0, e = 0, o = 0; o < carriers.Length; o++)
        {
            if (e < extra.Count && (i >= grid.Count || extra[e].Carrier < grid[i].Carrier))
            {
                (carriers[o], flat[o]) = extra[e++];
                continue;
            }
            bool inner = i > 0 && i < grid.Count - 1
                && grid[i].Carrier - grid[i - 1].Carrier == _sf.Dx && grid[i + 1].Carrier - grid[i].Carrier == _sf.Dx;
            carriers[o] = grid[i].Carrier;
            flat[o] = inner ? (grid[i - 1].H + (2 * grid[i].H) + grid[i + 1].H) / 4 : grid[i].H;
            i++;
        }

        double signal = 0;
        foreach (var h in flat)
            signal += (h.Real * h.Real) + (h.Imaginary * h.Imaginary);
        signal /= Math.Max(1, flat.Length);
        SnrDb = 10 * Math.Log10(signal / noise);

        var data = layout.DataCarriers;
        var cells = new Complex[data.Length];
        var weights = new float[data.Length];
        int r0 = 0;
        for (int i = 0; i < data.Length; i++)
        {
            int k = data[i];
            while (r0 + 1 < carriers.Length && carriers[r0 + 1] < k) r0++;
            int r1 = Math.Min(r0 + 1, carriers.Length - 1);
            double f = r1 == r0 ? 0 : Math.Clamp((double)(k - carriers[r0]) / (carriers[r1] - carriers[r0]), 0, 1);
            var h = ((flat[r0] * (1 - f)) + (flat[r1] * f)) * Complex.Conjugate(turn[k]);
            double h2 = (h.Real * h.Real) + (h.Imaginary * h.Imaginary);
            cells[i] = h2 > 0 ? current.Spectrum[k] / h : Complex.Zero;
            weights[i] = (float)(h2 / noise);
        }

        var x = _sf.FrequencyInterleaved ? FrequencyInterleaver.Deinterleave(cells, _sf.FftSize, _sf.FiSymbolOffset + j) : cells;
        var w = _sf.FrequencyInterleaved ? FrequencyInterleaver.Deinterleave(weights, _sf.FftSize, _sf.FiSymbolOffset + j) : weights;
        var active = new SoftCell[layout.ActiveCells];
        for (int i = 0; i < active.Length; i++)
            active[i] = new SoftCell(x[layout.NullHead + i], w[layout.NullHead + i]);
        return active;
    }
}
