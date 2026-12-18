using System.Collections.Concurrent;
using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The ATSC 3.0 bootstrap (ATSC A/321:2026-06, "System Discovery and Signaling"): the fixed
/// 4.5 MHz wide preamble of every physical layer frame, sent at 6.144 MS/s whatever the channel.
/// Each 500 µs symbol is a 2048-point IFFT of a Zadoff–Chu sequence (its root gives the major
/// version) times a PN sequence (its seed gives the minor version), cyclically shifted in time
/// by an amount that carries the symbol's signalling bits, with parts C and B copied around
/// part A (CAB for symbol 0, BCA after). The last symbol is phase-inverted.
/// </summary>
public static class Bootstrap
{
    /// <summary>A/321 §5.1: fixed bootstrap sampling rate.</summary>
    public const double SampleRate = 6_144_000;

    /// <summary>A/321 §5.1: FFT size, so 3 kHz subcarrier spacing.</summary>
    public const int FftSize = 2048;

    /// <summary>A/321 §5.1: subcarrier spacing, Hz.</summary>
    public const double SubcarrierSpacingHz = SampleRate / FftSize;

    /// <summary>A/321 §5.2.1: Zadoff–Chu length, the active subcarriers plus the nulled DC.</summary>
    public const int ZcLength = 1499;

    /// <summary>N_H = (N_ZC − 1)/2: subcarriers either side of DC.</summary>
    public const int HalfWidth = (ZcLength - 1) / 2;

    /// <summary>A/321 §5.4: part lengths, samples.</summary>
    public const int ALength = FftSize, BLength = 504, CLength = 520;

    /// <summary>A/321 §5.4: one bootstrap symbol, 500 µs.</summary>
    public const int SymbolLength = ALength + BLength + CLength;

    /// <summary>The most symbols a bootstrap is looked for in (A/321 allows more than four in later minor versions).</summary>
    public const int MaxSymbols = 8;

    /// <summary>A/321 §5.3.1: signalling bits per symbol in every version defined so far (Tables 6.2, 6.4, 6.5).</summary>
    public const int BitsPerSymbol = 8;

    /// <summary>A/321 §6.1, §6.2: Zadoff–Chu root for each major version.</summary>
    public static int ZcRoot(int majorVersion) => majorVersion switch
    {
        0 => 137,
        1 => 197,
        _ => throw new ArgumentOutOfRangeException(nameof(majorVersion), majorVersion, "Bootstrap major versions 0 and 1 are defined."),
    };

    /// <summary>A/321 Tables 6.1 and 6.6: PN generator initial state for each minor version, r15 (MSB) … r0.</summary>
    private static readonly ushort[][] Seeds =
    [
        [0x019D, 0x00ED, 0x01E8, 0x00E8, 0x00FB, 0x0021, 0x0054, 0x00EC],
        [0xF110, 0x3D21, 0xE550, 0xBD49, 0x23CF, 0x0B50, 0x3D3C, 0xA216],
    ];

    /// <summary>Every (major, minor) version A/321 defines.</summary>
    public static IReadOnlyList<(int Major, int Minor)> Versions { get; } =
        [.. Enumerable.Range(0, 2).SelectMany(major => Enumerable.Range(0, 8).Select(minor => (major, minor)))];

    public static ushort PnSeed(int majorVersion, int minorVersion)
    {
        ZcRoot(majorVersion);
        ArgumentOutOfRangeException.ThrowIfNegative(minorVersion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minorVersion, 7);
        return Seeds[majorVersion][minorVersion];
    }

    /// <summary>
    /// A/321 §5.2.2: p(0), p(1), … from the 16-stage LFSR of Figure 5.2, g(x) = x¹⁶ + x¹⁵ + x¹⁴ + x + 1.
    /// The output is r0; each clock shifts right and feeds r0 ⊕ r1 ⊕ r14 ⊕ r15 (the taps
    /// g0, g1, g14, g15) into r15. p(0) is r0 straight after loading the seed.
    /// </summary>
    public static byte[] PnSequence(ushort seed, int length)
    {
        var bits = new byte[length];
        var r = (uint)seed;
        for (var k = 0; k < length; k++)
        {
            bits[k] = (byte)(r & 1);
            var feedback = (r ^ (r >> 1) ^ (r >> 14) ^ (r >> 15)) & 1;
            r = (r >> 1) | (feedback << 15);
        }

        return bits;
    }

    /// <summary>A/321 §5.2.1: z_q(k) = exp(−jπ q k (k+1) / N_ZC), k = 0 … N_ZC − 1.</summary>
    public static Complex ZadoffChu(int root, int k)
    {
        // q·k·(k+1) is reduced mod 2·N_ZC (the phase's period) in integers to keep it exact.
        var e = (long)root * k % (2 * ZcLength) * (k + 1) % (2 * ZcLength);
        var phase = -Math.PI * e / ZcLength;
        return new Complex(Math.Cos(phase), Math.Sin(phase));
    }

    private static readonly ConcurrentDictionary<(int, int), Complex[][]> SequenceCache = new();

    /// <summary>
    /// A/321 §5.2.3: s_n(k) for symbols n = 0 … <see cref="MaxSymbols"/> − 1 of a version, by FFT bin
    /// (subcarrier k ≥ 0 in bin k, k &lt; 0 in bin 2048 + k), before the final symbol's inversion.
    /// The PN sequence runs on from symbol to symbol and is mirrored about DC.
    /// </summary>
    public static IReadOnlyList<Complex[]> Sequences(int majorVersion, int minorVersion) =>
        SequenceCache.GetOrAdd((majorVersion, minorVersion), key =>
        {
            var (major, minor) = key;
            var root = ZcRoot(major);
            var pn = PnSequence(PnSeed(major, minor), (MaxSymbols + 1) * HalfWidth);
            var symbols = new Complex[MaxSymbols][];
            for (var n = 0; n < MaxSymbols; n++)
            {
                var s = new Complex[FftSize];
                for (var k = 1; k <= HalfWidth; k++)
                {
                    // c((n+1)·N_H + k) below DC (k negative), c((n+1)·N_H − k) above: the same value.
                    var c = 1 - (2 * pn[((n + 1) * HalfWidth) - k]);
                    s[FftSize - k] = ZadoffChu(root, HalfWidth - k) * c;
                    s[k] = ZadoffChu(root, HalfWidth + k) * c;
                }

                symbols[n] = s;
            }

            return symbols;
        });

    /// <summary>
    /// A/321 §5.3.2: the relative cyclic shift M̃ for a symbol's signalling bits b0 … b(Nb−1) (b0 the
    /// most significant): bit i of M̃ is b0 ⊕ … ⊕ b(10−i) above 10 − Nb, 1 at 10 − Nb, 0 below.
    /// </summary>
    public static int RelativeShift(int value, int bitCount = BitsPerSymbol)
    {
        var shift = 0;
        var parity = 0;
        for (var k = 0; k < bitCount; k++)
        {
            parity ^= (value >> (bitCount - 1 - k)) & 1;    // b_k
            shift |= parity << (10 - k);                     // m_(10−k) = b0 ⊕ … ⊕ b_k
        }

        return shift | (1 << (10 - bitCount));
    }

    /// <summary>
    /// The signalling value carried by a received relative shift: the inverse of
    /// <see cref="RelativeShift"/>, tolerating up to 4 samples of error either way (3 late).
    /// </summary>
    public static int ValueFromShift(int relativeShift, int bitCount = BitsPerSymbol)
    {
        var top = (((relativeShift % FftSize) + FftSize) % FftSize) >> (11 - bitCount);
        var value = 0;
        var previous = 0;
        for (var k = 0; k < bitCount; k++)
        {
            var m = (top >> (bitCount - 1 - k)) & 1;        // m_(10−k)
            value = (value << 1) | (m ^ previous);           // b_k = m_(10−k) ⊕ m_(11−k)
            previous = m;
        }

        return value;
    }
}

/// <summary>What a bootstrap signals (A/321 §6.1.1.1, Tables 6.2, 6.4 and 6.5).</summary>
/// <param name="MajorVersion">bootstrap_major_version, from the Zadoff–Chu root.</param>
/// <param name="MinorVersion">bootstrap_minor_version, from the PN seed.</param>
/// <param name="EaWakeUp1">ea_wake_up_1: the low bit of the emergency alert Wake-up Field (A/331 Annex G.2).</param>
/// <param name="MinTimeToNext">min_time_to_next, 5 bits (Table 6.3).</param>
/// <param name="SystemBandwidth">system_bandwidth, 2 bits: 6, 7, 8 or more than 8 MHz.</param>
/// <param name="EaWakeUp2">ea_wake_up_2: the high bit of the emergency alert Wake-up Field (A/331 Annex G.2).</param>
/// <param name="BsrCoefficient">bsr_coefficient, 7 bits: the post-bootstrap sample rate.</param>
/// <param name="PreambleStructure">preamble_structure, 8 bits (A/322 Table H.1.1).</param>
/// <param name="SymbolCount">Bootstrap symbols, the synchronisation symbol included (4 in version 0.0).</param>
public sealed record BootstrapInfo(
    int MajorVersion,
    int MinorVersion,
    int EaWakeUp1,
    int MinTimeToNext,
    int SystemBandwidth,
    int EaWakeUp2,
    int BsrCoefficient,
    int PreambleStructure,
    int SymbolCount = 4)
{
    /// <summary>The signalling values of symbols 1–3, in order.</summary>
    public IReadOnlyList<int> SymbolValues =>
    [
        (EaWakeUp1 << 7) | (MinTimeToNext << 2) | SystemBandwidth,
        (EaWakeUp2 << 7) | BsrCoefficient,
        PreambleStructure,
    ];

    /// <summary>Reads the fields from the values of symbols 1–3.</summary>
    public static BootstrapInfo FromSymbolValues(int major, int minor, IReadOnlyList<int> values, int symbolCount) =>
        new(major, minor,
            (values[0] >> 7) & 1, (values[0] >> 2) & 0x1F, values[0] & 3,
            (values[1] >> 7) & 1, values[1] & 0x7F,
            values[2] & 0xFF,
            symbolCount);

    /// <summary>"0.0"</summary>
    public string Version => $"{MajorVersion}.{MinorVersion}";

    /// <summary>
    /// The Wake-up Field (A/331 Annex G.2, Table G.2.1): ea_wake_up_2 is the high bit, ea_wake_up_1
    /// the low. 0 is no wake-up; 1–3 are settings 1–3 of a wake-up, and a change of setting marks a
    /// new wake-up event.
    /// </summary>
    public int EaWakeUp => (EaWakeUp2 << 1) | EaWakeUp1;

    /// <summary>The Wake-up Field as two binary digits, high bit first.</summary>
    public string EaWakeUpBits => $"{EaWakeUp2}{EaWakeUp1}";

    /// <summary>A/321 Table 6.3: the earliest start of the next frame of this version, ms after this bootstrap; null for the forbidden 31.</summary>
    public int? MinTimeToNextMs => MinTimeToNext switch
    {
        < 8 => (50 * MinTimeToNext) + 50,
        < 16 => (100 * (MinTimeToNext - 8)) + 500,
        < 24 => (200 * (MinTimeToNext - 16)) + 1300,
        < 31 => (400 * (MinTimeToNext - 24)) + 2900,
        _ => null,
    };

    /// <summary>The end of the window the next frame starts in: the next value that could have been signalled.</summary>
    public int? MaxTimeToNextMs => MinTimeToNext < 30
        ? (this with { MinTimeToNext = MinTimeToNext + 1 }).MinTimeToNextMs
        : MinTimeToNext == 30 ? 5700 : null;

    public string SystemBandwidthText => SystemBandwidth switch
    {
        0 => "6 MHz",
        1 => "7 MHz",
        2 => "8 MHz",
        _ => "more than 8 MHz",
    };

    /// <summary>A/321 §6.1.1.1 (and §6.2.1.1 for major version 1): the post-bootstrap sample rate, Hz; null when reserved.</summary>
    public double? PostBootstrapSampleRateHz => MajorVersion switch
    {
        0 when BsrCoefficient <= 80 => (BsrCoefficient + 16) * 384_000.0,
        1 when BsrCoefficient <= 86 => (BsrCoefficient + 10) * 384_000.0,
        _ => null,
    };

    /// <summary>A/322 Table H.1.1, for an ATSC 3.0 (version 0.0) frame; null when reserved or another signal type.</summary>
    public PreambleParameters? Preamble => MajorVersion == 0 ? PreambleParameters.FromStructure(PreambleStructure) : null;
}

/// <summary>
/// The preamble an ATSC 3.0 bootstrap announces (A/322 Annex H, Table H.1.1), with the L1-Basic
/// protection of its mode (A/322 Table 6.17).
/// </summary>
/// <param name="FftSize">8192, 16384 or 32768.</param>
/// <param name="GuardIntervalSamples">Guard interval, samples at the post-bootstrap rate.</param>
/// <param name="PilotDx">Preamble pilot spacing, subcarriers.</param>
/// <param name="L1BasicMode">L1-Basic FEC mode, 1–7 (Table H.1.1 uses 1–5).</param>
public sealed record PreambleParameters(int FftSize, int GuardIntervalSamples, int PilotDx, int L1BasicMode)
{
    /// <summary>Table H.1.1 as (FFT size, GI samples, Dx) groups of five rows, one per L1-Basic mode 1–5.</summary>
    private static readonly (int Fft, int Gi, int Dx)[] Groups =
    [
        (8192, 192, 16), (8192, 384, 8), (8192, 512, 6), (8192, 768, 4), (8192, 1024, 3), (8192, 1536, 4), (8192, 2048, 3),
        (16384, 192, 32), (16384, 384, 16), (16384, 512, 12), (16384, 768, 8), (16384, 1024, 6), (16384, 1536, 4),
        (16384, 2048, 3), (16384, 2432, 3), (16384, 3072, 4), (16384, 3648, 4), (16384, 4096, 3),
        (32768, 192, 32), (32768, 384, 32), (32768, 512, 24), (32768, 768, 16), (32768, 1024, 12), (32768, 1536, 8),
        (32768, 2048, 6), (32768, 2432, 6), (32768, 3072, 8), (32768, 3072, 3), (32768, 3648, 8), (32768, 3648, 3),
        (32768, 4096, 3), (32768, 4864, 3),
    ];

    /// <summary>A/322 §8.5 (Table 8.3): the guard interval patterns GI1_192 … GI12_4864.</summary>
    private static readonly int[] GuardIntervals = [192, 384, 512, 768, 1024, 1536, 2048, 2432, 3072, 3648, 4096, 4864];

    /// <summary>Values 0–159 are defined; 160–255 are reserved.</summary>
    public static PreambleParameters? FromStructure(int preambleStructure)
    {
        if (preambleStructure < 0 || preambleStructure >= Groups.Length * 5)
        {
            return null;
        }

        var (fft, gi, dx) = Groups[preambleStructure / 5];
        return new PreambleParameters(fft, gi, dx, (preambleStructure % 5) + 1);
    }

    /// <summary>The preamble_structure value for these parameters, or −1 if Table H.1.1 has none.</summary>
    public int ToStructure()
    {
        var group = Array.IndexOf(Groups, (FftSize, GuardIntervalSamples, PilotDx));
        return group < 0 || L1BasicMode is < 1 or > 5 ? -1 : (group * 5) + L1BasicMode - 1;
    }

    /// <summary>"8K"</summary>
    public string FftName => $"{FftSize / 1024}K";

    /// <summary>"GI6_1536"</summary>
    public string GuardIntervalName => $"GI{Array.IndexOf(GuardIntervals, GuardIntervalSamples) + 1}_{GuardIntervalSamples}";

    /// <summary>A/322 Table 6.17: the constellation L1-Basic uses in this mode (always LDPC 16200, rate 3/15 Type A).</summary>
    public string L1BasicConstellation => L1BasicMode switch
    {
        <= 3 => "QPSK",
        4 => "NUC_16_8/15",
        5 => "NUC_64_9/15",
        6 => "NUC_256_9/15",
        _ => "NUC_256_13/15",
    };

    /// <summary>A/322 Table 6.17: cells L1-Basic occupies in this mode.</summary>
    public int L1BasicCells => L1BasicMode switch
    {
        1 => 3820,
        2 => 934,
        3 => 484,
        4 => 259,
        5 => 163,
        6 => 112,
        _ => 69,
    };

    /// <summary>"8K FFT, GI6_1536, Dx 4, L1-Basic mode 3 (QPSK, LDPC 3/15)"</summary>
    public override string ToString() =>
        $"{FftName} FFT, {GuardIntervalName}, Dx {PilotDx}, L1-Basic mode {L1BasicMode} ({L1BasicConstellation}, LDPC 3/15)";
}
