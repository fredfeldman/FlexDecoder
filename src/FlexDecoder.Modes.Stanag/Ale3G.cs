using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// Third-generation ALE (MIL-STD-188-141B appendix C, adopted by STANAG 4538): the BW0 burst that
/// carries every 3G-ALE link set-up PDU. 2400 Bd 8-PSK on 1800 Hz: 256 guard (TLC/AGC) symbols
/// (left out of all but the first PDU of a call), 384 preamble symbols, then 832 data symbols:
/// a 26-bit PDU, tail-biting K=7 rate-½ coded into 52 bits, through a 4 × 13 interleaver, sent
/// 4 bits at a time as one of 16 Walsh sequences of 16 tribits repeated 4 times, plus a 256-symbol
/// PN sequence modulo 8. 613.3 ms in all (506.7 ms without the guard).
/// <para>
/// Source: MIL-STD-188-141B (1 March 1999, approved for public release), appendix C:
/// C.4.5 (addresses), C.4.10 (bit order), C.4.12 (CRC), C.5.1.2–C.5.1.3 (interleaver, BW0:
/// tables C-V to C-IX, figure C-6), C.5.1.8 (table C-XX), C.5.2.2 (figure C-17, tables C-XXII to
/// C-XXV). The field layout of figure C-17 is read from its drawing.
/// </para>
/// </summary>
public static class Ale3G
{
    public const double SymbolRate = 2400;

    public const double CarrierHz = 1800;

    public const int GuardSymbols = 256;

    public const int PreambleSymbols = 384;

    public const int DataSymbols = 832;

    public const int PayloadBits = 26;

    /// <summary>TLC/AGC guard sequence (table C-V; table C-X is the same; BW2 sends its first 240).</summary>
    public static IReadOnlyList<int> Guard { get; } = Parse("""
        2,6,1,6, 1,6,3,0, 6,0,1,1, 5,0,0,6, 2,6,2,1, 6,2,3,2, 7,6,4,3, 0,2,3,5,
        2,7,5,1, 5,1,7,6, 1,7,1,5, 4,4,0,7, 2,2,6,2, 2,2,6,3, 3,3,7,7, 3,2,4,5,
        0,7,4,7, 7,7,2,3, 1,6,7,6, 5,7,0,5, 1,0,7,6, 2,4,0,2, 7,5,5,4, 1,5,1,5,
        6,7,3,0, 2,7,6,6, 4,0,7,4, 3,2,2,6, 6,7,4,7, 2,0,2,7, 2,1,5,4, 6,2,3,2,
        1,6,0,7, 1,1,2,6, 2,2,0,2, 2,3,6,7, 1,7,1,7, 1,5,7,7, 2,2,2,0, 4,3,4,2,
        0,6,7,6, 0,5,0,7, 1,7,4,1, 2,3,4,6, 7,2,2,0, 6,4,4,6, 6,4,2,2, 6,5,3,4,
        2,3,5,7, 7,1,0,0, 0,3,1,2, 0,1,6,2, 7,4,4,3, 2,5,4,5, 6,4,2,5, 6,2,2,4,
        7,0,6,2, 3,7,2,5, 4,2,4,1, 5,5,3,6, 1,1,3,2, 7,5,7,0, 7,3,5,0, 0,1,2,0
        """);

    /// <summary>BW0 acquisition preamble (table C-VI).</summary>
    public static IReadOnlyList<int> Preamble { get; } = Parse("""
        7,7,7,7, 5,4,3,1, 1,2,0,2, 7,2,2,0, 1,3,4,7, 5,3,7,7, 4,3,1,0, 1,1,5,2,
        1,6,0,0, 4,7,6,2, 2,3,6,0, 5,1,7,6, 1,6,1,7, 6,6,6,1, 7,3,0,4, 7,1,2,2,
        3,3,6,7, 7,1,7,3, 1,5,0,3, 3,4,5,2, 5,2,5,3, 1,7,2,1, 5,7,6,1, 2,5,3,5,
        3,6,2,0, 7,5,6,6, 0,1,4,2, 5,4,1,1, 7,0,0,6, 6,7,5,6, 3,7,4,0, 2,6,3,6,
        4,5,1,0, 0,4,5,5, 4,7,1,5, 1,5,6,7, 3,3,5,2, 2,2,7,2, 3,3,0,4, 1,4,1,3,
        6,0,7,2, 6,1,5,0, 1,4,1,1, 7,0,7,4, 0,2,4,5, 3,0,0,3, 1,2,6,4, 6,5,2,6,
        0,0,7,3, 5,3,4,0, 6,2,7,2, 3,3,7,6, 7,1,0,0, 6,7,3,1, 5,5,0,2, 3,4,2,7,
        7,4,5,2, 1,6,1,0, 4,7,1,6, 1,2,4,0, 3,6,5,4, 5,4,4,6, 1,2,5,1, 3,6,2,7,
        2,6,7,4, 7,3,0,1, 5,0,5,3, 4,5,0,7, 3,2,7,0, 3,2,7,0, 6,1,6,7, 7,1,4,2,
        6,7,7,4, 2,7,2,7, 3,7,6,3, 2,6,5,6, 6,3,6,6, 4,1,0,6, 2,6,4,1, 5,5,4,3,
        3,4,6,3, 5,2,4,1, 1,7,5,3, 7,1,6,5, 4,6,6,2, 3,4,2,3, 3,7,4,1, 4,4,5,4,
        6,1,3,4, 6,1,7,4, 1,3,5,2, 6,5,5,4, 2,1,5,1, 6,1,2,7, 1,4,4,2, 3,4,7,3
        """);

    /// <summary>BW1 acquisition preamble (table C-XI).</summary>
    public static IReadOnlyList<int> Bw1Preamble { get; } = Parse("""
        4,4,7,3, 7,7,1,0, 4,7,1,6, 6,5,5,0, 6,4,0,6, 0,1,6,2, 2,7,3,5, 1,5,4,5
        5,6,6,0, 2,0,4,0, 7,0,2,6, 3,7,1,5, 2,3,2,3, 7,1,1,7, 0,0,0,7, 4,5,2,3
        2,3,7,3, 1,0,3,4, 2,5,6,6, 6,5,2,3, 2,7,6,7, 6,6,1,0, 1,2,6,5, 6,5,1,4
        3,5,2,6, 5,6,5,2, 5,2,0,0, 2,6,7,0, 4,2,2,5, 0,2,5,1, 5,2,1,2, 3,4,1,7
        4,1,0,5, 1,1,4,1, 6,2,6,5, 2,2,3,1, 7,1,0,6, 0,4,6,2, 3,3,6,1, 5,0,4,2
        5,1,4,6, 7,2,1,5, 4,1,4,7, 7,1,5,4, 1,7,0,2, 6,2,4,7, 1,1,3,0, 6,4,2,1
        7,3,2,5, 4,0,4,4, 5,4,6,7, 7,2,6,7, 1,1,4,6, 0,5,1,6, 6,1,2,3, 2,5,3,4
        5,2,0,4, 1,4,6,5, 2,6,3,2, 2,3,0,7, 7,0,2,2, 1,6,6,6, 0,5,1,3, 4,5,1,6
        7,2,2,2, 1,3,7,5, 7,0,6,6, 5,7,2,4, 0,3,0,6, 1,4,3,4, 0,1,5,4, 5,1,5,7
        6,5,6,4, 7,7,0,1, 4,3,5,6, 1,5,7,1, 5,3,1,0, 5,5,0,4, 2,2,2,5, 2,4,5,3
        6,2,6,3, 5,0,4,0, 0,7,3,5, 1,4,5,5, 2,5,2,6, 6,3,7,6, 0,2,7,1, 4,3,5,2
        6,1,2,0, 6,5,1,7, 1,0,6,3, 0,4,7,6, 0,5,0,4, 1,5,7,0, 4,6,6,1, 7,0,5,1
        6,0,6,4, 6,6,1,4, 6,3,3,2, 1,4,4,1, 4,6,7,2, 6,2,4,6, 1,0,5,0, 4,0,5,4
        4,2,5,2, 7,2,4,4, 7,3,6,4, 7,5,6,5, 6,5,5,3, 2,3,4,7, 5,7,2,7, 1,5,5,3
        0,3,5,4, 2,1,3,7, 1,5,4,4, 3,7,5,5, 5,4,7,0, 7,7,1,0, 5,4,7,0, 4,6,7,1
        0,0,3,4, 5,4,7,0, 3,3,2,2, 2,0,3,2, 7,0,0,3, 0,5,3,7, 1,4,2,3, 5,3,5,7
        1,3,3,1, 0,1,1,6, 5,1,5,1, 5,0,7,0, 2,5,7,6, 7,7,3,1, 0,3,1,4, 2,3,5,1
        4,0,2,1, 7,1,1,7, 4,5,0,1, 0,0,3,6, 6,6,6,3, 7,3,2,6, 0,3,7,5, 1,0,1,6
        """);

    /// <summary>BW3 preamble (table C-XV); BW3 has no guard sequence.</summary>
    public static IReadOnlyList<int> Bw3Preamble { get; } = Parse("""
        7,2,3,5, 7,5,0,6, 7,5,3,5, 6,3,5,4, 7,1,4,5, 7,7,3,5, 0,5,1,6, 0,3,1,0
        2,7,6,2, 4,4,2,0, 0,7,2,0, 2,3,7,4, 1,1,3,0, 1,3,6,3, 0,1,3,1, 5,4,5,6
        3,2,5,2, 6,0,6,6, 0,4,6,3, 7,1,7,0, 6,2,1,5, 5,2,2,5, 3,3,3,2, 1,4,7,0
        0,2,0,2, 5,7,5,7, 7,5,3,6, 2,2,1,6, 4,4,7,1, 5,4,7,2, 7,5,6,1, 1,5,0,0
        1,4,0,5, 3,4,7,3, 6,2,2,5, 4,0,2,7, 6,2,7,1, 6,5,5,3, 2,3,2,5, 7,7,3,7
        3,2,2,2, 4,0,0,7, 5,4,5,3, 5,0,3,3, 3,0,6,4, 6,5,6,4, 2,7,6,2, 6,6,1,0
        5,1,0,7, 1,4,2,7, 6,0,1,6, 7,5,6,1, 1,7,5,1, 0,0,1,0, 3,1,7,4, 5,4,4,5
        4,3,2,0, 4,1,6,6, 2,7,6,4, 4,6,2,2, 3,0,3,5, 2,1,1,6, 2,7,6,2, 2,5,7,1
        2,5,5,6, 4,0,7,1, 7,2,3,2, 5,2,0,2, 2,2,0,3, 6,6,6,2, 5,5,5,6, 0,0,2,3
        6,7,6,5, 7,2,2,4, 5,5,2,5, 7,3,2,7, 0,3,0,1, 4,1,6,2, 5,7,0,1, 6,0,1,6
        5,1,3,6, 5,4,2,0, 4,4,2,1, 2,6,1,1, 0,1,1,3, 5,7,5,0, 4,3,1,5, 3,0,0,4
        5,6,7,5, 7,6,1,5, 5,1,2,7, 5,0,3,6, 3,5,2,7, 0,6,6,0, 6,5,4,2, 7,5,6,0
        4,1,7,0, 4,7,4,7, 3,1,2,3, 7,2,2,6, 7,5,1,6, 6,7,2,5, 6,4,0,3, 0,4,7,1
        6,2,5,4, 3,6,0,6, 6,5,3,3, 4,4,5,1, 2,6,7,3, 1,3,0,7, 7,4,6,2, 5,2,0,7
        3,6,7,6, 3,6,3,1, 4,4,6,3, 7,7,6,4, 4,5,2,2, 5,4,7,4, 5,6,2,6, 0,2,4,6
        3,3,4,3, 5,5,0,7, 6,3,1,6, 0,2,2,0, 4,2,6,7, 7,2,0,5, 1,3,7,6, 3,7,2,0
        1,6,3,5, 1,0,3,7, 5,4,6,7, 2,4,0,0, 2,2,7,1, 2,6,3,3, 7,1,7,7, 4,1,2,2
        5,4,0,3, 3,5,6,1, 0,4,5,6, 7,1,2,0, 3,1,6,2, 4,6,1,5, 6,7,7,2, 6,3,7,6
        7,2,3,4, 4,4,6,0, 4,3,7,7, 1,5,7,1, 3,4,5,6, 6,3,2,3, 4,4,0,1, 4,0,3,6
        7,3,5,0, 3,0,7,1, 0,5,4,5, 4,4,3,7, 6,1,1,5, 0,1,1,1, 4,6,0,7, 2,5,4,3
        """);

    /// <summary>BW3 PN spreading sequence (table C-XVII), repeated through the data.</summary>
    public static IReadOnlyList<int> Bw3Pn { get; } = Parse("""
        0,0,0,0, 0,2,4,6, 0,4,0,4, 0,6,4,2, 0,0,0,0, 1,3,5,7, 2,6,2,6, 3,1,7,5
        """);

    /// <summary>BW4 PN spreading sequence (table C-XIX), its 1280 data symbols.</summary>
    public static IReadOnlyList<int> Bw4Pn { get; } = Parse("""
        5,2,0,7, 1,3,2,5, 0,4,5,3, 3,0,7,3, 5,3,2,3, 7,4,7,5, 0,4,1,0, 5,7,6,5
        2,6,4,1, 7,1,6,6, 0,1,2,2, 1,6,7,6, 3,7,1,3, 5,0,6,4, 6,6,5,2, 2,3,5,2
        3,5,7,2, 5,4,6,0, 6,1,0,7, 5,2,0,2, 6,6,2,4, 6,0,2,0, 7,3,0,1, 5,0,2,1
        6,2,2,7, 4,3,1,1, 4,6,3,5, 1,3,6,1, 6,3,3,0, 5,5,7,1, 7,4,7,6, 1,7,1,7
        1,5,3,7, 3,7,5,3, 3,6,6,3, 3,4,6,6, 4,1,0,5, 5,3,3,1, 2,6,2,1, 1,5,3,2
        4,7,7,1, 5,5,7,3, 7,2,0,4, 0,7,0,5, 6,4,1,4, 3,0,7,6, 3,0,0,5, 1,3,4,4
        2,1,5,1, 3,0,3,0, 2,3,6,6, 7,6,0,0, 2,6,2,7, 7,1,0,3, 5,1,0,0, 0,1,2,0
        2,1,7,0, 3,6,3,5, 7,5,2,6, 5,2,3,4, 3,1,5,5, 7,1,7,2, 1,6,4,0, 6,2,4,7
        4,2,0,7, 4,4,5,3, 5,4,2,4, 0,4,5,2, 2,6,6,4, 3,6,2,0, 3,2,7,0, 4,2,6,0
        7,1,4,7, 2,6,0,3, 5,5,4,2, 1,1,5,7, 0,2,3,2, 2,0,5,2, 2,0,7,1, 4,3,0,4
        0,1,7,0, 5,5,1,2, 3,1,5,1, 6,6,6,1, 0,5,6,1, 2,6,2,0, 4,4,4,4, 4,4,3,7
        6,4,5,3, 2,5,5,1, 6,4,0,4, 2,3,5,2, 2,1,0,7, 4,5,1,2, 5,2,6,5, 6,0,2,0
        2,7,1,7, 2,2,1,6, 6,5,3,6, 1,4,4,4, 4,3,3,6, 3,5,4,1, 5,0,4,3, 7,4,2,7
        5,3,4,6, 0,4,5,1, 3,1,3,0, 1,0,2,2, 3,2,3,6, 3,1,5,3, 3,6,0,3, 7,1,1,4
        3,6,3,1, 2,5,2,3, 6,3,0,2, 6,2,3,4, 6,5,7,5, 5,0,4,0, 2,7,0,4, 2,7,2,2
        5,5,4,7, 7,4,4,3, 6,7,3,4, 1,6,1,1, 5,3,1,7, 6,4,5,4, 7,2,6,4, 1,1,3,0
        5,0,5,7, 7,4,2,5, 1,5,3,5, 3,3,7,5, 7,3,0,0, 5,5,7,0, 5,3,0,2, 3,3,6,6
        3,2,2,5, 4,5,7,5, 6,3,7,1, 1,5,2,0, 0,0,5,3, 2,7,2,4, 1,7,1,5, 4,7,2,3
        6,6,1,0, 5,5,2,4, 4,6,5,2, 4,4,6,5, 5,2,1,6, 1,7,3,1, 4,6,5,2, 6,5,7,0
        7,2,4,6, 1,1,2,4, 4,2,7,4, 4,5,3,5, 0,7,1,5, 5,5,5,6, 2,5,3,3, 7,0,5,7
        0,3,1,0, 6,3,1,0, 7,2,5,3, 6,6,5,2, 6,4,2,0, 5,5,3,3, 7,3,4,3, 0,3,3,5
        3,6,7,1, 0,2,0,3, 5,3,5,2, 7,6,1,6, 1,5,6,2, 1,6,2,4, 2,4,1,7, 4,2,2,2
        7,0,7,7, 5,6,2,0, 5,3,5,1, 4,0,7,1, 2,6,2,7, 5,5,5,4, 1,4,0,7, 2,4,6,6
        7,5,5,4, 3,0,6,2, 3,1,3,1, 2,0,3,7, 6,6,2,1, 2,4,3,1, 1,4,6,2, 0,4,2,2
        3,2,2,3, 1,3,6,0, 2,7,3,4, 7,5,3,5, 2,2,3,0, 3,3,6,7, 1,3,0,0, 0,6,0,3
        2,2,6,1, 3,6,0,2, 7,5,5,6, 3,3,7,0, 2,3,3,5, 2,2,7,2, 3,1,3,2, 0,4,4,0
        1,3,6,0, 5,0,5,2, 0,0,1,0, 2,3,6,5, 5,6,6,3, 1,7,7,6, 0,5,2,5, 2,7,7,2
        3,3,6,3, 7,6,0,7, 1,1,1,3, 7,1,1,2, 5,0,7,3, 4,1,3,4, 7,0,5,5, 3,2,6,1
        5,6,4,1, 6,4,2,7, 4,3,5,2, 6,4,1,1, 3,4,0,1, 2,7,0,1, 4,4,6,6, 1,7,7,0
        2,5,0,1, 6,4,3,6, 3,0,5,0, 3,3,2,3, 2,4,7,7, 0,4,7,3, 2,6,7,5, 5,3,1,0
        1,5,3,6, 4,4,6,5, 4,5,0,1, 2,1,3,7, 3,4,5,5, 4,2,5,0, 5,4,7,4, 7,5,0,0
        1,7,2,1, 7,0,5,0, 2,4,2,5, 3,1,6,7, 7,6,4,3, 6,6,4,2, 7,2,2,5, 0,1,4,0
        3,7,5,1, 5,1,7,3, 5,2,2,0, 6,3,2,1, 3,6,4,5, 1,5,7,6, 7,0,6,6, 0,1,7,3
        7,5,1,0, 0,7,0,7, 7,0,7,6, 1,5,2,1, 5,5,1,2, 6,2,5,6, 2,0,1,2, 1,1,4,0
        3,6,5,4, 6,0,0,3, 3,7,3,3, 2,5,6,2, 6,4,2,1, 7,2,6,0, 0,5,0,0, 5,1,0,0
        6,6,5,7, 5,4,1,0, 4,1,0,0, 0,1,5,1, 2,6,1,1, 6,4,3,7, 6,0,2,5, 0,4,1,0
        4,6,1,5, 3,2,2,7, 1,2,7,0, 2,7,6,1, 2,7,2,4, 4,6,5,5, 4,7,1,5, 3,6,2,4
        4,0,0,2, 3,2,4,1, 2,7,0,2, 1,7,5,0, 4,4,2,7, 5,6,5,2, 3,0,1,0, 0,2,3,3
        5,4,4,5, 1,6,4,0, 2,0,2,1, 4,4,7,4, 2,0,5,1, 6,2,5,6, 6,3,1,7, 6,1,3,4
        0,2,2,4, 4,5,0,4, 2,1,3,6, 6,2,4,1, 7,4,2,6, 7,5,0,0, 5,6,7,6, 1,4,5,5
        """);

    /// <summary>BW0 and BW1 PN spreading sequence (tables C-IX and C-XIII are the same), repeated through the data.</summary>
    public static IReadOnlyList<int> Pn { get; } = Parse("""
        0,2,4,3, 3,6,4,5, 7,6,7,0, 5,5,4,3, 5,4,3,7, 0,7,6,2, 6,2,4,6, 7,2,4,7,
        5,5,7,0, 7,3,3,3, 7,3,3,1, 4,2,3,7, 0,2,7,7, 3,5,1,0, 1,4,0,5, 0,0,0,0,
        6,5,0,1, 2,7,6,5, 5,2,7,3, 3,3,2,1, 2,5,6,1, 3,4,2,1, 0,1,2,3, 6,4,7,5,
        2,2,6,2, 7,6,5,2, 4,6,5,4, 7,2,5,1, 0,0,7,7, 3,5,4,2, 1,4,2,7, 0,3,4,0,
        0,0,7,7, 3,5,4,2, 1,4,2,7, 0,3,4,0, 1,0,5,2, 6,0,3,5, 1,0,5,1, 5,2,5,6,
        3,2,3,7, 1,2,2,0, 7,1,3,6, 4,2,6,2, 7,4,3,7, 6,7,2,3, 1,7,4,1, 5,1,5,4,
        7,1,1,2, 3,6,7,7, 6,6,1,2, 2,4,1,7, 7,5,5,4, 7,7,5,0, 7,3,7,5, 7,7,5,0,
        6,6,6,1, 3,4,4,4, 0,3,3,2, 1,4,5,4, 5,3,1,1, 1,2,5,1, 7,1,5,7, 2,0,0,6
        """);

    /// <summary>The 16 tribits for coded bits b3b2b1b0 = <paramref name="value"/> (table C-VIII), sent 4 times.</summary>
    public static int[] Walsh(int value)
    {
        // Table C-VIII: each 4-tribit quarter is 0000, 0404, 0044 or 0440 (b1b0), inverted (+4)
        // in the quarters picked by b3b2: 00 none, 01 quarters 2 and 4, 10 quarters 3 and 4,
        // 11 quarters 2 and 3.
        int[][] quarter = [[0, 0, 0, 0], [0, 4, 0, 4], [0, 0, 4, 4], [0, 4, 4, 0]];
        int[][] invert = [[0, 0, 0, 0], [0, 1, 0, 1], [0, 0, 1, 1], [0, 1, 1, 0]];
        var q = quarter[value & 3];
        var inv = invert[value >> 2];
        var w = new int[16];
        for (var i = 0; i < 16; i++)
        {
            w[i] = (q[i % 4] + (4 * inv[i / 4])) % 8;
        }

        return w;
    }

    /// <summary>The BW0 interleaver (C.5.1.2, table C-VII): for each fetched position, the stuffed bit sent there.</summary>
    public static int[] InterleaverOrder { get; } = BuildOrder(4, 13, rs: 0, cs: 1, drs: 1, dcs: 0, rf: 1, cf: 0, drf: 0, dcf: 1);

    /// <summary>The BW1 interleaver (table C-XII).</summary>
    public static int[] Bw1InterleaverOrder { get; } = BuildOrder(16, 9, rs: 0, cs: 1, drs: 1, dcs: 0, rf: 1, cf: 0, drf: 0, dcf: 1);

    /// <summary>BW3 payload sizes n (bytes per forward transmission).</summary>
    public static IReadOnlyList<int> Bw3Sizes { get; } = [64, 128, 256, 512];

    /// <summary>
    /// The one BW3 size decoded: run through C.5.1.2 as written, table C-XVI's parameters fill
    /// every cell only for n = 64 (24 × 24); for 128, 256 and 512 (R ≠ C) stuffing revisits cells.
    /// </summary>
    public const int Bw3DecodedSize = 64;

    /// <summary>The BW3 interleaver for payload size <paramref name="n"/> (table C-XVI), a permutation only for n = 64.</summary>
    public static int[] Bw3InterleaverOrder(int n)
    {
        var (rows, columns) = n switch { 64 => (24, 24), 128 => (32, 34), 256 => (44, 48), 512 => (64, 65), _ => throw new ArgumentOutOfRangeException(nameof(n)) };
        return BuildOrder(rows, columns, rs: 7, cs: 0, drs: 1, dcs: 1, rf: 1, cf: -7, drf: 0, dcf: -7);
    }

    /// <summary>The C.4.12 CRC of <paramref name="bits"/> (first bit first) with polynomial <paramref name="g"/> (bit k = coefficient of xᵏ, x^K implied), K bits, C(K−1) first.</summary>
    public static long Crc(ReadOnlySpan<byte> bits, long g, int k)
    {
        var c = 0L;
        var top = 1L << (k - 1);
        var all = (1L << k) - 1;
        foreach (var u in bits)
        {
            var feedback = u ^ ((c & top) != 0 ? 1 : 0);
            c = (c << 1) & all;
            if (feedback != 0)
            {
                c ^= g;
            }
        }

        return c;
    }

    /// <summary>x⁴ + x³ + x + 1 (C.5.2.2.6).</summary>
    public const int Crc4 = 0b1011;

    /// <summary>x⁸ + x⁷ + x⁴ + x³ + x + 1 (C.5.2.2.6).</summary>
    public const int Crc8 = 0b1001_1011;

    /// <summary>x¹² + x¹¹ + x⁹ + x⁸ + x⁷ + x⁶ + x³ + x² + x + 1 (table C-XXXVI, TM PDUs).</summary>
    public const int Crc12 = 0xBCF;

    /// <summary>x¹⁶ + x¹⁵ + x¹¹ + x⁸ + x⁶ + x⁵ + x⁴ + x³ + x + 1 (table C-XLVII, HDL_ACK).</summary>
    public const int Crc16 = 0x897B;

    /// <summary>x³² + x²⁶ + x²³ + x²² + x¹⁶ + x¹² + x¹¹ + x¹⁰ + x⁸ + x⁷ + x⁵ + x⁴ + x² + x + 1 (C.5.1.5.3, C.5.1.6.2).</summary>
    public const long Crc32 = 0x04C11DB7;

    /// <summary>BW1's K=9 rate-⅓ code (C.5.1.4.3), newest bit in the LSB.</summary>
    public static IReadOnlyList<int> Bw1Code { get; } = [0x127, 0x19B, 0x1ED];

    /// <summary>BW0's (and BW3's) K=7 rate-½ code (C.5.1.3.3, C.5.1.6.3), newest bit in the LSB.</summary>
    public static IReadOnlyList<int> Bw0Code { get; } = [ConvolutionalCode.G1, ConvolutionalCode.G2];

    /// <summary>The link ID (C.5.2.2.2) of a caller and responder address.</summary>
    public static int LinkId(int caller, int responder)
    {
        var temp1 = unchecked((uint)caller * 0x13C6EFu);
        var temp2 = unchecked((uint)responder * 0x13C6EFu);
        return (int)(((temp1 >> 4) + (temp2 >> 15)) & 0x3F);
    }

    /// <summary>The 8-PSK point for tribit <paramref name="n"/> (table C-XX: n·45°).</summary>
    public static Complex Point(int n) => Stanag4285.Point(n);

    private static int Mod(int a, int m) => ((a % m) + m) % m;

    private static int[] Parse(string table) =>
        [.. table.Split([',', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];

    private static int[] BuildOrder(int rows, int columns, int rs, int cs, int drs, int dcs, int rf, int cf, int drf, int dcf)
    {
        var n = rows * columns;
        var stuffed = new int[rows, columns];
        int r = 0, c = 0;
        for (var s = 0; s < n;)
        {
            stuffed[r, c] = s;
            s++;
            c = Mod(c + cs + (s % rows == 0 ? dcs : 0), columns);
            r = Mod(r + rs + (s % columns == 0 ? drs : 0), rows);
        }

        var order = new int[n];
        r = c = 0;
        for (var f = 0; f < n;)
        {
            order[f] = stuffed[r, c];
            f++;
            c = Mod(c + cf + (f % rows == 0 ? dcf : 0), columns);
            r = Mod(r + rf + (f % columns == 0 ? drf : 0), rows);
        }

        return order;
    }
}

/// <summary>
/// A 3G-ALE link set-up PDU (figure C-17): 26 bits, ending in a 4- or 8-bit CRC. Addresses are
/// 11 bits: member number (6 MSBs) and dwell group (5 LSBs).
/// </summary>
public abstract record Ale3GPdu
{
    /// <summary>Call types (table C-XXII).</summary>
    public static string CallTypeName(int code) => code switch
    {
        0 => "3G ARQ packet data",
        1 => "HF modem circuit",
        2 => "analog voice circuit",
        3 => "high-quality circuit",
        4 => "unicast ARQ packet",
        5 => "unicast circuit",
        6 => "multicast circuit",
        _ => "control",
    };

    /// <summary>The 26 bits, first sent first.</summary>
    public abstract byte[] Bits();

    /// <summary>Reads a PDU from 26 bits, or null if the CRC fails or the layout is reserved.</summary>
    public static Ale3GPdu? Read(ReadOnlySpan<byte> bits)
    {
        if (bits.Length != Ale3G.PayloadBits)
        {
            return null;
        }

        var copy = bits.ToArray();
        int Field(int from, int length)
        {
            var v = 0;
            for (var i = from; i < from + length; i++)
            {
                v = (v << 1) | copy[i];
            }

            return v;
        }

        if (bits[0] == 1)
        {
            // Call or notification: 4-bit CRC over the first 22 bits.
            if (bits[1] != 0 || Ale3G.Crc(bits[..22], Ale3G.Crc4, 4) != Field(22, 4))
            {
                return null;
            }

            var called = Field(2, 6);
            var third = Field(8, 3);
            var caller = (Field(11, 6) << 5) | Field(17, 5);
            return called == 0b111111 ? new Ale3GNotification(caller, third)
                : called >= 0b111100 ? null
                : new Ale3GCall(called, third, caller);
        }

        if (Ale3G.Crc(bits[..18], Ale3G.Crc8, 8) != Field(18, 8))
        {
            return null;
        }

        if (bits[1] == 0)
        {
            return new Ale3GHandshake(Field(2, 6), Field(8, 3), Field(11, 7));
        }

        return Field(2, 3) switch
        {
            0b111 when Field(5, 2) == 0b11 => new Ale3GScanningCall(Field(7, 11)),
            0b110 => new Ale3GBroadcast(Field(5, 3), Field(8, 3), Field(11, 7)),
            0b101 when bits[5] == 0 => new Ale3GGroupTime(Field(6, 5), Field(11, 4), Field(15, 3)),
            0b100 => new Ale3GTimeOffset(Field(5, 3), bits[8] == 1, Field(9, 9)),
            _ => null,
        };
    }

    /// <summary>Header bits, fields and CRC to 26 bits.</summary>
    protected static byte[] Pack(int crcBits, params (int Value, int Length)[] fields)
    {
        var bits = new List<byte>();
        foreach (var (value, length) in fields)
        {
            for (var i = length - 1; i >= 0; i--)
            {
                bits.Add((byte)((value >> i) & 1));
            }
        }

        var crc = Ale3G.Crc([.. bits], crcBits switch { 4 => Ale3G.Crc4, 8 => Ale3G.Crc8, 12 => Ale3G.Crc12, _ => Ale3G.Crc16 }, crcBits);
        for (var i = crcBits - 1; i >= 0; i--)
        {
            bits.Add((byte)((crc >> i) & 1));
        }

        return [.. bits];
    }
}

/// <summary>LE_Call: the called member number (its group is the dwell group listening), the call type and the caller's address.</summary>
public sealed record Ale3GCall(int CalledMember, int CallType, int Caller) : Ale3GPdu
{
    public override byte[] Bits() => Pack(4, (0b10, 2), (CalledMember, 6), (CallType, 3), (Caller >> 5, 6), (Caller & 31, 5));
}

/// <summary>LE_Notification: the sender's address and status (table C-XXV).</summary>
public sealed record Ale3GNotification(int Caller, int Status) : Ale3GPdu
{
    public static string StatusName(int code) => code switch
    {
        0 => "nominal",
        1 => "time server",
        6 => "commencing EMCON",
        7 => "leaving network",
        _ => $"status {code}",
    };

    public override byte[] Bits() => Pack(4, (0b10, 2), (0b111111, 6), (Status, 3), (Caller >> 5, 6), (Caller & 31, 5));
}

/// <summary>LE_Handshake: link ID, command (table C-XXIII) and its argument (channel, reason or data).</summary>
public sealed record Ale3GHandshake(int LinkId, int Command, int Argument) : Ale3GPdu
{
    public static string CommandName(int code) => code switch
    {
        0 => "continue handshake",
        1 => "commence traffic setup",
        2 => "voice traffic",
        3 => "link release",
        4 => "sync check",
        6 => "data",
        7 => "abort handshake",
        _ => $"command {code}",
    };

    /// <summary>Reasons (table C-XXIV).</summary>
    public static string ReasonName(int code) => code switch
    {
        0 => "no response",
        1 => "rejected",
        2 => "no traffic channel",
        3 => "low quality",
        _ => $"reason {code}",
    };

    public override byte[] Bits() => Pack(8, (0b00, 2), (LinkId, 6), (Command, 3), (Argument, 7));
}

/// <summary>LE_Scanning_Call (asynchronous mode): the called station's address.</summary>
public sealed record Ale3GScanningCall(int Called) : Ale3GPdu
{
    public override byte[] Bits() => Pack(8, (0b01, 2), (0b111, 3), (0b11, 2), (Called, 11));
}

/// <summary>LE_Broadcast: dwells to go, the call type of the traffic and its channel.</summary>
public sealed record Ale3GBroadcast(int Countdown, int CallType, int Channel) : Ale3GPdu
{
    public override byte[] Bits() => Pack(8, (0b01, 2), (0b110, 3), (Countdown, 3), (CallType, 3), (Channel, 7));
}

/// <summary>LE_Group_Time_Broadcast: the time server's group, dwell and slot.</summary>
public sealed record Ale3GGroupTime(int ServerGroup, int Dwell, int Slot) : Ale3GPdu
{
    public override byte[] Bits() => Pack(8, (0b01, 2), (0b101, 3), (0, 1), (ServerGroup, 5), (Dwell, 4), (Slot, 3));
}

/// <summary>LE_Time_Offset: time quality and a signed offset.</summary>
public sealed record Ale3GTimeOffset(int TimeQuality, bool Negative, int Offset) : Ale3GPdu
{
    public override byte[] Bits() => Pack(8, (0b01, 2), (0b100, 3), (TimeQuality, 3), (Negative ? 1 : 0, 1), (Offset, 9));
}
