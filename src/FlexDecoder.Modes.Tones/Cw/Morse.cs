using System.Collections.Frozen;
using System.Text;

namespace FlexDecoder.Modes.Tones.Cw;

/// <summary>International Morse code (ITU-R M.1677-1).</summary>
public static class Morse
{
    /// <summary>What an element group that is no character is shown as.</summary>
    public const string Unknown = "_";

    /// <summary>Characters, then the procedure signals that have no character of their own.</summary>
    private static readonly (string Text, string Code)[] Table =
    [
        ("A", ".-"), ("B", "-..."), ("C", "-.-."), ("D", "-.."), ("E", "."), ("F", "..-."), ("G", "--."),
        ("H", "...."), ("I", ".."), ("J", ".---"), ("K", "-.-"), ("L", ".-.."), ("M", "--"), ("N", "-."),
        ("O", "---"), ("P", ".--."), ("Q", "--.-"), ("R", ".-."), ("S", "..."), ("T", "-"), ("U", "..-"),
        ("V", "...-"), ("W", ".--"), ("X", "-..-"), ("Y", "-.--"), ("Z", "--.."),
        ("1", ".----"), ("2", "..---"), ("3", "...--"), ("4", "....-"), ("5", "....."),
        ("6", "-...."), ("7", "--..."), ("8", "---.."), ("9", "----."), ("0", "-----"),
        (".", ".-.-.-"), (",", "--..--"), (":", "---..."), ("?", "..--.."), ("'", ".----."), ("-", "-....-"),
        ("/", "-..-."), ("(", "-.--."), (")", "-.--.-"), ("\"", ".-..-."), ("=", "-...-"), ("+", ".-.-."), ("@", ".--.-."),
        ("<SK>", "...-.-"), ("<AS>", ".-..."), ("<KA>", "-.-.-"), ("<SN>", "...-."), ("<HH>", "........"), ("<SOS>", "...---..."),
    ];

    private static readonly FrozenDictionary<string, string> ByCode = Table.ToFrozenDictionary(t => t.Code, t => t.Text);
    private static readonly FrozenDictionary<string, string> ByText = Table.ToFrozenDictionary(t => t.Text, t => t.Code);

    /// <summary>
    /// Roughly how often characters come up in amateur and beacon traffic, percent: English text
    /// with more figures, and Q, K, C and D from the abbreviations. Those left out are rare.
    /// </summary>
    private static readonly FrozenDictionary<string, double> Frequency = new Dictionary<string, double>
    {
        ["E"] = 10, ["T"] = 8, ["A"] = 7, ["O"] = 6.5, ["R"] = 6, ["N"] = 6, ["I"] = 5.5, ["S"] = 5, ["D"] = 4, ["C"] = 4, ["H"] = 4,
        ["L"] = 3, ["M"] = 3, ["K"] = 3, ["U"] = 3, ["W"] = 3, ["F"] = 2.3, ["G"] = 2, ["P"] = 2, ["Q"] = 2, ["B"] = 1.6, ["Y"] = 1.6,
        ["V"] = 1, ["X"] = 0.8, ["J"] = 0.5, ["Z"] = 0.5, ["5"] = 2, ["9"] = 2, ["1"] = 1.2, ["2"] = 1.2, ["3"] = 1.2, ["4"] = 1.2,
        ["6"] = 1.2, ["7"] = 1.2, ["8"] = 1.2, ["0"] = 1.2, ["?"] = 0.7, ["/"] = 0.7, ["="] = 0.5, ["."] = 0.4, [","] = 0.4, ["+"] = 0.3, ["<SK>"] = 0.3,
    }.ToFrozenDictionary();

    /// <summary>
    /// How much more likely (log) an element group is in real traffic than from something keyed at
    /// random, where every further element halves the choice: positive for most letters and all
    /// figures, negative for E and T, which random keying is full of, and for no character at all.
    /// </summary>
    internal static double Plausibility(string code)
    {
        const double Another = 0.6;
        const double Most = 2;
        if (Decode(code) is not { } text)
        {
            return -3;
        }

        var random = (1 - Another) * Math.Pow(Another, code.Length - 1) * Math.Pow(0.5, code.Length);
        return Math.Min(Most, Math.Log(Frequency.GetValueOrDefault(text, 0.1) / 100 / random));
    }

    /// <summary>The character for dots and dashes (".-"), or null.</summary>
    public static string? Decode(string code) => ByCode.GetValueOrDefault(code);

    /// <summary>
    /// Text as code: characters separated by a space, words by " / ". Procedure signals are
    /// written "&lt;SK&gt;"; characters without a code are left out.
    /// </summary>
    public static string Encode(string text)
    {
        var words = text.ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" / ", words.Select(EncodeWord).Where(w => w.Length > 0));
    }

    private static string EncodeWord(string word)
    {
        var codes = new List<string>();
        for (var i = 0; i < word.Length; i++)
        {
            var end = word[i] == '<' ? word.IndexOf('>', i) : i;
            var text = word[i..((end < i ? i : end) + 1)];
            if (ByText.TryGetValue(text, out var code))
            {
                codes.Add(code);
            }

            i += text.Length - 1;
        }

        return string.Join(' ', codes);
    }

    /// <summary>The transmission as marks (+) and gaps (−) in dot lengths, starting and ending with a mark.</summary>
    internal static IEnumerable<double> Elements(string text)
    {
        var first = true;
        var pending = 0.0;
        foreach (var c in Encode(text))
        {
            switch (c)
            {
                case ' ':
                    pending = Math.Max(pending, 3);
                    break;
                case '/':
                    pending = 7;
                    break;
                default:
                    if (!first)
                    {
                        yield return -Math.Max(pending, 1);
                    }

                    yield return c == '-' ? 3 : 1;
                    pending = 0;
                    first = false;
                    break;
            }
        }
    }
}
