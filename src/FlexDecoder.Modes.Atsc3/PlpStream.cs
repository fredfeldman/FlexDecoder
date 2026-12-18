using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>One received cell: the equalised value and its reliability (|H|²/σ²; 0 for nothing known).</summary>
public readonly record struct SoftCell(Complex Value, float Weight);

/// <summary>Why a PLP cannot be decoded here, or null when it can.</summary>
public static class PlpSupport
{
    public const int NoFecBlockStart = 0x7FFF;

    public static string? Problem(L1DetailPlp plp)
    {
        if (plp.Layer != 0)
            return "enhanced LDM layer";
        if (plp.FecType > 5)
            return "reserved FEC type";
        if (PlpCoding.From(plp.FecType, plp.Mod, plp.Cod) is null)
            return "reserved modulation or code rate";
        if (plp.ScramblerType != 0)
            return "reserved scrambler type";
        if (plp.NumChannelBonded > 0)
            return "channel bonding";
        if (plp.Mimo)
            return "MIMO";
        if (plp.TiMode == 3)
            return "reserved time interleaver mode";
        if (plp.TiMode == 1 && ConvolutionalInterleaver<int>.RowsFor(plp.CtiDepth, plp.TiExtendedInterleaving) is null)
            return "reserved CTI depth";
        if (plp.TiMode == 2 && plp.HtiInterSubframe && plp.HtiNumTiBlocks > 0)
            return "inter-subframe hybrid time interleaving";
        return null;
    }

    public static int CtiRows(L1DetailPlp plp) => ConvolutionalInterleaver<int>.RowsFor(plp.CtiDepth, plp.TiExtendedInterleaving)!.Value;
}

/// <summary>
/// The transmitting side of one PLP, for test signals: Baseband Packets coded into FEC Blocks,
/// time interleaved, and cut into each subframe's share of cells, filling in the L1-Detail fields
/// that describe where the FEC Blocks lie (A/322 §9.3.4, §9.3.9).
/// </summary>
public sealed class PlpTransmitter
{
    private readonly Func<byte[]> _packets;
    private readonly Queue<Complex> _pending = new();
    private ConvolutionalInterleaver<Complex>? _cti;
    private PlpCoding? _coding;

    /// <param name="packets">Supplies Baseband Packets of the PLP's K_payload/8 bytes, header included.</param>
    public PlpTransmitter(Func<byte[]> packets) => _packets = packets;

    /// <summary>FEC Blocks made so far.</summary>
    public int Blocks { get; private set; }

    /// <summary>The PLP's cells for one subframe, <see cref="L1DetailPlp.Size"/> of them; sets the FEC Block fields of <paramref name="plp"/>.</summary>
    public Complex[] Next(L1DetailPlp plp)
    {
        if (PlpSupport.Problem(plp) is { } problem)
            throw new NotSupportedException(problem);
        var coding = PlpCoding.From(plp.FecType, plp.Mod, plp.Cod)!;
        if (_coding is not null && _coding != coding)
            throw new InvalidOperationException("The PLP's coding changed.");
        _coding = coding;
        var codec = PlpBlockCodec.For(coding);
        var output = new Complex[plp.Size];

        switch (plp.TiMode)
        {
            case 0:
                plp.FecBlockStart = _pending.Count < plp.Size ? _pending.Count : PlpSupport.NoFecBlockStart;
                for (int i = 0; i < output.Length; i++)
                    output[i] = Take(codec);
                break;

            case 1:
            {
                int rows = PlpSupport.CtiRows(plp);
                if (_cti is null)
                {
                    _cti = new ConvolutionalInterleaver<Complex>(rows, false);
                    int eta = coding.BitsPerCell;
                    var bits = L1Scrambler.Sequence((int)(_cti.Memory * eta));
                    var constellation = PlpConstellation.For(coding.Modulation, coding.Rate);
                    var cells = new Complex[_cti.Memory];
                    for (int q = 0; q < cells.Length; q++)
                        cells[q] = constellation.Point(bits.AsSpan(q * eta, eta));
                    _cti.Fill(cells);
                }
                int c = _pending.Count;
                plp.CtiStartRow = _cti.Row;
                plp.CtiFecBlockStart = c + (rows * ((_cti.Row + c) % rows));
                for (int i = 0; i < output.Length; i++)
                    output[i] = _cti.Push(Take(codec));
                break;
            }

            default:
            {
                if (plp.Size % codec.Cells != 0)
                    throw new ArgumentException("An HTI PLP holds whole FEC Blocks in each subframe.");
                int blocks = plp.Size / codec.Cells;
                int tiBlocks = plp.HtiNumTiBlocks + 1;
                plp.HtiNumFecBlocks = [blocks - 1];
                if (blocks > plp.HtiNumFecBlocksMax + 1)
                    throw new ArgumentException("More FEC Blocks than L1D_plp_HTI_num_fec_blocks_max allows.");
                int maxColumns = (plp.HtiNumFecBlocksMax + tiBlocks) / tiBlocks;
                int n = 0;
                foreach (int size in HybridInterleaver.TiBlockSizes(blocks, tiBlocks))
                {
                    var cells = new Complex[size * codec.Cells];
                    for (int i = 0; i < cells.Length; i++)
                        cells[i] = Take(codec);
                    HybridInterleaver.InterleaveTiBlock(cells, codec.Cells, maxColumns, plp.HtiCellInterleaver).CopyTo(output, n);
                    n += cells.Length;
                }
                break;
            }
        }
        return output;
    }

    private Complex Take(PlpBlockCodec codec)
    {
        if (_pending.Count == 0)
        {
            foreach (var cell in codec.Encode(_packets()))
                _pending.Enqueue(cell);
            Blocks++;
        }
        return _pending.Dequeue();
    }
}

/// <summary>
/// The receiving side of one PLP (A/322 §6, §7.1): takes the PLP's cells from each subframe,
/// undoes the time interleaving, finds the FEC Blocks from the L1-Detail fields and decodes them
/// into Baseband Packets. Its interleaver memory runs on from one subframe to the next as long as
/// they arrive without a gap.
/// </summary>
public sealed class PlpReceiver
{
    private readonly List<SoftCell> _stream = [];
    private long _streamBase;          // stream index of _stream[0]
    private long _nextBlock = -1;      // stream index where the next FEC Block starts, −1 unknown
    private long _validFrom;           // stream index from which deinterleaved cells are real
    private ConvolutionalInterleaver<SoftCell>? _cti;
    private string? _signature;

    /// <summary>FEC Blocks decoded, and how many of them the outer code (or LDPC alone) rejected.</summary>
    public int Blocks { get; private set; }

    public int FailedBlocks { get; private set; }

    /// <summary>FEC Blocks passed over because <see cref="MaxBlocksPerSubframe"/> was reached.</summary>
    public int SkippedBlocks { get; private set; }

    /// <summary>The most FEC Blocks decoded per subframe (LDPC is costly); 0 for no limit.</summary>
    public int MaxBlocksPerSubframe { get; set; }

    /// <summary>Failed FEC Blocks in a row after which the rest of the subframe is passed over; 0 never.</summary>
    public int GiveUpAfter { get; set; } = 3;

    /// <summary>LDPC iterations per FEC Block.</summary>
    public int MaxIterations { get; set; } = 30;

    /// <summary>
    /// Time the next <see cref="Push"/> may spend decoding before passing over the rest of its FEC
    /// Blocks; null for no limit. A block already started is finished.
    /// </summary>
    public TimeSpan? TimeBudget { get; set; }

    /// <summary>Why the last subframe's cells could not be used, if they could not.</summary>
    public string? Problem { get; private set; }

    public void Reset()
    {
        _stream.Clear();
        _streamBase = 0;
        _nextBlock = -1;
        _validFrom = 0;
        _cti = null;
        _signature = null;
    }

    /// <summary>
    /// Takes the PLP's cells of one subframe, in PLP order. <paramref name="continuous"/> is false
    /// when subframes carrying this PLP may have been missed since the last call. Returns what
    /// each completed FEC Block gave, in order; a gap is a null entry.
    /// </summary>
    public List<PlpBlockResult?> Push(L1DetailPlp plp, IReadOnlyList<SoftCell> cells, bool continuous)
    {
        var results = new List<PlpBlockResult?>();
        Problem = PlpSupport.Problem(plp);
        if (Problem is not null)
        {
            Reset();
            return results;
        }
        var coding = PlpCoding.From(plp.FecType, plp.Mod, plp.Cod)!;
        var codec = PlpBlockCodec.For(coding);
        int n = codec.Cells;
        string signature = $"{plp.FecType}/{plp.Mod}/{plp.Cod}/{plp.TiMode}/{plp.CtiDepth}/{plp.TiExtendedInterleaving}/{plp.HtiNumTiBlocks}/{plp.HtiCellInterleaver}";
        if (!continuous || signature != _signature)
        {
            if (_signature is not null)
                results.Add(null);
            Reset();
            _signature = signature;
        }

        var blocks = new List<SoftCell[]>();
        switch (plp.TiMode)
        {
            case 0:
            {
                long start = _streamBase + _stream.Count;
                _stream.AddRange(cells);
                if (plp.FecBlockStart != PlpSupport.NoFecBlockStart)
                    Align(start + plp.FecBlockStart, n, results);
                break;
            }
            case 1:
            {
                int rows = PlpSupport.CtiRows(plp);
                if (_cti is null || _cti.Row != plp.CtiStartRow)
                {
                    if (_cti is not null)
                        results.Add(null);
                    _cti = new ConvolutionalInterleaver<SoftCell>(rows, true);
                    _cti.Clear(default);
                    _cti.Row = plp.CtiStartRow;
                    _validFrom = _streamBase + _stream.Count + ((long)rows * (rows - 1));
                }
                long start = _streamBase + _stream.Count;
                foreach (var cell in cells)
                    _stream.Add(_cti.Push(cell));
                int f = plp.CtiFecBlockStart;
                long c = f - ((long)rows * ((plp.CtiStartRow + f) % rows));
                Align(start + c + ((long)rows * (rows - 1)), n, results);
                break;
            }
            default:
            {
                int count = plp.HtiNumFecBlocks.Count > 0 ? plp.HtiNumFecBlocks[0] + 1 : 0;
                if (count * n != cells.Count)
                {
                    Problem = "HTI PLP size is not its FEC Blocks";
                    Reset();
                    return results;
                }
                int tiBlocks = plp.HtiNumTiBlocks + 1;
                int maxColumns = (plp.HtiNumFecBlocksMax + tiBlocks) / tiBlocks;
                int offset = 0;
                foreach (int size in HybridInterleaver.TiBlockSizes(count, tiBlocks))
                {
                    var ti = new SoftCell[size * n];
                    for (int i = 0; i < ti.Length; i++)
                        ti[i] = cells[offset + i];
                    offset += ti.Length;
                    var plain = HybridInterleaver.DeinterleaveTiBlock(ti, n, maxColumns, plp.HtiCellInterleaver);
                    for (int b = 0; b < size; b++)
                        blocks.Add(plain.AsSpan(b * n, n).ToArray());
                }
                break;
            }
        }

        if (plp.TiMode != 2)
        {
            while (_nextBlock >= 0 && _nextBlock + n <= _streamBase + _stream.Count)
            {
                int from = (int)(_nextBlock - _streamBase);
                if (_nextBlock >= _validFrom && from >= 0)
                    blocks.Add(_stream.GetRange(from, n).ToArray());
                _nextBlock += n;
            }
            // Keep only what the next block needs.
            long keep = _nextBlock >= 0 ? _nextBlock : _streamBase + _stream.Count - n;
            int drop = (int)Math.Clamp(keep - _streamBase, 0, _stream.Count);
            _stream.RemoveRange(0, drop);
            _streamBase += drop;
        }

        int decoded = 0, failedInRow = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var values = new Complex[n];
        var weights = new float[n];
        foreach (var block in blocks)
        {
            if ((MaxBlocksPerSubframe > 0 && decoded >= MaxBlocksPerSubframe) || (GiveUpAfter > 0 && failedInRow >= GiveUpAfter)
                || (TimeBudget is { } budget && clock.Elapsed >= budget))
            {
                SkippedBlocks++;
                if (results.Count == 0 || results[^1] is not null)
                    results.Add(null);
                continue;
            }
            for (int i = 0; i < n; i++)
            {
                values[i] = block[i].Value;
                weights[i] = block[i].Weight;
            }
            var result = codec.Decode(values, weights, MaxIterations);
            decoded++;
            Blocks++;
            if (result.OuterOk)
                failedInRow = 0;
            else
            {
                FailedBlocks++;
                failedInRow++;
            }
            results.Add(result);
        }
        return results;
    }

    /// <summary>Takes a FEC Block start the signalling gives; a different phase from the one followed so far restarts the count.</summary>
    private void Align(long start, int n, List<PlpBlockResult?> results)
    {
        if (_nextBlock >= 0 && ((start - _nextBlock) % n + n) % n == 0)
            return;
        if (_nextBlock >= 0)
            results.Add(null);
        _nextBlock = start;
        while (_nextBlock - n >= _streamBase)
            _nextBlock -= n; // earlier whole blocks still held are usable too
    }
}
