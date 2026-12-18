using System.Collections.Concurrent;
using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The pilots of data and subframe boundary symbols (A/322 §8.1): scattered pilots by pattern,
/// their boost (Table 9.16), the common continual pilots (Table D.1.1) and the additional
/// continual pilots that keep the data cell count the same in every data symbol (Table D.1.4).
/// </summary>
public static class SubframePilots
{
    /// <summary>Table 9.16: scattered pilot power, dB, by pattern code 0–15 (SP3_2 … SP32_4) and boost 0–4.</summary>
    private static readonly double[][] BoostDb =
    [
        [0, 0, 1.4, 2.2, 2.9], [0, 1.4, 2.9, 3.8, 4.4],
        [0, 0.6, 2.1, 3.0, 3.6], [0, 2.1, 3.6, 4.4, 5.1],
        [0, 1.6, 3.1, 4.0, 4.6], [0, 3.0, 4.5, 5.4, 6.0],
        [0, 2.2, 3.8, 4.6, 5.3], [0, 3.6, 5.1, 6.0, 6.6],
        [0, 3.2, 4.7, 5.6, 6.2], [0, 4.5, 6.0, 6.9, 7.5],
        [0, 3.8, 5.3, 6.2, 6.8], [0, 5.2, 6.7, 7.6, 8.2],
        [0, 4.7, 6.2, 7.1, 7.7], [0, 6.1, 7.6, 8.5, 9.1],
        [0, 5.4, 6.9, 7.7, 8.4], [0, 6.7, 8.2, 9.1, 9.7],
    ];

    /// <summary>
    /// Table D.1.4: additional continual pilots, relative carrier indices, by pattern code, for 32K,
    /// 16K and 8K. Negative values are the bracketed entries, left out when C_red_coeff is odd.
    /// </summary>
    private static readonly int[][][] Additional =
    [
        /* SP3_2  */ [[6939], [3471], [1731]],
        /* SP3_4  */ [[], [3471, 5778, 11469], [1731, 2886, 5733]],
        /* SP4_2  */ [[], [3460], [1732]],
        /* SP4_4  */ [[], [3460, 5768, 11452], [1732, 2888, 5724]],
        /* SP6_2  */ [[6942], [3462], [1734]],
        /* SP6_4  */ [[], [3462, 5772, 11466], [1734, 2892, 5730]],
        /* SP8_2  */ [[6920], [3464], [1736]],
        /* SP8_4  */ [[], [3464, 5776, 11448], [1736, 2896, 5720]],
        /* SP12_2 */ [[6924], [3468], [1740]],
        /* SP12_4 */ [[], [3468, 5784, 11460], [1740, 2904, 5748]],
        /* SP16_2 */ [[6928], [3472], [1744]],
        /* SP16_4 */ [[], [3472, 5792, 11440], [1744, -2912, -5744]],
        /* SP24_2 */ [[6936], [3480], []],
        /* SP24_4 */ [[], [3480, 5808, 11496], []],
        /* SP32_2 */ [[6944], [3488], [-1696]],
        /* SP32_4 */ [[], [3488, -5824, -11488], []],
    ];

    /// <summary>Table D.1.5: the 8K SP32_4 additional continual pilots by C_red_coeff.</summary>
    private static readonly int[][] Additional8kSp32x4 = [[1696, 2880, 5728], [], [1696], [1696, 2880], [1696, 2880, 5728]];

    /// <summary>Scattered pilot amplitude A_SP.</summary>
    public static double Amplitude(int pattern, int boost) => Math.Pow(10, BoostDb[pattern][Math.Clamp(boost, 0, 4)] / 20);

    /// <summary>The additional continual pilots, relative carrier indices.</summary>
    public static int[] AdditionalContinual(int fftSize, int pattern, int reduction)
    {
        if (fftSize == 8192 && pattern == 15)
            return Additional8kSp32x4[reduction];
        var list = Additional[pattern][fftSize switch { 32768 => 0, 16384 => 1, _ => 2 }];
        return [.. list.Where(k => k > 0 || reduction % 2 == 0).Select(Math.Abs)];
    }
}

/// <summary>Where the cells of one OFDM symbol after the preamble go, and its pilot values.</summary>
public sealed class SymbolLayout
{
    internal SymbolLayout(int fftSize, int carriers, int[] dataCarriers, (int Carrier, double Value)[] pilots, int nullHead, int nullTail)
    {
        FftSize = fftSize;
        Carriers = carriers;
        DataCarriers = dataCarriers;
        Pilots = pilots;
        NullHead = nullHead;
        NullTail = nullTail;
    }

    public int FftSize { get; }

    /// <summary>NoC.</summary>
    public int Carriers { get; }

    /// <summary>The data carriers in carrier order: null and active cells of a boundary symbol alike.</summary>
    public int[] DataCarriers { get; }

    /// <summary>Every pilot (scattered, continual, edge or boundary) with its value, by carrier.</summary>
    public (int Carrier, double Value)[] Pilots { get; }

    /// <summary>Null cells at the start and end of a boundary symbol's data cells (framing order).</summary>
    public int NullHead { get; }

    public int NullTail { get; }

    /// <summary>Cells available for PLP data.</summary>
    public int ActiveCells => DataCarriers.Length - NullHead - NullTail;

    /// <summary>FFT bin of relative carrier k.</summary>
    public int Bin(int k) => (k - ((Carriers - 1) / 2) + FftSize) % FftSize;
}

/// <summary>
/// The OFDM structure of one subframe (A/322 §7.2.6, §8.1): its symbols in order (optional
/// boundary symbols first and last, data symbols between), their data cells and pilots.
/// </summary>
public sealed class SubframeLayout
{
    private static readonly ConcurrentDictionary<(int, int, int, int, int), (int[] Common, int[] Additional)> ContinualCache = new();

    private readonly SymbolLayout[] _data;
    private readonly SymbolLayout? _boundary;

    public SubframeLayout(L1DetailSubframe s, int index, int preambleSymbols, int excessSamples)
    {
        Index = index;
        FftSize = L1Names.FftSize(s.FftSize) ?? throw new ArgumentException("Reserved FFT size.");
        if (s.GuardInterval is < 1 or > 12)
            throw new ArgumentException("Reserved guard interval.");
        if (s.ReducedCarriers > 4)
            throw new ArgumentException("Reserved carrier reduction.");
        var pattern = L1Names.PilotPattern(s.ScatteredPilotPattern) ?? throw new ArgumentException("Reserved or MIMO pilot pattern.");
        GuardInterval = L1Names.GuardIntervalSamples[s.GuardInterval];
        SymbolSamples = FftSize + GuardInterval + excessSamples;
        Dx = pattern.Dx;
        Dy = pattern.Dy;
        Reduction = s.ReducedCarriers;
        PilotAmplitude = SubframePilots.Amplitude(s.ScatteredPilotPattern, s.ScatteredPilotBoost);
        Symbols = s.NumOfdmSymbols + 1;
        SbsFirst = s.SbsFirst;
        SbsLast = s.SbsLast && Symbols > (s.SbsFirst ? 1 : 0);
        FrequencyInterleaved = s.FrequencyInterleaver;
        FiSymbolOffset = index == 0 ? preambleSymbols : 0;

        int unit = FftSize / 8192 * 96;
        Carriers = (FftSize / 8192 * 6912) + 1 - (Reduction * unit);
        int offset = Reduction * unit / 2;
        var (common, additional) = ContinualCache.GetOrAdd((FftSize, Dx, Dy, Reduction, s.ScatteredPilotPattern), _ =>
        {
            int step = 32768 / FftSize;
            var cp = new SortedSet<int>();
            var cp32 = PreambleSymbolLayout.Cp32;
            for (int i = 0; i < cp32.Length / step; i++)
            {
                int k = ((cp32[i * step] + step - 1) / step) - offset;
                if (k >= 0 && k < Carriers)
                    cp.Add(k);
            }
            var extra = SubframePilots.AdditionalContinual(FftSize, s.ScatteredPilotPattern, Reduction).Where(k => k < Carriers).ToArray();
            return ([.. cp], extra);
        });
        CommonContinual = common;
        AdditionalContinual = additional;

        _data = new SymbolLayout[Dy];
        for (int l = 0; l < Dy; l++)
            _data[l] = Build(l, false, 0);
        DataCells = _data[0].DataCarriers.Length;
        if (_data.Any(d => d.DataCarriers.Length != DataCells))
            throw new InvalidOperationException("Data symbols differ in data cell count.");
        if (SbsFirst || SbsLast)
        {
            int total = Build(0, true, 0).DataCarriers.Length;
            if (s.SbsNullCells > total)
                throw new ArgumentException("More null cells than boundary symbol data cells.");
            _boundary = Build(0, true, s.SbsNullCells);
        }
    }

    public int Index { get; }
    public int FftSize { get; }
    public int GuardInterval { get; }

    /// <summary>FFT size + guard interval + excess samples: the length of every symbol here.</summary>
    public int SymbolSamples { get; }

    public int Dx { get; }
    public int Dy { get; }
    public int Reduction { get; }
    public int Carriers { get; }

    /// <summary>A_SP.</summary>
    public double PilotAmplitude { get; }

    public int Symbols { get; }
    public bool SbsFirst { get; }
    public bool SbsLast { get; }
    public bool FrequencyInterleaved { get; }

    /// <summary>The frequency interleaver counts symbols from the first preamble symbol in subframe 0, from 0 in the others.</summary>
    public int FiSymbolOffset { get; }

    public int[] CommonContinual { get; }
    public int[] AdditionalContinual { get; }

    /// <summary>Data cells per data symbol (Tables 7.3, 7.4).</summary>
    public int DataCells { get; }

    /// <summary>Total data cells (null and active) per boundary symbol (Tables 7.5, 7.6), or 0 without them.</summary>
    public int BoundaryCells => _boundary?.DataCarriers.Length ?? 0;

    public bool IsBoundary(int j) => (j == 0 && SbsFirst) || (j == Symbols - 1 && SbsLast);

    /// <summary>The layout of symbol <paramref name="j"/> of the subframe.</summary>
    public SymbolLayout Symbol(int j) => IsBoundary(j) ? _boundary! : _data[j % Dy];

    /// <summary>PLP cells the subframe's own symbols hold.</summary>
    public int SymbolCells => Enumerable.Range(0, Symbols).Sum(j => Symbol(j).ActiveCells);

    /// <summary>True when carrier k is a scattered pilot in data symbol j.</summary>
    public bool IsScattered(int k, int j) => k % (Dx * Dy) == Dx * (j % Dy);

    private SymbolLayout Build(int l, bool boundary, int nullCells)
    {
        double acp = PreambleSymbolLayout.ContinualPilotAmplitude;
        var r = PreambleSymbolLayout.ReferenceSequence(Carriers);
        var pilots = new SortedDictionary<int, double>();
        void Add(int k, double a) => pilots.TryAdd(k, 2 * a * (0.5 - r[k]));
        foreach (int k in CommonContinual)
            Add(k, acp);
        foreach (int k in AdditionalContinual)
            Add(k, PilotAmplitude);
        Add(0, PilotAmplitude);
        Add(Carriers - 1, PilotAmplitude);
        for (int k = 0; k < Carriers; k++)
            if (boundary ? k % Dx == 0 : IsScattered(k, l))
                Add(k, PilotAmplitude);
        var data = Enumerable.Range(0, Carriers).Where(k => !pilots.ContainsKey(k)).ToArray();
        return new SymbolLayout(FftSize, Carriers, data, [.. pilots.Select(p => (p.Key, p.Value))], nullCells / 2, nullCells - (nullCells / 2));
    }
}

/// <summary>
/// The time and cell structure of a whole frame after its bootstrap, from the L1 signalling: the
/// preamble symbols, the PLP cells left in the last of them, and every subframe.
/// </summary>
public sealed class FrameLayout
{
    private FrameLayout(PreambleParameters p, L1Basic basic, L1Detail detail)
    {
        Preamble = p;
        PreambleSymbols = basic.PreambleSymbols;
        var layouts = PreambleMapping.Layouts(p, PreambleSymbols, basic.PreambleReducedCarriers);
        int l1 = L1Fec.For(false, p.L1BasicMode).Cells + basic.L1DetailTotalCells;
        int before = layouts.Take(PreambleSymbols - 1).Sum(x => x.DataCells);
        int last = layouts[^1].DataCells;
        int used = Math.Max(0, l1 - before);
        if (used > last)
            throw new ArgumentException("L1 signalling is larger than the preamble.");
        PreambleSpareOffset = used;
        PreambleSpareCells = last - used;

        int excess = basic.FrameLengthMode == 0 ? basic.ExcessSamplesPerSymbol : 0;
        Subframes = detail.Subframes.Select((s, i) => new SubframeLayout(s, i, PreambleSymbols, excess)).ToArray();
        SubframeStarts = new long[Subframes.Length];
        long t = (long)PreambleSymbols * (p.FftSize + p.GuardIntervalSamples);
        for (int i = 0; i < Subframes.Length; i++)
        {
            SubframeStarts[i] = t;
            t += (long)Subframes[i].Symbols * Subframes[i].SymbolSamples;
        }
        Length = t;
    }

    /// <summary>The layout, or null with the reason when the frame uses something not supported.</summary>
    public static FrameLayout? Create(PreambleParameters p, L1Basic basic, L1Detail detail, out string? problem)
    {
        problem = Unsupported(basic, detail);
        if (problem is not null)
            return null;
        try
        {
            return new FrameLayout(p, basic, detail);
        }
        catch (ArgumentException e)
        {
            problem = e.Message;
            return null;
        }
    }

    private static string? Unsupported(L1Basic basic, L1Detail detail)
    {
        if ((basic.PaprReduction & 1) != 0)
            return "tone reservation (its reserved carriers are not modelled)";
        foreach (var s in detail.Subframes)
            if (s.Mimo)
                return "a MIMO subframe";
        return null;
    }

    public PreambleParameters Preamble { get; }
    public int PreambleSymbols { get; }

    /// <summary>Where the PLP cells start in the last preamble symbol's data cells, and how many there are.</summary>
    public int PreambleSpareOffset { get; }

    public int PreambleSpareCells { get; }

    public SubframeLayout[] Subframes { get; }

    /// <summary>First sample of each subframe, counted from the start of the preamble.</summary>
    public long[] SubframeStarts { get; }

    /// <summary>Samples from the start of the preamble to the end of the last subframe.</summary>
    public long Length { get; }

    /// <summary>First sample of symbol <paramref name="j"/> of subframe <paramref name="s"/>, from the start of the preamble.</summary>
    public long SymbolStart(int s, int j) => SubframeStarts[s] + ((long)j * Subframes[s].SymbolSamples);

    /// <summary>All the data cells of subframe <paramref name="s"/> that PLPs may use.</summary>
    public int SubframeCells(int s) => (s == 0 ? PreambleSpareCells : 0) + Subframes[s].SymbolCells;
}

/// <summary>Cell multiplexing (A/322 §7.2.6, §7.2.7): where each PLP's cells sit in its subframe.</summary>
public static class CellMultiplexer
{
    /// <summary>The subframe data cell index of each of the PLP's cells, in PLP order.</summary>
    public static int[] Indices(L1DetailPlp plp)
    {
        var result = new int[plp.Size];
        if (plp.Layer != 0 || plp.Type == 0)
        {
            for (int k = 0; k < result.Length; k++)
                result[k] = plp.Start + k;
            return result;
        }
        int subslices = plp.NumSubslices + 1;
        int slice = Math.Max(1, plp.Size / subslices);
        for (int k = 0; k < result.Length; k++)
            result[k] = plp.Start + (k / slice * plp.SubsliceInterval) + (k % slice);
        return result;
    }

    /// <summary>The dummy modulation values (§7.2.6.5): Re = 1 − 2·b_i of the Baseband Packet scrambling sequence.</summary>
    public static Complex[] Dummy(int count)
    {
        var b = L1Scrambler.Sequence(count);
        var cells = new Complex[count];
        for (int i = 0; i < count; i++)
            cells[i] = new Complex(1 - (2 * b[i]), 0);
        return cells;
    }
}
