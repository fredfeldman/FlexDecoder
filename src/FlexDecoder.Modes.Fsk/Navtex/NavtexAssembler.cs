using System.Text;

namespace FlexDecoder.Modes.Fsk.Navtex;

/// <summary>A NAVTEX message: <c>ZCZC B1B2B3B4</c> … <c>NNNN</c>.</summary>
/// <param name="Time">When ZCZC was received.</param>
/// <param name="Station">B1: transmitter identity, A–Z (letters are reused in each NAVAREA).</param>
/// <param name="Subject">B2: subject indicator, A–Z.</param>
/// <param name="Serial">B3B4: message number, 0–99; 00 must always be printed.</param>
/// <param name="Text">The body between the header line and NNNN.</param>
/// <param name="Characters">Characters received from ZCZC to NNNN.</param>
/// <param name="Errors">Of those, characters lost in both copies.</param>
/// <param name="Complete">NNNN was received; false when the signal was lost first.</param>
public sealed record NavtexMessage(
    DateTimeOffset Time,
    char Station,
    char Subject,
    int Serial,
    string Text,
    int Characters,
    int Errors,
    bool Complete)
{
    /// <summary>B1B2B3B4, e.g. "ZA42".</summary>
    public string Id => $"{Station}{Subject}{Serial:00}";

    /// <summary>Errors per character, 0–1.</summary>
    public double CharacterErrorRate => Characters == 0 ? 0 : (double)Errors / Characters;

    public string SubjectName => NavtexSubjects.Name(Subject);
}

public static class NavtexSubjects
{
    /// <summary>B2 subject indicator names (IMO NAVTEX Manual).</summary>
    public static string Name(char b2) => b2 switch
    {
        'A' => "Navigational warning",
        'B' => "Meteorological warning",
        'C' => "Ice report",
        'D' => "Search and rescue / piracy",
        'E' => "Meteorological forecast",
        'F' => "Pilot service",
        'G' => "AIS",
        'H' => "LORAN",
        'I' => "Spare",
        'J' => "SATNAV",
        'K' => "Other electronic navaid",
        'L' => "Navigational warning (additional)",
        'T' => "Test",
        'V' or 'W' or 'X' or 'Y' => "Special service",
        'Z' => "No messages on hand",
        _ => "Unknown subject",
    };
}

/// <summary>Turns a stream of received characters into NAVTEX messages.</summary>
public sealed class NavtexAssembler
{
    /// <summary>Longest body kept before the message is closed as incomplete.</summary>
    private const int MaxBody = 12_000;

    private readonly StringBuilder _recent = new();
    private readonly List<DateTimeOffset> _recentTimes = [];
    private readonly StringBuilder _body = new();
    private (DateTimeOffset Time, char B1, char B2, int Serial)? _header;
    private int _characters;
    private int _errors;
    private bool _skipHeaderLine;

    /// <summary>Characters since a clean "ZCZC" with no header after it, or −1.</summary>
    private int _sinceBareZczc = -1;
    private DateTimeOffset _bareZczcTime;

    /// <summary>Characters after a bare ZCZC before the message is opened with an unknown header.</summary>
    private const int UnknownHeaderAfter = 12;

    /// <summary>A message has started (header received) and has not ended.</summary>
    public bool InMessage => _header is not null;

    /// <summary>Adds one received character ('*' for an error); returns a message when one ends.</summary>
    public NavtexMessage? Add(char c, DateTimeOffset time)
    {
        NavtexMessage? done = null;
        _recent.Append(c);
        _recentTimes.Add(time);
        if (_recent.Length > 32)
        {
            _recentTimes.RemoveRange(0, _recent.Length - 32);
            _recent.Remove(0, _recent.Length - 32);
        }

        if (_header is not null)
        {
            _characters++;
            if (c == '*')
            {
                _errors++;
            }

            if (_skipHeaderLine)
            {
                // The rest of the header line (usually CR LF).
                if (c == '\n')
                {
                    _skipHeaderLine = false;
                }
            }
            else if (c != '\r')
            {
                _body.Append(c);
            }

            if (EndsWithMarker(_body, 'N'))
            {
                _body.Length -= 4;
                return Close(complete: true);
            }

            if (_body.Length > MaxBody)
            {
                return Close(complete: false);
            }
        }

        var header = FindHeader();
        if (header is null && _header is null)
        {
            header = UnknownHeader();
        }

        if (header is not null)
        {
            _sinceBareZczc = -1;
            if (_header is not null)
            {
                // A new header inside a message: the old one lost its NNNN.
                _body.Length = Math.Max(0, _body.Length - 9);
                done = Close(complete: false);
            }

            _header = header;
            _body.Clear();
            _characters = 9;
            _errors = 0;
            _skipHeaderLine = true;
            if (header.Value.Item2 == '?')
            {
                // Keep what followed the broken header, from its line end if one came through.
                var tail = _recent.ToString()[^UnknownHeaderAfter..];
                var newline = tail.IndexOf('\n');
                _characters = UnknownHeaderAfter + 4;
                _errors = tail.Count(ch => ch == '*');
                _skipHeaderLine = newline < 0;
                if (newline >= 0)
                {
                    _body.Append(tail[(newline + 1)..].Replace("\r", ""));
                }
            }

            _recent.Clear();
            _recentTimes.Clear();
        }

        return done;
    }

    /// <summary>The signal is gone: closes a message in progress as incomplete.</summary>
    public NavtexMessage? Lost()
    {
        _recent.Clear();
        _recentTimes.Clear();
        return _header is null ? null : Close(complete: false);
    }

    private NavtexMessage Close(bool complete)
    {
        var h = _header!.Value;
        var text = _body.ToString().Trim('\n', ' ', '\r');
        _header = null;
        _body.Clear();
        return new NavtexMessage(h.Time, h.B1, h.B2, h.Serial, text, _characters, _errors, complete);
    }

    /// <summary>
    /// After a clean "ZCZC" whose header never parsed, the message is opened anyway once
    /// <see cref="UnknownHeaderAfter"/> characters have followed: a fade over the header should
    /// not lose the whole text. Station and subject are '?', serial 00 (never a repeat).
    /// </summary>
    private (DateTimeOffset, char, char, int)? UnknownHeader()
    {
        if (_sinceBareZczc < 0)
        {
            if (_recent.Length >= 4 && _recent.ToString(_recent.Length - 4, 4) == "ZCZC")
            {
                _sinceBareZczc = 0;
                _bareZczcTime = _recentTimes[^4];
            }

            return null;
        }

        if (++_sinceBareZczc < UnknownHeaderAfter)
        {
            return null;
        }

        _sinceBareZczc = -1;
        return (_bareZczcTime, '?', '?', 0);
    }

    /// <summary>
    /// "ZCZC B1B2B3B4" at the end of the recent text: at most one of the four ZCZC characters may
    /// be lost; B1 and B2 must be letters and B3B4 digits.
    /// </summary>
    private (DateTimeOffset, char, char, int)? FindHeader()
    {
        var r = _recent;
        if (r.Length < 9)
        {
            return null;
        }

        var start = r.Length - 9;
        if (r[start + 4] is not ' ' and not '*')
        {
            return null;
        }

        var good = 0;
        var bad = 0;
        for (var i = 0; i < 4; i++)
        {
            var want = i % 2 == 0 ? 'Z' : 'C';
            if (r[start + i] == want)
            {
                good++;
            }
            else if (r[start + i] != '*')
            {
                bad++;
            }
        }

        var b1 = r[start + 5];
        var b2 = r[start + 6];
        var b3 = r[start + 7];
        var b4 = r[start + 8];
        if (good < 3 || bad > 0 || !char.IsAsciiLetterUpper(b1) || !char.IsAsciiLetterUpper(b2)
            || !char.IsAsciiDigit(b3) || !char.IsAsciiDigit(b4))
        {
            return null;
        }

        return (_recentTimes[start], b1, b2, ((b3 - '0') * 10) + (b4 - '0'));
    }

    /// <summary>The text ends with four of <paramref name="letter"/>, at most one of them lost.</summary>
    private static bool EndsWithMarker(StringBuilder text, char letter)
    {
        if (text.Length < 4)
        {
            return false;
        }

        var good = 0;
        for (var i = text.Length - 4; i < text.Length; i++)
        {
            if (text[i] == letter)
            {
                good++;
            }
            else if (text[i] != '*')
            {
                return false;
            }
        }

        return good >= 3;
    }
}

/// <summary>A NAVTEX message as transmitted, for tests.</summary>
public static class NavtexEncoder
{
    public static string Message(char station, char subject, int serial, string body) =>
        $"ZCZC {station}{subject}{serial:00}\r\n{body}\r\nNNNN\r\n\n";
}
