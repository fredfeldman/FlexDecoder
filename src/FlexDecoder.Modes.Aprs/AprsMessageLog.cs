namespace FlexDecoder.Modes.Aprs;

public enum AprsMessageKind
{
    Message,
    Bulletin,
    Announcement,
    WeatherBulletin,
}

public enum AprsMessageState
{
    /// <summary>No ack or reject heard (bulletins are never acked).</summary>
    None,
    Acked,
    Rejected,
}

/// <summary>
/// One APRS message, bulletin or announcement (APRS 1.2 chapter 14). A message is sent again
/// until it is acked, and a bulletin is repeated for hours, so a repeat of the same text, number
/// and stations counts as the same message.
/// </summary>
public sealed class AprsMessage
{
    internal AprsMessage(AprsMessageKind kind, string from, string to, string text, string? number,
        string? relayedBy, DateTimeOffset time, double frequencyHz)
    {
        Kind = kind;
        From = from;
        To = to;
        Text = text;
        Number = number;
        RelayedBy = relayedBy;
        FirstHeard = LastHeard = time;
        FrequencyHz = frequencyHz;
    }

    public AprsMessageKind Kind { get; }

    /// <summary>The station that wrote it (for third-party traffic, the original sender).</summary>
    public string From { get; }

    /// <summary>The addressee: a callsign, or e.g. "BLN3" for a bulletin.</summary>
    public string To { get; }

    public string Text { get; }

    /// <summary>The message number as sent (with a reply-ack, "MM}AA"); null when the sender wants no ack.</summary>
    public string? Number { get; }

    /// <summary>The station that relayed it as third-party traffic, if any.</summary>
    public string? RelayedBy { get; }

    public DateTimeOffset FirstHeard { get; }

    public DateTimeOffset LastHeard { get; internal set; }

    /// <summary>How many times it has been heard.</summary>
    public int Count { get; internal set; } = 1;

    public AprsMessageState State { get; internal set; }

    public double FrequencyHz { get; internal set; }
}

/// <summary>What <see cref="AprsMessageLog.Add"/> did with a packet.</summary>
/// <param name="Added">A message heard for the first time.</param>
/// <param name="Updated">A message already in the log: heard again, or acked or rejected.</param>
public readonly record struct AprsMessageChange(AprsMessage? Added, AprsMessage? Updated);

/// <summary>
/// The messages, bulletins and announcements heard, newest last, at most <see cref="MaxMessages"/>.
/// Repeats are counted, not listed again, and an ack or reject is shown on the message it
/// answers (matched by stations and message number, chapter 14). Telemetry definitions, which
/// travel as messages, are left out. Not thread-safe: call it from one thread.
/// </summary>
public sealed class AprsMessageLog
{
    public const int MaxMessages = 2000;

    /// <summary>A repeat this long after the last copy counts as a new message.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(2);

    private readonly List<AprsMessage> _messages = [];

    public IReadOnlyList<AprsMessage> Messages => _messages;

    public AprsMessageChange Add(AprsReception reception)
    {
        var p = reception.Packet;
        var type = p.Type.StartsWith("Third-party: ", StringComparison.Ordinal) ? p.Type["Third-party: ".Length..] : p.Type;
        var to = Field(p, "Addressee");
        if (to is null)
        {
            return default;
        }

        var from = p.Station;
        var number = Field(p, "Message number");
        if (type is "Message ack" or "Message reject")
        {
            return number is null ? default : new(null, Answer(from, to, number, type == "Message ack"));
        }

        AprsMessageKind kind;
        switch (type)
        {
            case "Message": kind = AprsMessageKind.Message; break;
            case "Bulletin": kind = AprsMessageKind.Bulletin; break;
            case "Announcement": kind = AprsMessageKind.Announcement; break;
            case "Weather bulletin": kind = AprsMessageKind.WeatherBulletin; break;
            default: return default;
        }

        var text = Field(p, "Text") ?? "";
        var sender = reception.Frame.Source.ToString();
        var relayedBy = string.Equals(sender, from, StringComparison.OrdinalIgnoreCase) ? null : sender;

        for (var i = _messages.Count - 1; i >= 0; i--)
        {
            var m = _messages[i];
            if (reception.Time - m.LastHeard > RepeatWindow)
            {
                continue;
            }

            if (m.Kind == kind && Same(m.From, from) && Same(m.To, to) && m.Number == number && m.Text == text)
            {
                m.Count++;
                if (reception.Time > m.LastHeard)
                {
                    m.LastHeard = reception.Time;
                }

                m.FrequencyHz = reception.FrequencyHz;
                return new(null, m);
            }
        }

        var message = new AprsMessage(kind, from, to, text, number, relayedBy, reception.Time, reception.FrequencyHz);
        _messages.Add(message);
        if (_messages.Count > MaxMessages)
        {
            _messages.RemoveAt(0);
        }

        return new(message, null);
    }

    public void Clear() => _messages.Clear();

    /// <summary>
    /// An ack or reject goes from the addressee back to the sender with the message's number; with
    /// reply-acks ("MM}AA") the part before the brace is the number being answered.
    /// </summary>
    private AprsMessage? Answer(string from, string to, string number, bool ack)
    {
        var answered = Own(number);
        for (var i = _messages.Count - 1; i >= 0; i--)
        {
            var m = _messages[i];
            if (m.Kind == AprsMessageKind.Message && m.Number is { } n && Own(n) == answered
                && Same(m.From, to) && Same(m.To, from))
            {
                // A reject is final; an ack heard after it does not undo it.
                if (m.State == AprsMessageState.Rejected)
                {
                    return null;
                }

                var state = ack ? AprsMessageState.Acked : AprsMessageState.Rejected;
                if (m.State == state)
                {
                    return null;
                }

                m.State = state;
                return m;
            }
        }

        return null;

        static string Own(string n) => n.IndexOf('}') is var b and >= 0 ? n[..b] : n;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? Field(AprsPacket p, string key)
    {
        foreach (var f in p.Fields)
        {
            if (f.Key == key)
            {
                return f.Value;
            }
        }

        return null;
    }
}
