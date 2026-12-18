using System.Text;

namespace FlexDecoder.Modes.Ale;

/// <summary>Word preambles, Table A-VIII (the 3 bits at the start of every word).</summary>
public enum AlePreamble
{
    Data = 0,
    Thru = 1,
    To = 2,
    Twas = 3,
    From = 4,
    Tis = 5,
    Cmd = 6,
    Rep = 7,
}

/// <summary>A decoded 24-bit ALE word: preamble plus three 7-bit characters.</summary>
/// <param name="Bits">The word, W1 (first sent) in bit 23.</param>
/// <param name="StartSample">Channel sample index where the word's first tone began.</param>
/// <param name="Unanimous">How many of the 48 majority votes were 3-of-3 (48 = clean).</param>
/// <param name="Corrected">Bits the two Golay decodes corrected (0–6).</param>
public sealed record AleWord(int Bits, long StartSample, int Unanimous, int Corrected)
{
    public AlePreamble Preamble => (AlePreamble)((Bits >> 21) & 0b111);

    public char Char1 => (char)((Bits >> 14) & 0x7F);

    public char Char2 => (char)((Bits >> 7) & 0x7F);

    public char Char3 => (char)(Bits & 0x7F);

    public string Text => new([Char1, Char2, Char3]);

    /// <summary>Same content, ignoring where and how well it was received.</summary>
    public bool SameContent(AleWord other) => Bits == other.Bits;

    public static int Pack(AlePreamble preamble, string text)
    {
        if (text.Length != 3 || text.Any(c => c > 0x7F))
        {
            throw new ArgumentException("A word carries exactly three 7-bit characters.", nameof(text));
        }

        return ((int)preamble << 21) | (text[0] << 14) | (text[1] << 7) | text[2];
    }

    /// <summary>Basic 38 set (§A.5.2.4.2): A–Z, 0–9, @ and ?. Used for all addresses.</summary>
    public static bool IsBasic(char c) => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '@' or '?';

    /// <summary>Expanded 64 set (§A.5.2.4.3): ASCII 0x20–0x5F. Used for AMD text.</summary>
    public static bool IsExpanded(char c) => c is >= ' ' and <= '_';

    /// <summary>First character of a CMD word that marks a command (0x60–0x7F, Table A-XVI); others start AMD text.</summary>
    public static bool IsCommand(char c) => c is >= '`' and <= '\x7f';

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append(Preamble.ToString().ToUpperInvariant()).Append(' ');
        foreach (var c in Text)
        {
            sb.Append(c is >= ' ' and < (char)0x7F ? c : '·');
        }

        return sb.ToString();
    }
}
