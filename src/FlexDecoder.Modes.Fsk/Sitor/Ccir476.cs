namespace FlexDecoder.Modes.Fsk.Sitor;

/// <summary>
/// The CCIR 476 (ITU-R M.476/M.625) 7-bit code used by SITOR and NAVTEX. Each of the 35 valid
/// characters has exactly four 1 bits. Bit 0 is the first transmitted; 1 is the mark (higher) tone.
/// The codes of all letters are as in ITU-R M.476-5, Table 1, B (the higher frequency) being 1. The
/// figures are the US teleprinter set, as fldigi also uses, which differs from the Recommendation's
/// for J, S, V and Z and fills D, F, G and H.
/// </summary>
public static class Ccir476
{
    public const int Alpha = 0x0F;     // phasing signal 1
    public const int Beta = 0x33;      // phasing signal 2
    public const int Figures = 0x36;
    public const int Letters = 0x5A;
    public const int Rep = 0x66;       // RQ / repetition, also the phasing companion of alpha
    public const int Char32 = 0x6A;    // signal 32, unused in NAVTEX
    public const int Space = 0x5C;
    public const int LineFeed = 0x6C;
    public const int CarriageReturn = 0x78;

    private static readonly (int Code, char Letter, char Figure)[] Table =
    [
        (0x17, 'J', '\''), (0x1B, 'F', '!'), (0x1D, 'C', ':'), (0x1E, 'K', '('),
        (0x27, 'W', '2'), (0x2B, 'Y', '6'), (0x2D, 'P', '0'), (0x2E, 'Q', '1'),
        (0x35, 'G', '&'), (0x39, 'M', '.'), (0x3A, 'X', '/'), (0x3C, 'V', ';'),
        (0x47, 'A', '-'), (0x4B, 'S', '\a'), (0x4D, 'I', '8'), (0x4E, 'U', '7'),
        (0x53, 'D', '$'), (0x55, 'R', '4'), (0x56, 'E', '3'), (0x59, 'N', ','),
        (0x63, 'Z', '"'), (0x65, 'L', ')'), (0x69, 'H', '#'), (0x71, 'O', '9'),
        (0x72, 'B', '?'), (0x74, 'T', '5'),
        (Space, ' ', ' '), (LineFeed, '\n', '\n'), (CarriageReturn, '\r', '\r'),
    ];

    private static readonly char[] LetterOf = Build(t => t.Letter);
    private static readonly char[] FigureOf = Build(t => t.Figure);
    private static readonly int[] CodeOfLetter = BuildReverse(t => t.Letter);
    private static readonly int[] CodeOfFigure = BuildReverse(t => t.Figure);

    /// <summary>All 35 valid codes.</summary>
    public static IReadOnlyList<int> Codes { get; } =
        [.. Table.Select(t => t.Code).Concat([Alpha, Beta, Figures, Letters, Rep, Char32]).Order()];

    public static bool IsValid(int code) => code is >= 0 and < 128 && System.Numerics.BitOperations.PopCount((uint)code) == 4;

    /// <summary>The character for <paramref name="code"/> in the given shift; '\0' for control codes.</summary>
    public static char Decode(int code, bool figures) => code is >= 0 and < 128 ? (figures ? FigureOf : LetterOf)[code] : '\0';

    /// <summary>Code for a character in letters (or, failing that, figures) shift, and which shift it needs.</summary>
    public static (int Code, bool Figures)? Encode(char c)
    {
        c = char.ToUpperInvariant(c);
        if (c < 128 && CodeOfLetter[c] >= 0)
        {
            return (CodeOfLetter[c], false);
        }

        return c < 128 && CodeOfFigure[c] >= 0 ? (CodeOfFigure[c], true) : null;
    }

    /// <summary>True for characters that print the same in either shift (space, CR, LF).</summary>
    public static bool ShiftFree(int code) => code is Space or LineFeed or CarriageReturn;

    private static char[] Build(Func<(int Code, char Letter, char Figure), char> pick)
    {
        var map = new char[128];
        foreach (var t in Table)
        {
            map[t.Code] = pick(t);
        }

        return map;
    }

    private static int[] BuildReverse(Func<(int Code, char Letter, char Figure), char> pick)
    {
        var map = Enumerable.Repeat(-1, 128).ToArray();
        foreach (var t in Table)
        {
            var c = pick(t);
            if (c < 128 && map[c] < 0)
            {
                map[c] = t.Code;
            }
        }

        return map;
    }
}
