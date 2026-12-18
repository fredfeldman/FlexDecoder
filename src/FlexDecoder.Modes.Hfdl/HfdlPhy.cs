namespace FlexDecoder.Modes.Hfdl;

/// <summary>Data rate and interleaver of a burst, signalled by the preamble's M sequence.</summary>
/// <param name="BitRate">300, 600, 1200 or 1800 bit/s.</param>
/// <param name="LongInterleaver">True for the 4.2 s (two-slot) interleaver, false for 1.8 s.</param>
public sealed record HfdlMode(int BitRate, bool LongInterleaver)
{
    /// <summary>Data frames of 30 data + 15 probe symbols.</summary>
    public int Frames => LongInterleaver ? 168 : 72;

    public int DataSymbols => Frames * HfdlPhy.DataSymbolsPerFrame;

    /// <summary>Chips per data symbol: 8PSK 3, QPSK 2, BPSK 1.</summary>
    public int BitsPerSymbol => BitRate switch { 1800 => 3, 1200 => 2, _ => 1 };

    /// <summary>300 bit/s sends each code chip twice.</summary>
    public int Repetition => BitRate == 300 ? 2 : 1;

    /// <summary>Interleaver columns (40 rows).</summary>
    public int InterleaverColumns => DataSymbols * BitsPerSymbol / HfdlPhy.InterleaverRows;

    /// <summary>Column step when reading the interleaver: −17 for 1.8 s, −23 for 4.2 s.</summary>
    public int InterleaverColumnStep => LongInterleaver ? 23 : 17;

    public int Chips => DataSymbols * BitsPerSymbol;

    /// <summary>Air time: prekey, preamble and data frames.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(
        (HfdlPhy.PrekeySymbols + HfdlPhy.PreambleSymbols + (Frames * HfdlPhy.SymbolsPerFrame)) / HfdlPhy.SymbolRate);

    /// <summary>Bits into the rate-1/2 encoder: user data, CRC, flush octet and fill.</summary>
    public int EncoderBits => Chips / (2 * Repetition);

    public override string ToString() => $"{BitRate} bps, {(LongInterleaver ? "4.2" : "1.8")} s interleaver";
}

/// <summary>
/// HFDL physical-layer constants. Source: ICAO AMCP/5-WP/72 Appendix C (draft Annex 10
/// Ch. 11 appendix, precursor of Doc 9741) and Annex 10 Vol III §11.3, cross-checked against
/// on-air decodes.
/// </summary>
public static class HfdlPhy
{
    public const double SymbolRate = 1800;

    /// <summary>M-PSK carrier above the published (SSB carrier) frequency, Hz.</summary>
    public const double CarrierOffsetHz = 1440;

    /// <summary>Square-root raised-cosine roll-off (Annex 10 §11.3.1.5.2).</summary>
    public const double RollOff = 0.31;

    public const int PrekeySymbols = 448;
    public const int SequenceLength = 127;
    public const int M2Length = 15;
    public const int TRepeats = 9;
    public const int DataSymbolsPerFrame = 30;
    public const int ProbeSymbols = 15;
    public const int SymbolsPerFrame = DataSymbolsPerFrame + ProbeSymbols;
    public const int InterleaverRows = 40;

    /// <summary>Preamble after the prekey: A, A, M1, M2, T×9 = 531 symbols.</summary>
    public const int PreambleSymbols = (3 * SequenceLength) + M2Length + (TRepeats * ProbeSymbols);

    /// <summary>Offset of M1 from the start of the first A.</summary>
    public const int M1Offset = 2 * SequenceLength;

    /// <summary>Sync sequence A (BPSK, first bit sent first).</summary>
    public static readonly byte[] A = Bits(
        "0101101110111100011101000101011100000011110110011000100100111001111100100000100011010101001101101001010000101100001100101111111");

    /// <summary>Base M sequence; M1 is a cyclic shift of it chosen by the mode.</summary>
    public static readonly byte[] M = Bits(
        "0111011011110100010110010111110001000000110011011000111001110101110000100110000010101011010010010100111100100011010100001111111");

    /// <summary>Probe / training sequence T, also sent 9 times at the end of the preamble.</summary>
    public static readonly byte[] T = Bits("000100110101111");

    /// <summary>Scrambler bits for data symbols, period 120 (1 = add 180°).</summary>
    public static readonly byte[] Scrambler = MakeScrambler();

    /// <summary>M-sequence shift for each mode.</summary>
    public static readonly IReadOnlyDictionary<int, HfdlMode> ModeByShift = new Dictionary<int, HfdlMode>
    {
        [72] = new(300, false), [82] = new(600, false), [113] = new(1200, false), [123] = new(1800, false),
        [61] = new(300, true), [103] = new(600, true), [93] = new(1200, true), [9] = new(1800, true),
    };

    /// <summary>BPSK value of a bit: 0 → +1 (0°), 1 → −1 (180°).</summary>
    public static float Bpsk(byte bit) => bit == 0 ? 1f : -1f;

    /// <summary>M1 symbol j for the given shift: M[(shift + j) mod 127].</summary>
    public static byte MShifted(int shift, int j) => M[(shift + j) % SequenceLength];

    public static int ShiftOf(HfdlMode mode) => ModeByShift.Single(kv => kv.Value == mode).Key;

    /// <summary>Gray label of PSK phase index i (BPSK, QPSK, 8PSK).</summary>
    public static int LabelOfPhase(int index) => index ^ (index >> 1);

    private static byte[] MakeScrambler()
    {
        // 1 + X + X^15, initial state 0x6959 with its LSB at X^15 (0x4D4B in this bit order).
        var state = 0x4D4B;
        var bits = new byte[120];
        for (var i = 0; i < bits.Length; i++)
        {
            var b = ((state >> 14) ^ state) & 1;
            state = ((state << 1) | b) & 0x7FFF;
            bits[i] = (byte)b;
        }

        return bits;
    }

    private static byte[] Bits(string s) => [.. s.Select(c => (byte)(c - '0'))];
}
