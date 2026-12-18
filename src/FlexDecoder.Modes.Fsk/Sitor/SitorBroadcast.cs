using System.Text;
using FlexDecoder.Modes.Fsk.Navtex;

namespace FlexDecoder.Modes.Fsk.Sitor;

/// <summary>
/// One SITOR-B broadcast transmission (or one part of a long one): the text from the first
/// printed character to the idle that ended it.
/// </summary>
/// <param name="Start">Time of the first printed character.</param>
/// <param name="End">Time of the last printed character.</param>
/// <param name="Text">Everything printed, with '*' for characters lost in both copies.</param>
/// <param name="Characters">Printed characters (letters, figures, spaces, line ends).</param>
/// <param name="Errors">Characters lost in both copies.</param>
/// <param name="Part">1 for a whole transmission; 2, 3 … for the later parts of one that was cut for length.</param>
/// <param name="Continues">Cut for length: the next part follows.</param>
/// <param name="Navtex">NAVTEX-framed messages (ZCZC … NNNN) found in the text.</param>
public sealed record SitorTransmission(
    DateTimeOffset Start,
    DateTimeOffset End,
    string Text,
    int Characters,
    int Errors,
    int Part,
    bool Continues,
    IReadOnlyList<NavtexMessage> Navtex)
{
    public double CharacterErrorRate => Characters == 0 ? 0 : (double)Errors / Characters;

    public TimeSpan Duration => End - Start;
}

/// <summary>
/// Collects SITOR-B text into transmissions: one starts at the first printed character and
/// ends after <see cref="IdleSeconds"/> without one (the station idles on phasing signals, or
/// is gone). A transmission longer than <see cref="MaxCharacters"/> is closed and continued as
/// a new part, so press and weather broadcasts that run for hours still come out in pieces.
/// NAVTEX-framed messages inside the text are recognised as well.
/// </summary>
public sealed class SitorBroadcastAssembler(double idleSeconds = SitorBroadcastAssembler.DefaultIdleSeconds, int maxCharacters = SitorBroadcastAssembler.DefaultMaxCharacters)
{
    public const double DefaultIdleSeconds = 30;

    public const int DefaultMaxCharacters = 20_000;

    private readonly StringBuilder _text = new();
    private readonly NavtexAssembler _navtex = new();
    private readonly List<NavtexMessage> _navtexMessages = [];
    private DateTimeOffset _start;
    private DateTimeOffset _last;
    private int _errors;
    private int _part = 1;

    public double IdleSeconds { get; } = idleSeconds;

    public int MaxCharacters { get; } = maxCharacters;

    /// <summary>A transmission has started and not yet ended.</summary>
    public bool InTransmission => _text.Length > 0;

    /// <summary>Start of the transmission in progress.</summary>
    public DateTimeOffset Start => _start;

    /// <summary>Text of the transmission in progress.</summary>
    public string Text => _text.ToString();

    /// <summary>
    /// Adds a printed character (from <see cref="SitorTextDecoder"/>). Returns a transmission that
    /// ended before it (idle too long) or that this character filled up; otherwise null.
    /// </summary>
    public SitorTransmission? Add(char c, DateTimeOffset time)
    {
        SitorTransmission? ended = null;
        if (InTransmission && (time - _last).TotalSeconds > IdleSeconds)
        {
            ended = Close(continues: false);
        }

        if (!InTransmission)
        {
            _start = time;
            _errors = 0;
        }

        _text.Append(c);
        _last = time;
        if (c == '*')
        {
            _errors++;
        }

        if (_navtex.Add(c, time) is { } message)
        {
            _navtexMessages.Add(message);
        }

        // Cut at a line end once full, or anywhere if a line never ends.
        if (_text.Length >= MaxCharacters && (c == '\n' || _text.Length >= MaxCharacters + 200))
        {
            ended ??= Close(continues: true);
        }

        return ended;
    }

    /// <summary>The transmission in progress, if the last character was over <see cref="IdleSeconds"/> before <paramref name="now"/>.</summary>
    public SitorTransmission? Idle(DateTimeOffset now) =>
        InTransmission && (now - _last).TotalSeconds > IdleSeconds ? Close(continues: false) : null;

    /// <summary>Ends the transmission in progress now (signal lost, stream stopped).</summary>
    public SitorTransmission? End() => InTransmission ? Close(continues: false) : null;

    private SitorTransmission Close(bool continues)
    {
        if (!continues && _navtex.Lost() is { } lost)
        {
            _navtexMessages.Add(lost);
        }

        var text = _text.ToString();
        var transmission = new SitorTransmission(_start, _last, text, CountPrinted(text), _errors, _part, continues, [.. _navtexMessages]);
        _text.Clear();
        _navtexMessages.Clear();
        _errors = 0;
        _part = continues ? _part + 1 : 1;
        return transmission;
    }

    private static int CountPrinted(string text) => text.Count(c => c != '\r');

    public void Reset()
    {
        _text.Clear();
        _navtexMessages.Clear();
        _navtex.Lost();
        _errors = 0;
        _part = 1;
    }
}
