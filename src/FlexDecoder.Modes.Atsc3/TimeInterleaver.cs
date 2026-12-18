using System.Collections.Concurrent;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The convolutional time interleaver of CTI mode (A/322 §7.1.4) and its inverse: N_rows delay
/// lines, line k holding k cells at the transmitter (N_rows − 1 − k at the receiver), both
/// commutators moving down one line per cell. End to end every cell is delayed N_rows·(N_rows − 1)
/// cells.
/// </summary>
public sealed class ConvolutionalInterleaver<T>
{
    private readonly T[][] _lines;
    private readonly int[] _next;

    /// <param name="rows">N_rows.</param>
    /// <param name="deinterleave">True for the receiver's inverse.</param>
    public ConvolutionalInterleaver(int rows, bool deinterleave)
    {
        Rows = rows;
        _lines = new T[rows][];
        _next = new int[rows];
        for (int k = 0; k < rows; k++)
            _lines[k] = new T[deinterleave ? rows - 1 - k : k];
    }

    /// <summary>A/322 Table 9.26: N_rows for L1D_plp_CTI_depth, with or without extended interleaving.</summary>
    public static int? RowsFor(int depth, bool extended) => depth switch
    {
        0 => 512,
        1 => 724,
        2 => extended ? 1254 : 887,
        3 => extended ? 1448 : 1024,
        _ => null,
    };

    public int Rows { get; }

    /// <summary>The line the commutators are on.</summary>
    public int Row { get; set; }

    /// <summary>Cells held: N_rows·(N_rows − 1)/2.</summary>
    public long Memory => (long)Rows * (Rows - 1) / 2;

    /// <summary>Writes a cell into the current line and returns the one it pushes out.</summary>
    public T Push(T cell)
    {
        var line = _lines[Row];
        T output;
        if (line.Length == 0)
            output = cell;
        else
        {
            int p = _next[Row];
            output = line[p];
            line[p] = cell;
            _next[Row] = p + 1 == line.Length ? 0 : p + 1;
        }
        Row = Row + 1 == Rows ? 0 : Row + 1;
        return output;
    }

    /// <summary>
    /// Loads the transmitter's delay elements (§7.1.4.2): cell g_q fills them line by line from
    /// line 1, left (newest) to right (oldest).
    /// </summary>
    public void Fill(IReadOnlyList<T> cells)
    {
        int q = 0;
        for (int k = 1; k < Rows; k++)
        {
            var line = _lines[k];
            for (int i = 0; i < line.Length; i++)
                line[line.Length - 1 - i] = cells[q++];
            _next[k] = 0;
        }
    }

    /// <summary>Sets every delay element to <paramref name="value"/>.</summary>
    public void Clear(T value)
    {
        foreach (var line in _lines)
            Array.Fill(line, value);
        Array.Clear(_next);
        Row = 0;
    }
}

/// <summary>
/// The hybrid time interleaver of HTI mode (A/322 §7.1.5): the cell interleaver within each FEC
/// Block, the twisted block interleaver across a TI Block, and how an interleaving frame splits
/// into TI Blocks. The convolutional delay line of inter-subframe interleaving (N_IU &gt; 1) is not
/// modelled.
/// </summary>
public static class HybridInterleaver
{
    private static readonly ConcurrentDictionary<int, int[]> BasePermutations = new();

    /// <summary>§7.1.5.2: the basic permutation L_0(j) for FEC Blocks of <paramref name="cells"/> cells.</summary>
    public static int[] BasePermutation(int cells) => BasePermutations.GetOrAdd(cells, n =>
    {
        int nd = (int)Math.Ceiling(Math.Log2(n));
        int[] taps = nd switch
        {
            11 => [0, 3],
            12 => [0, 2],
            13 => [0, 1, 4, 6],
            14 => [0, 1, 4, 5, 9, 11],
            15 => [0, 1, 2, 12],
            _ => throw new ArgumentOutOfRangeException(nameof(cells), "FEC Blocks here are 1350 to 32400 cells."),
        };
        var result = new int[n];
        int lower = 0, p = 0; // S_i[N_d − 2 … 0]
        for (int i = 0; i < (1 << nd) && p < n; i++)
        {
            if (i == 2)
                lower = 1;
            else if (i > 2)
            {
                int top = 0;
                foreach (int t in taps)
                    top ^= (lower >> t) & 1;
                lower = (lower >> 1) | (top << (nd - 2));
            }
            int value = ((i & 1) << (nd - 1)) | lower;
            if (value < n)
                result[p++] = value;
        }
        if (p != n)
            throw new InvalidOperationException("Cell interleaver produced too few addresses.");
        return result;
    });

    /// <summary>§7.1.5.2: the shifts P(r) for the first <paramref name="blocks"/> FEC Blocks of a TI Block.</summary>
    public static int[] Shifts(int cells, int blocks)
    {
        int nd = (int)Math.Ceiling(Math.Log2(cells));
        var shifts = new int[blocks];
        int k = 0;
        for (int r = 0; r < blocks; r++)
        {
            while (true)
            {
                int reversed = 0;
                for (int b = 0; b < nd; b++)
                    reversed |= ((k >> b) & 1) << (nd - 1 - b);
                k++;
                if (reversed < cells)
                {
                    shifts[r] = reversed;
                    break;
                }
            }
        }
        return shifts;
    }

    /// <summary>§7.1.5.2: cell j of interleaved FEC Block r is cell L_r(j) of the block before.</summary>
    public static T[] InterleaveCells<T>(ReadOnlySpan<T> block, int shift)
    {
        var l0 = BasePermutation(block.Length);
        var output = new T[block.Length];
        for (int j = 0; j < output.Length; j++)
            output[j] = block[(l0[j] + shift) % block.Length];
        return output;
    }

    public static T[] DeinterleaveCells<T>(ReadOnlySpan<T> block, int shift)
    {
        var l0 = BasePermutation(block.Length);
        var output = new T[block.Length];
        for (int j = 0; j < output.Length; j++)
            output[(l0[j] + shift) % block.Length] = block[j];
        return output;
    }

    /// <summary>§7.1.5.1: FEC Blocks in each of the N_TI TI Blocks of an interleaving frame of <paramref name="fecBlocks"/>, smaller first.</summary>
    public static int[] TiBlockSizes(int fecBlocks, int tiBlocks)
    {
        var sizes = new int[tiBlocks];
        int small = fecBlocks / tiBlocks, large = fecBlocks % tiBlocks;
        for (int s = 0; s < tiBlocks; s++)
            sizes[s] = s < tiBlocks - large ? small : small + 1;
        return sizes;
    }

    /// <summary>
    /// §7.1.5.4: the twisted block interleaver's read order. Entry i is the index, within the TI
    /// Block's <paramref name="fecBlocks"/>·N_r data cells (FEC Blocks one after another), of the
    /// i-th cell read out. <paramref name="columns"/> is N_FEC_TI_MAX; virtual blocks come first.
    /// </summary>
    public static int[] TwistedReadOrder(int rows, int columns, int fecBlocks)
    {
        int virtualBlocks = columns - fecBlocks;
        var order = new int[rows * fecBlocks];
        int n = 0;
        for (long i = 0; i < (long)rows * columns; i++)
        {
            int r = (int)(i % rows);
            int t = r % columns;
            int c = (int)((t + (i / rows)) % columns);
            if (c >= virtualBlocks)
                order[n++] = ((c - virtualBlocks) * rows) + r;
        }
        return order;
    }

    /// <summary>Interleaves one TI Block (FEC Blocks of <paramref name="cellsPerBlock"/> cells, one after another).</summary>
    public static T[] InterleaveTiBlock<T>(IReadOnlyList<T> cells, int cellsPerBlock, int maxBlocks, bool cellInterleaver)
    {
        int blocks = cells.Count / cellsPerBlock;
        var input = cells.ToArray();
        if (cellInterleaver)
        {
            var shifts = Shifts(cellsPerBlock, blocks);
            for (int r = 0; r < blocks; r++)
                InterleaveCells<T>(input.AsSpan(r * cellsPerBlock, cellsPerBlock), shifts[r]).CopyTo(input, r * cellsPerBlock);
        }
        var order = TwistedReadOrder(cellsPerBlock, maxBlocks, blocks);
        var output = new T[input.Length];
        for (int i = 0; i < order.Length; i++)
            output[i] = input[order[i]];
        return output;
    }

    public static T[] DeinterleaveTiBlock<T>(IReadOnlyList<T> cells, int cellsPerBlock, int maxBlocks, bool cellInterleaver)
    {
        int blocks = cells.Count / cellsPerBlock;
        var order = TwistedReadOrder(cellsPerBlock, maxBlocks, blocks);
        var output = new T[cells.Count];
        for (int i = 0; i < order.Length; i++)
            output[order[i]] = cells[i];
        if (cellInterleaver)
        {
            var shifts = Shifts(cellsPerBlock, blocks);
            for (int r = 0; r < blocks; r++)
                DeinterleaveCells<T>(output.AsSpan(r * cellsPerBlock, cellsPerBlock), shifts[r]).CopyTo(output, r * cellsPerBlock);
        }
        return output;
    }
}
