using System.Globalization;
using System.Text.RegularExpressions;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>An HF voice frequency given in message text, with the words around it.</summary>
public sealed record VoiceFrequency(double Khz, string Context);

/// <summary>
/// Finds HF voice frequencies in free text ("CONTACT GANDER RADIO 8891", "PRI 5649 SEC 8879",
/// "HF 11.336 MHZ"). Two guards keep flight numbers, times and levels out: the number must lie in
/// an aeronautical mobile HF band (ITU Radio Regulations Appendix 27 and the military AM(OR)
/// bands), and a frequency word (FREQ, KHZ, HF, PRI, SEC, CONTACT, MONITOR, RADIO …) must be near.
/// </summary>
public static partial class VoiceFrequencyFinder
{
    /// <summary>Aeronautical mobile HF bands, kHz.</summary>
    private static readonly (double Low, double High)[] Bands =
    [
        (2850, 3155), (3400, 3500), (4650, 4750), (5450, 5730), (6525, 6765), (8815, 9040),
        (10005, 10100), (11175, 11400), (13200, 13360), (15010, 15100), (17900, 18030), (21924, 22000), (23200, 23350),
    ];

    public static IReadOnlyList<VoiceFrequency> Find(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var upper = text.ToUpperInvariant();
        var found = new List<VoiceFrequency>();
        foreach (Match m in Number().Matches(upper))
        {
            var value = double.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            var mhz = m.Groups["unit"].Value == "MHZ" || (value < 30 && m.Groups["n"].Value.Contains('.', StringComparison.Ordinal));
            var khz = mhz ? value * 1000 : value;
            if (!Bands.Any(b => khz >= b.Low && khz <= b.High) || found.Any(f => Math.Abs(f.Khz - khz) < 0.05))
            {
                continue;
            }

            // A level, a time or a flight number: "FL350", "1230Z", "BA0123", "2850FT".
            var before = m.Index > 0 ? upper[m.Index - 1] : ' ';
            var afterAt = m.Index + m.Length;
            var after = afterAt < upper.Length ? upper[afterAt] : ' ';
            if (char.IsLetter(before) || (after is 'Z' or 'F' or 'M' && m.Groups["unit"].Value.Length == 0))
            {
                continue;
            }

            var from = Math.Max(0, m.Index - 30);
            var window = upper[from..Math.Min(upper.Length, afterAt + 6)];
            if (m.Groups["unit"].Value.Length == 0 && !Keyword().IsMatch(window))
            {
                continue;
            }

            var contextFrom = Math.Max(0, m.Index - 25);
            var contextTo = Math.Min(text.Length, afterAt + 15);
            var context = Regex.Replace(text[contextFrom..contextTo], @"\s+", " ").Trim();
            found.Add(new VoiceFrequency(khz, context));
        }

        return found;
    }

    [GeneratedRegex(@"(?<![\d.])(?<n>\d{1,2}\.\d{1,4}|\d{4,5}(?:\.\d{1,2})?)(?![\d.])\s?(?<unit>KHZ|MHZ)?")]
    private static partial Regex Number();

    [GeneratedRegex(@"\b(FREQ\w*|FRQ|KHZ|MHZ|HF|PRI|PRIMARY|SEC|SECONDARY|CONTACT|CTC|MONITOR|MNTR|VOICE|RADIO|SELCAL|CALL)\b")]
    private static partial Regex Keyword();
}
