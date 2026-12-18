namespace FlexDecoder.Modes.Ale;

/// <summary>
/// Constants of the 2G ALE waveform, MIL-STD-188-141B Appendix A (§A.5.1, §A.5.2).
/// </summary>
public static class AleSignal
{
    public const int ToneCount = 8;

    /// <summary>One tone lasts 8 ms: 125 symbols/s, 3 bits each.</summary>
    public const double SymbolSeconds = 0.008;

    /// <summary>Lowest tone, Hz above the USB dial frequency; tones are 250 Hz apart (750–2500 Hz).</summary>
    public const double FirstToneHz = 750;

    public const double ToneSpacingHz = 250;

    /// <summary>Middle of the tone band, Hz above dial: the extractor centres here.</summary>
    public const double BandCentreHz = FirstToneHz + (ToneSpacingHz * (ToneCount - 1) / 2);

    /// <summary>Bits in one transmitted copy of a word: two interleaved Golay codewords plus a stuff bit.</summary>
    public const int BitsPerCopy = 49;

    /// <summary>Each word is sent three times: 147 bits, exactly 49 tones (392 ms).</summary>
    public const int BitsPerWord = 3 * BitsPerCopy;

    public const int TonesPerWord = BitsPerWord / 3;

    public static readonly TimeSpan WordDuration = TimeSpan.FromSeconds(TonesPerWord * SymbolSeconds);

    /// <summary>Tribit carried by each tone (750 Hz first): Gray coded, Fig. A-5.</summary>
    private static readonly int[] TribitByTone = [0b000, 0b001, 0b011, 0b010, 0b110, 0b111, 0b101, 0b100];

    private static readonly int[] ToneByTribit = Invert(TribitByTone);

    /// <summary>Frequency of tone <paramref name="tone"/> (0–7), Hz above dial.</summary>
    public static double ToneHz(int tone) => FirstToneHz + (ToneSpacingHz * tone);

    public static int TribitOf(int tone) => TribitByTone[tone];

    public static int ToneOf(int tribit) => ToneByTribit[tribit];

    /// <summary>
    /// Golay (24,12) parity rows from Fig. A-7 (G = [I | P]), first data bit first.
    /// The first row is the generator polynomial x^11+x^9+x^7+x^6+x^5+x+1.
    /// </summary>
    internal static readonly int[] GolayParityRows =
    [
        0b101011100011, 0b111110010010, 0b110100101011, 0b110001110110,
        0b110011011001, 0b011001101101, 0b001100110111, 0b101101111000,
        0b010110111100, 0b001011011110, 0b101110001101, 0b010111000111,
    ];

    private static int[] Invert(int[] map)
    {
        var inverse = new int[map.Length];
        for (var i = 0; i < map.Length; i++)
        {
            inverse[map[i]] = i;
        }

        return inverse;
    }
}
