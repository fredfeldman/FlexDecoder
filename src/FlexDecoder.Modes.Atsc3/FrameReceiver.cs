using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>One PLP's cells from one subframe, in PLP order, with the L1-Detail entry that describes them.</summary>
public sealed record SubframePlpCells(int Subframe, L1DetailPlp Plp, SoftCell[] Cells);

/// <summary>
/// Demodulates the subframes of one frame from samples at the post-bootstrap rate that start at
/// the first preamble symbol, and collects the cells of the PLPs wanted (A/322 §7.2.6). The
/// first subframe's cells begin with those left in the last preamble symbol.
/// </summary>
public sealed class FrameDecoder
{
    private sealed class Collector(L1DetailPlp plp)
    {
        public readonly L1DetailPlp Plp = plp;
        public readonly int[] Indices = CellMultiplexer.Indices(plp);
        public readonly SoftCell[] Cells = new SoftCell[plp.Size];
        public int Position;

        public void Route(int first, ReadOnlySpan<SoftCell> cells)
        {
            while (Position < Indices.Length && Indices[Position] < first + cells.Length)
            {
                int i = Indices[Position] - first;
                if (i >= 0)
                    Cells[Position] = cells[i];
                Position++;
            }
        }
    }

    private readonly FrameLayout _layout;
    private readonly PreambleDecode _l1;
    private readonly Func<L1DetailPlp, bool> _wanted;
    private readonly List<Complex> _buffer = [];
    private readonly List<SubframePlpCells> _ready = [];
    private long _bufferStart;    // sample (from the preamble start) of _buffer[0]
    private int _subframe = -1;
    private int _symbol;
    private int _cellIndex;
    private SubframeDemodulator? _demodulator;
    private List<Collector> _collectors = [];

    public FrameDecoder(FrameLayout layout, PreambleDecode l1, Func<L1DetailPlp, bool> wanted)
    {
        _layout = layout;
        _l1 = l1;
        _wanted = wanted;
        _bufferStart = (long)layout.PreambleSymbols * (layout.Preamble.FftSize + layout.Preamble.GuardIntervalSamples);
        Start(0);
    }

    public FrameLayout Layout => _layout;

    public bool Done => _subframe >= _layout.Subframes.Length;

    /// <summary>Samples, counted from the preamble start, still to come before the frame is done.</summary>
    public long Needed => Done ? 0 : Math.Max(0, _layout.Length - (_bufferStart + _buffer.Count));

    /// <summary>SNR of each subframe demodulated so far, dB.</summary>
    public List<double> SnrDb { get; } = [];

    private long _seen;

    /// <summary>Takes the next samples of the frame (the first call's first sample is the preamble start).</summary>
    public void Push(ReadOnlySpan<Complex> samples)
    {
        if (Done)
            return;
        // Skip the preamble.
        long skip = Math.Max(0, Math.Min(samples.Length, _bufferStart - _seen));
        _seen += samples.Length;
        foreach (var x in samples[(int)skip..])
            _buffer.Add(x);
        Run();
    }

    /// <summary>The PLP cells of every subframe finished since the last call.</summary>
    public List<SubframePlpCells> Take()
    {
        var output = new List<SubframePlpCells>(_ready);
        _ready.Clear();
        return output;
    }

    private void Start(int s)
    {
        _subframe = s;
        _symbol = 0;
        _cellIndex = 0;
        if (s >= _layout.Subframes.Length)
            return;
        _demodulator = new SubframeDemodulator(_layout.Subframes[s]);
        _collectors = [.. _l1.Detail!.Subframes[s].Plps.Where(_wanted).Select(p => new Collector(p))];
        if (s == 0 && _layout.PreambleSpareCells > 0)
        {
            var payload = _l1.Payload;
            var spare = payload.Length >= _layout.PreambleSpareCells
                ? payload.AsSpan(payload.Length - _layout.PreambleSpareCells)
                : new SoftCell[_layout.PreambleSpareCells];
            Route(spare);
        }
    }

    private void Route(ReadOnlySpan<SoftCell> cells)
    {
        foreach (var c in _collectors)
            c.Route(_cellIndex, cells);
        _cellIndex += cells.Length;
    }

    private void Run()
    {
        while (!Done)
        {
            var sf = _layout.Subframes[_subframe];
            if (_symbol < sf.Symbols)
            {
                long at = _layout.SymbolStart(_subframe, _symbol) - _bufferStart;
                if (at + sf.SymbolSamples > _buffer.Count)
                    return;
                var samples = new Complex[sf.SymbolSamples];
                _buffer.CopyTo((int)at, samples, 0, samples.Length);
                _demodulator!.Push(samples);
                _symbol++;
                int drop = (int)(at + sf.SymbolSamples);
                _buffer.RemoveRange(0, drop);
                _bufferStart += drop;
                foreach (var (_, cells) in _demodulator.Take())
                    Route(cells);
                continue;
            }

            foreach (var (_, cells) in _demodulator!.Take(final: true))
                Route(cells);
            SnrDb.Add(_demodulator.SnrDb);
            foreach (var c in _collectors)
                _ready.Add(new SubframePlpCells(_subframe, c.Plp, c.Cells));
            Start(_subframe + 1);
        }
    }
}
