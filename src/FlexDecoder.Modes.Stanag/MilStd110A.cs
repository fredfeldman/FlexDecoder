namespace FlexDecoder.Modes.Stanag;

/// <summary>Interleaver setting of a MIL-STD-188-110A transmission.</summary>
public enum MilStd110AInterleave
{
    /// <summary>Bypassed (0.0 s). Sent with the short setting's D1/D2, so a receiver cannot tell it from <see cref="Short"/>.</summary>
    Zero,

    /// <summary>0.6 s.</summary>
    Short,

    /// <summary>4.8 s.</summary>
    Long,
}

/// <summary>A MIL-STD-188-110A serial-tone data rate and interleaver (fixed-frequency operation).</summary>
public sealed record MilStd110AMode(int BitRate, MilStd110AInterleave Interleave)
{
    /// <summary>Every rate and setting the decoder handles (4800 bps has no long setting).</summary>
    public static IReadOnlyList<MilStd110AMode> All { get; } =
    [
        .. new[] { 75, 150, 300, 600, 1200, 2400 }.SelectMany(r => new[]
        {
            new MilStd110AMode(r, MilStd110AInterleave.Short), new MilStd110AMode(r, MilStd110AInterleave.Long), new MilStd110AMode(r, MilStd110AInterleave.Zero),
        }),
        new(4800, MilStd110AInterleave.Short), new(4800, MilStd110AInterleave.Zero),
    ];

    /// <summary>Convolutionally coded (all rates but 4800).</summary>
    public bool Coded => BitRate < 4800;

    /// <summary>With an interleaver (none at 4800 bps or the zero setting).</summary>
    public bool Interleaved => Coded && Interleave != MilStd110AInterleave.Zero;

    /// <summary>Bits per channel symbol (table XI; 75 bps sends a dibit per 32 symbols).</summary>
    public int BitsPerSymbol => BitRate switch { >= 2400 => 3, 1200 or 75 => 2, _ => 1 };

    /// <summary>Each pair of coded bits is sent this often (300: 2, 150: 4).</summary>
    public int Repetition => BitRate switch { 300 => 2, 150 => 4, _ => 1 };

    /// <summary>Unknown (data) symbols per frame: 32 at 2400/4800, 20 at 150–1200; at 75 bps everything (sets of 32).</summary>
    public int UnknownSymbols => BitRate switch { >= 2400 => 32, 75 => 32, _ => 20 };

    /// <summary>Known (probe) symbols per frame: 16 at 2400/4800, 20 at 150–1200, none at 75 bps.</summary>
    public int KnownSymbols => BitRate switch { >= 2400 => 16, 75 => 0, _ => 20 };

    public int FrameSymbols => UnknownSymbols + KnownSymbols;

    /// <summary>Preamble segments of 200 ms: 3, or 24 for the long interleaver.</summary>
    public int PreambleSegments => Interleave == MilStd110AInterleave.Long ? 24 : 3;

    /// <summary>Data symbols per interleaver block (the D1/D2 probes come before each new block): 1440 or 11520.</summary>
    public int BlockSymbols => Interleave == MilStd110AInterleave.Long ? 11520 : 1440;

    /// <summary>Interleaver rows (table X).</summary>
    public int Rows => BitRate == 75 ? (Interleave == MilStd110AInterleave.Long ? 20 : 10) : 40;

    /// <summary>Interleaver columns (table X).</summary>
    public int Columns
    {
        get
        {
            var shortColumns = BitRate switch { 2400 => 72, 1200 => 36, 75 => 9, _ => 18 };
            return Interleave == MilStd110AInterleave.Long ? shortColumns * (BitRate == 75 ? 4 : 8) : shortColumns;
        }
    }

    /// <summary>Row step when loading: 9, or 7 at 75 bps.</summary>
    public int LoadStep => BitRate == 75 ? 7 : 9;

    /// <summary>Column step back when fetching: 17, or 7 at 75 bps.</summary>
    public int FetchStep => BitRate == 75 ? 7 : 17;

    /// <summary>Coded bits per interleaver block (rows × columns), or per 1440 symbols without one.</summary>
    public int BlockBits => Interleaved ? Rows * Columns
        : BitRate == 75 ? BlockSymbols / 32 * 2
        : BlockSymbols / FrameSymbols * UnknownSymbols * BitsPerSymbol;

    /// <summary>D1 and D2 (table XV), or null for a combination this decoder does not send.</summary>
    public (int D1, int D2) Designators => MilStd110A.Designators(BitRate, Interleave == MilStd110AInterleave.Long);

    public override string ToString() => BitRate == 4800 ? "4800 bps uncoded"
        : $"{BitRate} bps, {Interleave switch { MilStd110AInterleave.Long => "long", MilStd110AInterleave.Short => "short", _ => "no" }} interleaver";
}

/// <summary>
/// MIL-STD-188-110A serial (single-tone) waveform, fixed-frequency operation: 2400 Bd 8-PSK on
/// 1800 Hz. A preamble of 3 (or 24 for the long interleaver) 200 ms segments of 15 channel
/// symbols (0 1 3 0 1 3 1 2 0 D1 D2 C1 C2 C3 0), each sent as 32 tribits and scrambled by a
/// 32-symbol sequence; then frames of unknown (data) and known (probe) symbols scrambled by a
/// 160-symbol sequence; data K=7 rate-½ coded (repeated at 150/300 bps) and block interleaved.
/// <para>
/// Source: MIL-STD-188-110B (27 April 2000, approved for public release), section 5.3.2, which
/// carries 110A's serial-tone waveform unchanged: tables VIII–XIX, figures 4–6. The data
/// scrambler's taps are read from figure 6's drawing (bits move from the right towards the left;
/// the leftmost cell feeds the rightmost and the adders after cells 5, 7 and 10 counted from the
/// left; the output is cells 9, 10, 11 as MSB, middle, LSB).
/// </para>
/// </summary>
public static class MilStd110A
{
    public const double SymbolRate = 2400;

    public const double CarrierHz = 1800;

    /// <summary>Symbols in a preamble segment: 15 channel symbols of 32.</summary>
    public const int SegmentSymbols = 15 * 32;

    /// <summary>The known channel symbols that open every segment.</summary>
    public static IReadOnlyList<int> SegmentStart { get; } = [0, 1, 3, 0, 1, 3, 1, 2, 0];

    /// <summary>End of message, most significant bit first.</summary>
    public const uint EndOfMessage = 0x4B65A5B2;

    /// <summary>Zero bits after the EOM to flush the coder (then the interleaver block is filled with zeros).</summary>
    public const int CoderFlushBits = 144;

    /// <summary>Sync preamble scrambling sequence (5.3.2.3.8.2), restarted every 32 symbols.</summary>
    public static IReadOnlyList<int> SyncScrambler { get; } =
        [7, 4, 3, 0, 5, 1, 5, 0, 2, 2, 1, 1, 5, 7, 4, 3, 5, 0, 2, 6, 2, 1, 6, 2, 0, 0, 5, 0, 5, 2, 6, 6];

    /// <summary>Data scrambling sequence (5.3.2.3.8.1), 160 symbols, restarting at the data phase.</summary>
    public static IReadOnlyList<int> DataScrambler { get; } = BuildDataScrambler();

    /// <summary>The 8 tribits that stand for a 3-bit channel symbol in the preamble (table XVII), repeated 4 times.</summary>
    private static readonly int[][] PreamblePatterns =
    [
        [0, 0, 0, 0, 0, 0, 0, 0], [0, 4, 0, 4, 0, 4, 0, 4], [0, 0, 4, 4, 0, 0, 4, 4], [0, 4, 4, 0, 0, 4, 4, 0],
        [0, 0, 0, 0, 4, 4, 4, 4], [0, 4, 0, 4, 4, 0, 4, 0], [0, 0, 4, 4, 4, 4, 0, 0], [0, 4, 4, 0, 4, 0, 0, 4],
    ];

    /// <summary>The 32 tribits (before scrambling) for preamble channel symbol <paramref name="value"/> (0…7).</summary>
    public static int[] PreambleSymbol(int value) => [.. Enumerable.Repeat(PreamblePatterns[value], 4).SelectMany(p => p)];

    /// <summary>The 16 probe tribits standing for D1 or D2 before a new interleaver block (the pattern twice).</summary>
    public static int[] DesignatorProbe(int value) => [.. PreamblePatterns[value], .. PreamblePatterns[value]];

    /// <summary>75 bps: the 32 tribits for a dibit value (table XIV a, or b for the last set of each interleaver block).</summary>
    public static int[] WalshSet(int value, bool exceptional)
    {
        var p = PreamblePatterns[value]; // 00, 01, 10, 11 are table XVII's 000…011 halves
        var normal = p[..4];
        int[] half = exceptional ? [.. normal, .. PreamblePatterns[value + 4][4..]] : [.. normal, .. normal];
        return [.. Enumerable.Repeat(half, 4).SelectMany(h => h)];
    }

    /// <summary>Preamble count (C1, C2, C3) for <paramref name="count"/> segments to go: each two-bit part with a 1 put in front (table XVI).</summary>
    public static (int C1, int C2, int C3) Count(int count) =>
        (4 | ((count >> 4) & 3), 4 | ((count >> 2) & 3), 4 | (count & 3));

    /// <summary>Segments to go from a received (C1, C2, C3), or −1 if a symbol is not a count symbol.</summary>
    public static int Count(int c1, int c2, int c3) =>
        c1 < 4 || c2 < 4 || c3 < 4 ? -1 : ((c1 & 3) << 4) | ((c2 & 3) << 2) | (c3 & 3);

    /// <summary>D1, D2 for a rate (table XV).</summary>
    public static (int D1, int D2) Designators(int bitRate, bool longInterleave) => (bitRate, longInterleave) switch
    {
        (4800, false) => (7, 6),
        (2400, false) => (6, 4),
        (1200, false) => (6, 5),
        (600, false) => (6, 6),
        (300, false) => (6, 7),
        (150, false) => (7, 4),
        (75, false) => (7, 5),
        (2400, true) => (4, 4),
        (1200, true) => (4, 5),
        (600, true) => (4, 6),
        (300, true) => (4, 7),
        (150, true) => (5, 4),
        (75, true) => (5, 5),
        _ => throw new ArgumentOutOfRangeException(nameof(bitRate)),
    };

    /// <summary>The rate D1, D2 announce (short covers the zero setting too); null if none or 2400 bps secure voice (7, 7).</summary>
    public static MilStd110AMode? FromDesignators(int d1, int d2)
    {
        foreach (var rate in new[] { 4800, 2400, 1200, 600, 300, 150, 75 })
        {
            foreach (var longInterleave in new[] { false, true })
            {
                if (rate == 4800 && longInterleave)
                {
                    continue;
                }

                if (Designators(rate, longInterleave) == (d1, d2))
                {
                    return new MilStd110AMode(rate, longInterleave ? MilStd110AInterleave.Long : MilStd110AInterleave.Short);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Modified-Gray decoding (tables XII, XIII) then symbol formation (figure 5): the tribit
    /// number for a channel symbol of 1, 2 or 3 bits (first bit most significant).
    /// </summary>
    public static int Tribit(int value, int bits) => bits switch
    {
        1 => value * 4,
        2 => new[] { 0, 1, 3, 2 }[value] * 2,
        3 => new[] { 0, 1, 3, 2, 7, 6, 4, 5 }[value],
        _ => throw new ArgumentOutOfRangeException(nameof(bits)),
    };

    /// <summary>For each tribit number, the channel bits it carries (first bit first), for <see cref="PskSoft"/>.</summary>
    public static int[][] Demap(int bits)
    {
        var table = new int[8][];
        for (var v = 0; v < 1 << bits; v++)
        {
            table[Tribit(v, bits)] = [.. Enumerable.Range(0, bits).Select(k => (v >> (bits - 1 - k)) & 1)];
        }

        return table;
    }

    private static int[] BuildDataScrambler()
    {
        // Cells numbered from the left of figure 6; loaded with BAD (101110101101) left to right.
        var cell = new int[12];
        const int start = 0xBAD;
        for (var i = 0; i < 12; i++)
        {
            cell[i] = (start >> (11 - i)) & 1;
        }

        var sequence = new int[160];
        for (var n = 0; n < sequence.Length; n++)
        {
            for (var shift = 0; shift < 8; shift++)
            {
                var feedback = cell[0];
                for (var i = 0; i < 11; i++)
                {
                    cell[i] = cell[i + 1];
                }

                cell[11] = feedback;
                cell[5] ^= feedback;
                cell[7] ^= feedback;
                cell[10] ^= feedback;
            }

            sequence[n] = (4 * cell[9]) + (2 * cell[10]) + cell[11];
        }

        return sequence;
    }
}
