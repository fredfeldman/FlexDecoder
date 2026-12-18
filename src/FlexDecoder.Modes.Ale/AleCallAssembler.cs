namespace FlexDecoder.Modes.Ale;

public enum AleCallKind
{
    /// <summary>Only TIS/TWAS words: a station announcing itself.</summary>
    Sounding,

    /// <summary>A call to one or more stations (TO or THRU words).</summary>
    Call,

    /// <summary>Words without an address, e.g. the middle of a call heard after a fade.</summary>
    Fragment,
}

/// <summary>One part of a call: a preamble type and its (possibly multi-word) content.</summary>
public sealed record AleField(string Kind, string Text)
{
    public override string ToString() => $"[{Kind}] {Text}";
}

/// <summary>A transmission: consecutive ALE words, reduced to readable fields.</summary>
public sealed record AleCall(
    TimeSpan Start,
    TimeSpan Duration,
    AleCallKind Kind,
    string? From,
    IReadOnlyList<string> To,
    bool? AcceptingCalls,
    string? Message,
    IReadOnlyList<AleField> Fields,
    IReadOnlyList<AleWord> Words)
{
    /// <summary>Lowest vote quality among the words, 0–48.</summary>
    public int WorstUnanimous => Words.Count == 0 ? 0 : Words.Min(w => w.Unanimous);

    public string Text => string.Join(" ", Fields);

    public override string ToString() => Text;
}

/// <summary>
/// Groups decoded words into transmissions and turns them into fields: an address spans its
/// first word plus DATA/REP continuations (§A.5.2.4.4), repeats from scanning and leading calls
/// are collapsed, "@" padding is removed.
/// </summary>
/// <remarks>
/// Words of one transmission follow each other without gaps, so they start a whole number of
/// word lengths apart. A gap of up to <see cref="MaxMissedWords"/> lost words that stays on that
/// grid (within a symbol) is the same transmission; any other gap starts a new one.
/// </remarks>
public sealed class AleCallAssembler(double sampleRate)
{
    /// <summary>Words that may be lost to a fade inside one transmission without splitting it.</summary>
    public const int MaxMissedWords = 2;

    private readonly long _wordSamples = (long)Math.Round(AleSignal.WordDuration.TotalSeconds * sampleRate);
    private readonly long _symbolSamples = (long)Math.Round(AleSignal.SymbolSeconds * sampleRate);
    private readonly List<AleWord> _words = [];

    /// <summary>Adds a word; returns the transmission it ended, if it does not continue the one in progress.</summary>
    public AleCall? Add(AleWord word)
    {
        AleCall? finished = null;
        if (_words.Count > 0 && !Continues(word.StartSample - _words[^1].StartSample))
        {
            finished = Build();
        }

        _words.Add(word);
        return finished;
    }

    private bool Continues(long gap)
    {
        if (gap <= _wordSamples * 3 / 2)
        {
            return true; // the next word
        }

        var words = (long)Math.Round((double)gap / _wordSamples);
        return words <= MaxMissedWords + 1 && Math.Abs(gap - (words * _wordSamples)) <= _symbolSamples;
    }

    /// <summary>Ends the transmission in progress if nothing has been heard for a while.</summary>
    /// <param name="currentSample">Channel sample the decoder has reached.</param>
    /// <remarks>
    /// The decoder hands a word over about 1.5 words after it starts, so the next word that could
    /// still continue the transmission (after <see cref="MaxMissedWords"/> lost ones) is final by
    /// <see cref="MaxMissedWords"/> + 3 words after the last one.
    /// </remarks>
    public AleCall? Tick(long currentSample) =>
        _words.Count > 0 && currentSample - _words[^1].StartSample > _wordSamples * (MaxMissedWords + 3) ? Build() : null;

    /// <summary>Ends the transmission in progress (end of input).</summary>
    public AleCall? Flush() => _words.Count > 0 ? Build() : null;

    private AleCall Build()
    {
        var words = _words.ToList();
        _words.Clear();

        // Scanning calls and soundings repeat the same word many times.
        var distinct = new List<AleWord>();
        foreach (var w in words)
        {
            if (distinct.Count == 0 || !distinct[^1].SameContent(w))
            {
                distinct.Add(w);
            }
        }

        var fields = new List<(string Kind, string Text, bool Continues, int Words)>();
        foreach (var w in distinct)
        {
            switch (w.Preamble)
            {
                case AlePreamble.To or AlePreamble.Tis or AlePreamble.Twas or AlePreamble.Thru or AlePreamble.From:
                    fields.Add((w.Preamble.ToString().ToUpperInvariant(), w.Text, true, 1));
                    break;
                case AlePreamble.Cmd when AleWord.IsCommand(w.Char1):
                    fields.Add(("CMD", DescribeCommand(w), false, 1));
                    break;
                case AlePreamble.Cmd:
                    fields.Add(("AMD", w.Text, true, 1));
                    break;
                default: // DATA / REP
                    if (fields.Count > 0 && fields[^1].Continues)
                    {
                        fields[^1] = fields[^1] with { Text = fields[^1].Text + w.Text, Words = fields[^1].Words + 1 };
                    }
                    else
                    {
                        fields.Add((w.Preamble.ToString().ToUpperInvariant(), w.Text, false, 1));
                    }

                    break;
            }
        }

        var cleaned = fields.Select(f => (Field: new AleField(f.Kind, Clean(f.Kind, f.Text)), f.Words)).ToList();

        // Collapse repeats: the same field twice in a row (an address sent twice), or a scanning
        // call (the first word of an address, "TO MIS") followed by the whole address ("TO MISSISSIPPI").
        // Two different one-word addresses ("TO AB", "TO ABC") are both kept.
        for (var i = cleaned.Count - 2; i >= 0; i--)
        {
            var (a, aWords) = cleaned[i];
            var (b, bWords) = cleaned[i + 1];
            if (a == b || (a.Kind == b.Kind && IsAddress(a.Kind) && aWords == 1 && bWords > 1
                           && b.Text.StartsWith(a.Text, StringComparison.Ordinal)))
            {
                cleaned.RemoveAt(i);
            }
        }

        var result = cleaned.Select(c => c.Field).ToList();
        var to = result.Where(f => f.Kind is "TO" or "THRU").Select(f => f.Text).Distinct().ToList();
        var self = result.LastOrDefault(f => f.Kind is "TIS" or "TWAS");

        // FROM identifies the sender inside a call (e.g. before a message) when no TIS/TWAS was heard.
        var from = self?.Text ?? result.LastOrDefault(f => f.Kind == "FROM")?.Text;
        var amd = result.Where(f => f.Kind == "AMD").Select(f => f.Text).ToList();
        var kind = to.Count > 0 ? AleCallKind.Call : self is not null ? AleCallKind.Sounding : AleCallKind.Fragment;

        var start = words[0].StartSample;
        var end = words[^1].StartSample + _wordSamples;
        return new AleCall(
            TimeSpan.FromSeconds(start / sampleRate),
            TimeSpan.FromSeconds((end - start) / sampleRate),
            kind,
            from,
            to,
            self is null ? null : self.Kind == "TIS",
            amd.Count > 0 ? string.Join(" ", amd) : null,
            result,
            words);
    }

    private static bool IsAddress(string kind) => kind is "TO" or "THRU" or "TIS" or "TWAS" or "FROM";

    private static string Clean(string kind, string text) => kind switch
    {
        "AMD" => text.TrimEnd(' '),
        "CMD" or "DATA" or "REP" => text,
        _ => text.TrimEnd('@') is { Length: > 0 } trimmed ? trimmed : text, // keep special addresses like @@@
    };

    private static string DescribeCommand(AleWord w)
    {
        switch (w.Char1)
        {
            case 'a':
                // W15–W19: SINAD in dB (31 = not measured).
                var sinad = (w.Bits >> 5) & 0x1F;
                return sinad == 31 ? "LQA" : $"LQA SINAD {sinad} dB";
            case '`': return "LQA (advanced)";
            case 'b': return "data block";
            case 'c': return "channels";
            case 'd': return "DTM";
            case 'f': return "frequency";
            case 'm': return "mode";
            case 'n': return "noise";
            case 'p': return "power";
            case 'r': return "LQA report";
            case 't': return "time";
            default: return $"? 0x{w.Bits & 0x1FFFFF:X6}";
        }
    }
}
