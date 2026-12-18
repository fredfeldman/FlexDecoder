namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// A STANAG 4285 data rate: coded (K=7 rate-½ code, interleaved) or uncoded (no code, no
/// interleaver).
/// </summary>
/// <param name="BitRate">User bit rate: coded 75–2400, uncoded 1200, 2400 or 3600 bit/s.</param>
/// <param name="Coded">With the convolutional code and interleaver.</param>
/// <param name="LongInterleaver">10.24 s interleaver; false for 0.85 s. Ignored when uncoded.</param>
public sealed record Stanag4285Mode(int BitRate, bool Coded = true, bool LongInterleaver = false)
{
    public static IReadOnlyList<Stanag4285Mode> All { get; } =
    [
        .. new[] { 75, 150, 300, 600, 1200, 2400 }.SelectMany(r => new[] { new Stanag4285Mode(r, true, false), new Stanag4285Mode(r, true, true) }),
        new(1200, false), new(2400, false), new(3600, false),
    ];

    /// <summary>Bits per data symbol: 1 (2-PSK), 2 (4-PSK) or 3 (8-PSK).</summary>
    public int BitsPerSymbol => Coded
        ? BitRate switch { 2400 => 3, 1200 => 2, _ => 1 }
        : BitRate / 1200;

    /// <summary>How often each pair of coded bits is sent (75–300 bit/s are 600 bit/s repeated).</summary>
    public int Repetition => Coded && BitRate < 600 ? 600 / BitRate : 1;

    /// <summary>Every fourth interleaver row is left out (2400 bit/s coded: rate ½ punctured to ⅔).</summary>
    public bool Punctured => Coded && BitRate == 2400;

    /// <summary>Delay added per interleaver row, in 32-bit cycles.</summary>
    public int InterleaverIncrement => !Coded ? 0
        : (BitRate switch { 2400 => 4, 1200 => 2, _ => 1 }) * (LongInterleaver ? 12 : 1);

    /// <summary>User bits carried by one 256-symbol frame.</summary>
    public int DataBitsPerFrame => BitRate * Stanag4285.FrameSymbols / (int)Stanag4285.SymbolRate;

    /// <summary>Coded bits into the interleaver per frame (before puncturing).</summary>
    public int InterleaverInputPerFrame => Coded ? DataBitsPerFrame * 2 * Repetition : 0;

    public override string ToString() =>
        Coded ? $"{BitRate} bps, {(LongInterleaver ? "long" : "short")} interleaver" : $"{BitRate} bps uncoded";
}

/// <summary>
/// STANAG 4285 serial-tone waveform: 2400 Bd PSK on an 1800 Hz carrier in 256-symbol frames
/// (106.7 ms) of 80 sync symbols (2-PSK), then data and reference (probe) blocks of 32, 16, 32,
/// 16, 32, 16, 32 symbols. Data and probes are scrambled by an 8-phase sequence that restarts
/// every frame.
/// <para>
/// Source: the waveform description in Ö. Gürbüz's thesis "Implementation of STANAG 4285 HF
/// modem software on a TMS320C5410 DSP" (METU, 2004), chapter 2.3.2, and its transmitter and
/// receiver chapters (RRC roll-off 0.2, ±75 Hz tolerance). Where its text leaves a convention
/// open (the scrambler register's layout and start value, the order of bits in a tribit), the
/// choice made here is noted, and the receiver tries the other readings against the signal.
/// </para>
/// </summary>
public static class Stanag4285
{
    public const double SymbolRate = 2400;

    /// <summary>Carrier above the (USB) dial frequency, Hz.</summary>
    public const double CarrierHz = 1800;

    public const double RollOff = 0.2;

    public const int FrameSymbols = 256;

    public const int SyncSymbols = 80;

    public const int DataBlock = 32;

    public const int ProbeBlock = 16;

    /// <summary>Data and probe symbols per frame: the length of the scrambling sequence.</summary>
    public const int ScrambledSymbols = FrameSymbols - SyncSymbols;

    public const int DataSymbolsPerFrame = 128;

    /// <summary>Frame length, seconds (106.7 ms).</summary>
    public const double FrameSeconds = FrameSymbols / SymbolRate;

    /// <summary>Start-of-message pattern, first bit sent first.</summary>
    public const uint StartOfMessage = 0x03873C3C;

    /// <summary>End-of-message pattern, first bit sent first.</summary>
    public const uint EndOfMessage = 0x4B65A5B2;

    /// <summary>Kind of each symbol of a frame.</summary>
    public enum Slot : byte
    {
        Sync,
        Data,
        Probe,
    }

    /// <summary>The kind of every symbol position in a frame.</summary>
    public static IReadOnlyList<Slot> Layout { get; } = BuildLayout();

    /// <summary>Frame positions of the 128 data symbols, in order.</summary>
    public static IReadOnlyList<int> DataPositions { get; } = [.. Enumerable.Range(0, FrameSymbols).Where(i => Layout[i] == Slot.Data)];

    /// <summary>Frame positions of the 48 probe symbols, in order.</summary>
    public static IReadOnlyList<int> ProbePositions { get; } = [.. Enumerable.Range(0, FrameSymbols).Where(i => Layout[i] == Slot.Probe)];

    private static Slot[] BuildLayout()
    {
        var layout = new Slot[FrameSymbols];
        var i = SyncSymbols;
        for (var block = 0; block < 4; block++)
        {
            for (var k = 0; k < DataBlock; k++)
            {
                layout[i++] = Slot.Data;
            }

            if (block < 3)
            {
                for (var k = 0; k < ProbeBlock; k++)
                {
                    layout[i++] = Slot.Probe;
                }
            }
        }

        return layout;
    }

    /// <summary>
    /// The 80 sync bits (0 → symbol 0, 1 → symbol 4): x⁵ + x² + 1 started at 11010 (x4…x0), the
    /// first symbol being x0. A 31-symbol m-sequence: two periods and the first 18 symbols again.
    /// </summary>
    public static IReadOnlyList<int> Sync { get; } = SyncBits(SyncPolynomial.Standard, 0b11010);

    /// <summary>The two m-sequences a 5-stage register with x⁵ + x² + 1 can give, depending on its shift direction.</summary>
    public enum SyncPolynomial
    {
        /// <summary>a[n+5] = a[n+2] ⊕ a[n].</summary>
        Standard,

        /// <summary>a[n+5] = a[n+3] ⊕ a[n]: the same register read the other way (time-reversed sequence).</summary>
        Reciprocal,
    }

    /// <summary>80 bits of the m-sequence from the given start (x4…x0, x0 first out).</summary>
    public static int[] SyncBits(SyncPolynomial polynomial, int start)
    {
        var tap = polynomial == SyncPolynomial.Standard ? 2 : 3;
        var a = new int[SyncSymbols];
        var r = new int[5];
        for (var k = 0; k < 5; k++)
        {
            r[k] = (start >> k) & 1;
        }

        for (var i = 0; i < SyncSymbols; i++)
        {
            a[i] = r[0];
            var feedback = r[0] ^ r[tap];
            for (var k = 0; k < 4; k++)
            {
                r[k] = r[k + 1];
            }

            r[4] = feedback;
        }

        return a;
    }

    /// <summary>One period (31 bits) of an m-sequence, for correlating.</summary>
    public static int[] MSequence(SyncPolynomial polynomial) => SyncBits(polynomial, 1)[..31];

    /// <summary>
    /// The 176 scrambling symbols (0…7, added modulo 8 to the data and probe symbols) of
    /// <see cref="ScramblerVariant.Standard"/>.
    /// </summary>
    public static IReadOnlyList<int> Scrambling { get; } = ScramblingSymbols(ScramblerVariant.Standard);

    /// <summary>
    /// Scrambling symbols for one reading of the generator: x⁹ + x⁴ + 1 (or its reciprocal), reset
    /// at each frame, shifted three times between symbols, each symbol taken from the triplet at
    /// the register's output end.
    /// </summary>
    public static int[] ScramblingSymbols(ScramblerVariant v)
    {
        var tap = v.Reciprocal ? 5 : 4;
        var r = new int[9];
        if (v.AllOnes)
        {
            Array.Fill(r, 1);
        }
        else
        {
            r[0] = 1;
        }

        var symbols = new int[ScrambledSymbols];
        for (var i = 0; i < ScrambledSymbols; i++)
        {
            // Stage numbers seen from the output end.
            int X(int k) => v.ShiftsUp ? r[8 - k] : r[k];
            symbols[i] = v.ReversedTriplet ? (4 * X(0)) + (2 * X(1)) + X(2) : (4 * X(2)) + (2 * X(1)) + X(0);
            for (var s = 0; s < 3; s++)
            {
                var feedback = X(0) ^ X(tap);
                if (v.ShiftsUp)
                {
                    for (var k = 8; k > 0; k--)
                    {
                        r[k] = r[k - 1];
                    }

                    r[0] = feedback;
                }
                else
                {
                    for (var k = 0; k < 8; k++)
                    {
                        r[k] = r[k + 1];
                    }

                    r[8] = feedback;
                }
            }
        }

        return symbols;
    }

    /// <summary>Phase of symbol number n: n·45°.</summary>
    public static System.Numerics.Complex Point(int n) => System.Numerics.Complex.FromPolarCoordinates(1, n * Math.PI / 4);

    /// <summary>2-PSK: bit 0 → symbol 0, 1 → symbol 4.</summary>
    public static int MapBit(int bit) => bit == 0 ? 0 : 4;

    /// <summary>4-PSK, Gray: first (oldest) bit, second bit → 00 → 0, 01 → 2, 11 → 4, 10 → 6.</summary>
    private static readonly int[] Dibit = [0, 2, 6, 4];

    /// <summary>
    /// 8-PSK, Gray: tribit (oldest bit first, as the most significant) → 000 → 1, 001 → 0,
    /// 010 → 2, 011 → 3, 100 → 6, 101 → 7, 110 → 5, 111 → 4.
    /// </summary>
    private static readonly int[] Tribit = [1, 0, 2, 3, 6, 7, 5, 4];

    /// <summary>Symbol number for a group of <paramref name="bits"/>.Length bits, oldest first.</summary>
    public static int Map(ReadOnlySpan<byte> bits, bool reversedBitOrder = false)
    {
        var value = 0;
        for (var k = 0; k < bits.Length; k++)
        {
            var bit = reversedBitOrder ? bits[bits.Length - 1 - k] : bits[k];
            value = (value << 1) | bit;
        }

        return bits.Length switch
        {
            1 => MapBit(value),
            2 => Dibit[value],
            3 => Tribit[value],
            _ => throw new ArgumentOutOfRangeException(nameof(bits)),
        };
    }

    /// <summary>For each symbol number, the bits it carries (oldest first) in an n-bit mapping.</summary>
    public static int[][] Demap(int bitsPerSymbol, bool reversedBitOrder = false)
    {
        var table = new int[8][];
        for (var value = 0; value < (1 << bitsPerSymbol); value++)
        {
            var bits = new byte[bitsPerSymbol];
            for (var k = 0; k < bitsPerSymbol; k++)
            {
                bits[k] = (byte)((value >> (bitsPerSymbol - 1 - k)) & 1);
            }

            table[Map(bits, reversedBitOrder)] = [.. bits.Select(b => (int)b)];
        }

        return table;
    }
}

/// <summary>
/// One reading of the scrambler's description. The thesis gives x⁹ + x⁴ + 1, "initialized to 1"
/// at each frame, three shifts per symbol and n = 4·x2 + 2·x1 + x0 from "the last three bits";
/// it leaves open whether "1" means every stage or the value 1, and which end the bits leave.
/// </summary>
/// <param name="Reciprocal">x⁹ + x⁵ + 1 instead.</param>
/// <param name="AllOnes">Every stage set at the start of a frame; false: only x0.</param>
/// <param name="ShiftsUp">Bits move from x0 towards x8 (the triplet is then x8, x7, x6).</param>
/// <param name="ReversedTriplet">n = 4·x0 + 2·x1 + x2.</param>
public readonly record struct ScramblerVariant(bool Reciprocal, bool AllOnes, bool ShiftsUp, bool ReversedTriplet)
{
    /// <summary>The reading this encoder uses: x⁹ + x⁴ + 1, all ones, shifting towards x0, n = 4·x2 + 2·x1 + x0.</summary>
    public static ScramblerVariant Standard { get; } = new(false, true, false, false);

    /// <summary>Every reading that gives a different sequence, the standard one first.</summary>
    public static IReadOnlyList<ScramblerVariant> All { get; } =
        [.. Enumerable.Range(0, 16).Select(k => new ScramblerVariant((k & 1) != 0, (k & 2) == 0, (k & 4) != 0, (k & 8) != 0))
            .DistinctBy(v => string.Join(",", Stanag4285.ScramblingSymbols(v)))];
}
