using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Fsk.Sitor;

/// <summary>One SITOR-B character after time-diversity combining.</summary>
/// <param name="Code">CCIR 476 code (always a valid one).</param>
/// <param name="Error">Neither copy was received cleanly; <paramref name="Code"/> is the best guess.</param>
/// <param name="Sample">Input sample where the character's first copy began.</param>
public readonly record struct SitorCharacter(int Code, bool Error, long Sample);

/// <summary>
/// SITOR-B (FEC mode, as NAVTEX uses) from FSK symbols: finds the 7-bit character framing and the
/// polarity from the four-ones rule, then which character slots carry first copies, and combines
/// each first copy with its repetition five slots (35 bits) later.
/// </summary>
public sealed class SitorBReceiver
{
    private const int Bits = 7;

    /// <summary>The repetition of the character in slot k arrives in slot k + 5.</summary>
    public const int RepeatDelay = 5;

    /// <summary>Characters re-read from history when framing is found, so a message start is not lost.</summary>
    private const int BackFill = 40;

    private readonly List<float> _bits = [];
    private readonly List<long> _bitSamples = [];
    private long _bitBase;
    private readonly double[,] _score = new double[2, Bits];
    private readonly int[,] _updates = new int[2, Bits];

    private readonly List<float[]> _slots = [];
    private readonly List<long> _slotSamples = [];
    private long _slotBase;
    private readonly double[] _firstVotes = new double[2];
    private long _nextFirst;
    private double _quality;
    private int _emitted;
    private double _slotValidity;
    private int _slotsSinceLock;

    /// <summary>Sample of the last character emitted: a relock's back-fill must not repeat it.</summary>
    private long _lastEmittedSample = long.MinValue;

    public bool Locked { get; private set; }

    /// <summary>+1: mark is 1 (normal); −1: inverted.</summary>
    public int Polarity { get; private set; } = 1;

    public void Reset()
    {
        _bits.Clear();
        _bitSamples.Clear();
        _bitBase = 0;
        _lastEmittedSample = long.MinValue;
        Unlock();
    }

    public void Add(IReadOnlyList<FskSymbol> symbols, List<SitorCharacter> output)
    {
        foreach (var symbol in symbols)
        {
            _bits.Add(symbol.Soft);
            _bitSamples.Add(symbol.Sample);
            var n = _bitBase + _bits.Count - 1;
            if (Locked)
            {
                if ((n + 1) % Bits == _phaseEnd)
                {
                    AddSlot(n, output);
                }
            }
            else
            {
                Search(n, output);
            }

            if (_bits.Count > 2000)
            {
                const int drop = 1000;
                _bits.RemoveRange(0, drop);
                _bitSamples.RemoveRange(0, drop);
                _bitBase += drop;
            }
        }
    }

    // Slots end at bits n where (n + 1) % 7 == _phaseEnd.
    private long _phaseEnd;

    private float Bit(long n) => _bits[(int)(n - _bitBase)];

    private int Code(long lastBit, int polarity)
    {
        var code = 0;
        for (var k = 0; k < Bits; k++)
        {
            if (polarity * Bit(lastBit - Bits + 1 + k) > 0)
            {
                code |= 1 << k;
            }
        }

        return code;
    }

    private void Search(long n, List<SitorCharacter> output)
    {
        if (n - _bitBase < Bits - 1)
        {
            return;
        }

        var phase = (int)(n % Bits);
        for (var p = 0; p < 2; p++)
        {
            var valid = Ccir476.IsValid(Code(n, p == 0 ? 1 : -1)) ? 1.0 : 0.0;
            _score[p, phase] = (0.9 * _score[p, phase]) + (0.1 * valid);
            _updates[p, phase]++;
            if (_score[p, phase] > 0.8 && _updates[p, phase] >= 20)
            {
                var others = Enumerable.Range(0, Bits).Where(k => k != phase).Max(k => _score[p, k]);
                if (others < 0.6)
                {
                    Lock(n, p == 0 ? 1 : -1, output);
                    return;
                }
            }
        }
    }

    private void Lock(long n, int polarity, List<SitorCharacter> output)
    {
        Locked = true;
        Polarity = polarity;
        _phaseEnd = (n + 1) % Bits;
        _quality = 1;
        _emitted = 0;
        _slotValidity = 1;
        _slotsSinceLock = 0;
        _slots.Clear();
        _slotSamples.Clear();
        Array.Clear(_firstVotes);

        // Re-read the characters already in history, oldest first.
        var first = n;
        var count = 0;
        while (count < BackFill && first - Bits - Bits + 1 >= _bitBase)
        {
            first -= Bits;
            count++;
        }

        _slotBase = 0;
        _nextFirst = 0;
        for (var end = first; end <= n; end += Bits)
        {
            AddSlot(end, output);
        }
    }

    private void Unlock()
    {
        Locked = false;
        Array.Clear(_score);
        Array.Clear(_updates);
        _slots.Clear();
        _slotSamples.Clear();
    }

    private void AddSlot(long lastBit, List<SitorCharacter> output)
    {
        var soft = new float[Bits];
        for (var k = 0; k < Bits; k++)
        {
            soft[k] = Polarity * Bit(lastBit - Bits + 1 + k);
        }

        _slots.Add(soft);
        _slotSamples.Add(_bitSamples[(int)(lastBit - Bits + 1 - _bitBase)]);
        var s = _slotBase + _slots.Count - 1;

        // Which parity holds first copies: a slot equal to the one five later is a first copy;
        // alpha fills repetition slots and rep the first-copy slots while phasing.
        for (var k = 0; k < 2; k++)
        {
            _firstVotes[k] *= 0.98;
        }

        var code = Hard(soft);
        if (code == Ccir476.Alpha)
        {
            _firstVotes[(s + 1) % 2] += 0.5;
        }
        else if (code == Ccir476.Rep)
        {
            _firstVotes[s % 2] += 0.5;
        }

        if (s - RepeatDelay >= _slotBase)
        {
            var earlier = Hard(Slot(s - RepeatDelay));
            if (earlier == code && Ccir476.IsValid(code) && code is not Ccir476.Alpha and not Ccir476.Rep)
            {
                _firstVotes[(s - RepeatDelay) % 2] += 1;
            }
        }

        // Framing that no longer gives valid characters (signal gone, or locked on garbage before
        // the AFC settled), or that never shows which slots are first copies, is dropped.
        _slotValidity = (0.9 * _slotValidity) + (Ccir476.IsValid(code) ? 0.1 : 0);
        _slotsSinceLock++;
        if ((_slotsSinceLock >= 14 && _slotValidity < 0.45) || (_slotsSinceLock >= 40 && _emitted == 0 && !ParityKnown))
        {
            Unlock();
            return;
        }

        Decode(s, output);

        if (_slots.Count > 200)
        {
            const int drop = 100;
            _slots.RemoveRange(0, drop);
            _slotSamples.RemoveRange(0, drop);
            _slotBase += drop;
            _nextFirst = Math.Max(_nextFirst, _slotBase);
        }
    }

    private float[] Slot(long s) => _slots[(int)(s - _slotBase)];

    private static int Hard(float[] soft)
    {
        var code = 0;
        for (var k = 0; k < Bits; k++)
        {
            if (soft[k] > 0)
            {
                code |= 1 << k;
            }
        }

        return code;
    }

    private bool ParityKnown => FirstParity >= 0;

    private int FirstParity =>
        _firstVotes[0] >= 2 && _firstVotes[0] > 2 * _firstVotes[1] ? 0
        : _firstVotes[1] >= 2 && _firstVotes[1] > 2 * _firstVotes[0] ? 1
        : -1;

    private void Decode(long last, List<SitorCharacter> output)
    {
        var parity = FirstParity;
        if (parity < 0)
        {
            return;
        }

        while (_nextFirst + RepeatDelay <= last)
        {
            if (_nextFirst % 2 != parity)
            {
                _nextFirst++;
                continue;
            }

            var (code, error) = Combine(Slot(_nextFirst), Slot(_nextFirst + RepeatDelay));
            var sample = _slotSamples[(int)(_nextFirst - _slotBase)];

            // Characters are two slots apart; one within a slot of the last emitted is that
            // character again, re-read by the back-fill after a relock.
            var slotLength = _slotSamples.Count >= 2 ? _slotSamples[1] - _slotSamples[0] : 0;
            if (sample < _lastEmittedSample + slotLength)
            {
                _nextFirst += 2;
                continue;
            }

            _lastEmittedSample = sample;
            output.Add(new SitorCharacter(code, error, sample));
            _quality = (0.85 * _quality) + (error ? 0 : 0.15);
            _emitted++;
            _nextFirst += 2;

            if (_emitted >= 12 && _quality < 0.35)
            {
                Unlock();
                return;
            }
        }
    }

    /// <summary>Picks the character from its two copies; error when neither alone was valid or they disagree.</summary>
    internal static (int Code, bool Error) Combine(float[] first, float[] repeat)
    {
        var a = Hard(first);
        var b = Hard(repeat);
        var va = Ccir476.IsValid(a);
        var vb = Ccir476.IsValid(b);
        if (va && vb && a == b)
        {
            return (a, false);
        }

        if (va != vb)
        {
            return (va ? a : b, false);
        }

        // Phasing and idle: alpha fills repetition slots that repeat nothing, rep fills first-copy
        // slots while phasing. A pair with one of them is not a disagreement.
        if (va && vb && (b == Ccir476.Alpha || a is Ccir476.Alpha or Ccir476.Rep))
        {
            return (a, false);
        }

        // Both valid but different, or neither valid: the valid code nearest both copies together.
        var best = 0;
        var bestScore = double.NegativeInfinity;
        foreach (var c in Ccir476.Codes)
        {
            double score = 0;
            for (var k = 0; k < Bits; k++)
            {
                var sum = first[k] + repeat[k];
                score += ((c >> k) & 1) == 1 ? sum : -sum;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        return (best, true);
    }
}

/// <summary>SITOR-B characters to text: letters/figures shifts, phasing and idle signals dropped.</summary>
public sealed class SitorTextDecoder
{
    private bool _figures;

    /// <summary>The printable character, '*' for an error, or null for shifts and phasing.</summary>
    public char? Decode(SitorCharacter c)
    {
        if (c.Error)
        {
            return '*';
        }

        switch (c.Code)
        {
            case Ccir476.Letters:
                _figures = false;
                return null;
            case Ccir476.Figures:
                _figures = true;
                return null;
            case Ccir476.Alpha or Ccir476.Beta or Ccir476.Rep or Ccir476.Char32:
                return null;
        }

        var ch = Ccir476.Decode(c.Code, _figures);
        return ch == '\0' || ch == '\a' ? null : ch;
    }

    public void Reset() => _figures = false;
}

/// <summary>Text to SITOR-B FEC bits (true = mark), for tests and sensitivity sweeps.</summary>
public static class SitorBEncoder
{
    /// <summary>
    /// Phasing (rep in first-copy slots, alpha in repetition slots), then the text with each
    /// character repeated five slots later, then idle alphas while the last repetitions go out.
    /// </summary>
    public static bool[] Encode(string text, int phasingPairs = 40)
    {
        var codes = new List<int>();
        var figures = (bool?)null;
        foreach (var ch in text)
        {
            if (Ccir476.Encode(ch) is not { } e)
            {
                continue;
            }

            if (!Ccir476.ShiftFree(e.Code) && figures != e.Figures)
            {
                codes.Add(e.Figures ? Ccir476.Figures : Ccir476.Letters);
                figures = e.Figures;
            }

            codes.Add(e.Code);
        }

        var slots = new List<int>();
        for (var i = 0; i < phasingPairs; i++)
        {
            slots.Add(Ccir476.Rep);
            slots.Add(Ccir476.Alpha);
        }

        // Pair i: first copy of codes[i], then the repetition of codes[i - 2].
        for (var i = 0; i < codes.Count + 2; i++)
        {
            slots.Add(i < codes.Count ? codes[i] : Ccir476.Alpha);
            slots.Add(i >= 2 ? codes[i - 2] : Ccir476.Alpha);
        }

        for (var i = 0; i < 4; i++)
        {
            slots.Add(Ccir476.Alpha);
        }

        return [.. slots.SelectMany(code => Enumerable.Range(0, 7).Select(k => ((code >> k) & 1) == 1))];
    }
}
