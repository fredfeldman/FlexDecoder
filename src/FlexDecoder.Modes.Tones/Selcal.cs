namespace FlexDecoder.Modes.Tones;

/// <summary>
/// SELCAL, aviation selective calling: four audio tones sent as two pulses of two tones each.
/// Everything here is from Aviation Spectrum Resources Inc. (ASRI, the SELCAL registrar),
/// "Selective Calling (SELCAL) Users Guide", Rev E, 10 September 2024, §2.4 and table 2-1:
/// the 32 tones and their designators (A–S without I, N, O from the 16-tone system of 1985;
/// T–Z and 1–9 added on 3 November 2022), "two consecutive tone pulses, with each pulse
/// containing two simultaneously transmitted tones", pulses "1.0 plus or minus 0.25 seconds"
/// long "separated by an interval of 0.2 plus or minus 0.1 second". Code rules from ASRI,
/// "How SELCAL works" (asri.aero/selcal/how-selcal-works): a character is never repeated in a
/// code, and each pair is written lowest character first.
/// </summary>
public static class Selcal
{
    /// <summary>Tone designators, in the order of <see cref="FrequenciesHz"/>.</summary>
    public const string Designators = "ABCDEFGHJKLMPQRSTUVWXYZ123456789";

    /// <summary>Tone frequencies, Hz (ASRI table 2-1).</summary>
    public static readonly double[] FrequenciesHz =
    [
        312.6, 346.7, 384.6, 426.6, 473.2, 524.8, 582.1, 645.7,
        716.1, 794.3, 881.0, 977.2, 1083.9, 1202.3, 1333.5, 1479.1,
        329.2, 365.2, 405.0, 449.3, 498.3, 552.7, 613.1, 680.0,
        754.2, 836.6, 927.9, 1029.2, 1141.6, 1266.2, 1404.4, 1557.8,
    ];

    /// <summary>Tones of the original 16-tone system (A–S).</summary>
    public const int ClassicTones = 16;

    /// <summary>Nominal pulse length and its tolerance, seconds.</summary>
    public const double PulseSeconds = 1.0, PulseToleranceSeconds = 0.25;

    /// <summary>Nominal interval between the pulses and its tolerance, seconds.</summary>
    public const double GapSeconds = 0.2, GapToleranceSeconds = 0.1;

    /// <summary>Lowest and highest tone, Hz.</summary>
    public static double LowestHz => FrequenciesHz.Min();

    public static double HighestHz => FrequenciesHz.Max();

    public static int IndexOf(char designator) => Designators.IndexOf(char.ToUpperInvariant(designator));

    /// <summary>
    /// The code as registered: "AB-CD", each pair lowest character first. ASRI gives the rule as
    /// "lowest alphanumeric character first" with "'5' must be before '8'" as its example; how a
    /// letter and a digit compare is not stated, so the plain character order is used (digits first).
    /// </summary>
    public static string Format(int a, int b, int c, int d) => $"{Pair(a, b)}-{Pair(c, d)}";

    private static string Pair(int x, int y)
    {
        var p = Designators[x];
        var q = Designators[y];
        return p < q ? $"{p}{q}" : $"{q}{p}";
    }

    /// <summary>
    /// Reads a code such as "AB-CD" or "ABCD" into its four tone indices, first pulse first.
    /// False when a character is not a tone or is repeated.
    /// </summary>
    public static bool TryParse(string code, out int[] tones)
    {
        tones = [];
        var chars = code.Where(ch => ch != '-' && !char.IsWhiteSpace(ch)).ToArray();
        if (chars.Length != 4)
        {
            return false;
        }

        var indices = chars.Select(IndexOf).ToArray();
        if (indices.Any(i => i < 0) || indices.Distinct().Count() != 4)
        {
            return false;
        }

        tones = indices;
        return true;
    }

    /// <summary>True when every tone of the code is one of the original 16.</summary>
    public static bool IsClassic(IEnumerable<int> tones) => tones.All(t => t < ClassicTones);
}
