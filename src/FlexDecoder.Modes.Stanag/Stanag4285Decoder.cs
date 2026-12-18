using System.Numerics;

namespace FlexDecoder.Modes.Stanag;

/// <summary>A message between SOM and EOM (or cut short), as one candidate rate decoded it.</summary>
/// <param name="Complete">Ended by its EOM; false when the signal was lost first.</param>
/// <param name="Bits">The message bits (SOM and EOM left out).</param>
internal sealed record Stanag4285Message(Stanag4285Mode Mode, bool Complete, IReadOnlyList<byte> Bits);

/// <summary>
/// Finds the data rate and interleaver of a STANAG 4285 signal (the waveform does not say) and
/// decodes its messages. Every coded rate runs at once, each with its own deinterleaver and
/// Viterbi; the one whose decisions, re-encoded, agree with what was received is the rate in use
/// (a wrong guess disagrees on a third or more of the chips). Uncoded data cannot be checked this
/// way: it is assumed only when no coded rate fits, and the constellation then says which.
/// </summary>
internal sealed class Stanag4285Decoder
{
    /// <summary>Chips compared before a candidate's agreement is judged.</summary>
    private const int Window = 384;

    /// <summary>Disagreement below which a coded rate is taken as the one in use.</summary>
    public const double LockRate = 0.12;

    /// <summary>Disagreement below which a rate is taken without having seen its SOM (three windows running).</summary>
    public const double MidMessageLockRate = 0.07;

    /// <summary>Disagreement above which a locked rate is given up.</summary>
    private const double UnlockRate = 0.25;

    /// <summary>Frames without any coded rate fitting before the data is taken as uncoded (longer than the long interleaver).</summary>
    private const int UncodedAfterFrames = 120;

    private const int MaxMessageBits = 1 << 21;

    private readonly List<Candidate> _candidates = [.. Stanag4285Mode.All.Where(m => m.Coded).Select(m => new Candidate(m))];
    private readonly List<byte> _uncodedBits = [];
    private Candidate? _active;
    private int _frames;
    private readonly long[] _phases = new long[8];

    /// <summary>The coded rate in use, once found.</summary>
    public Stanag4285Mode? Mode => _active?.Mode ?? (_frames >= UncodedAfterFrames ? UncodedMode : null);

    /// <summary>Disagreement of the rate in use, as last judged.</summary>
    public double? ChipErrorRate => _active?.Rate;

    /// <summary>
    /// Bits per symbol the data constellation looks like: 1, 2 or 3 (0 until enough reliable
    /// symbols). Judged from which of the eight phases the reliable symbols fall on, leaving out
    /// the commonest: constant data (flush zeros, idle) piles onto one point whatever the modulation.
    /// </summary>
    public int ConstellationBits
    {
        get
        {
            var common = Array.IndexOf(_phases, _phases.Max());
            long rest = 0, odd = 0, quarter = 0;
            for (var s = 0; s < 8; s++)
            {
                if (s == common)
                {
                    continue;
                }

                rest += _phases[s];
                odd += s % 2 == 1 ? _phases[s] : 0;
                quarter += s % 4 == 2 ? _phases[s] : 0;
            }

            if (rest < 64)
            {
                return 0;
            }

            return odd > 0.3 * rest ? 3 : quarter > 0.3 * rest ? 2 : 1;
        }
    }

    private Stanag4285Mode UncodedMode => new(1200 * ConstellationBits, Coded: false);

    /// <summary>Raised when the rate in use is found (or changes).</summary>
    public event Action<Stanag4285Mode>? ModeFound;

    /// <summary>Raised for each message the rate in use completes.</summary>
    public event Action<Stanag4285Message>? MessageDecoded;

    public void Add(Stanag4285Frame frame)
    {
        _frames++;

        // Reliable symbols only (about 5 dB or better): noisier ones spill into neighbouring phases.
        for (var i = 0; i < frame.Symbols.Length; i++)
        {
            if (frame.Variance[i] < 0.3)
            {
                _phases[Nearest(frame.Symbols[i], 3)]++;
            }
        }

        foreach (var c in _candidates)
        {
            c.Add(frame);
        }

        // The active rate. A candidate that found a SOM and fits wins outright. Without one (joined
        // mid-message), a candidate must fit closely over three windows of data-like bits: the flush zeros
        // after an EOM, constant on air, fit many wrong rates as well. Kept until it stops fitting.
        if (_active is { Rate: > UnlockRate })
        {
            _active = null;
        }

        // Without a SOM only rates whose constellation the signal shows are eligible. (A SOM is
        // evidence enough: the constellation is misjudged while data is sparse among zeros, as
        // when a long interleaver fills.)
        var bits = ConstellationBits;
        var eligible = _candidates.Where(c => c.Mode.BitsPerSymbol == bits).ToList();
        var started = _candidates.Where(c => c.SawStart && c.Rate < LockRate).MinBy(c => c.Rate);
        var chosen = started is not null && _active is not { SawStart: true } ? started
            : _active is null ? eligible.Where(c => c.GoodWindows >= 3).MinBy(c => c.Rate)
            : null;
        if (chosen is not null && chosen != _active)
        {
            _active = chosen;
            ModeFound?.Invoke(chosen.Mode);
        }

        if (_active is not null)
        {
            foreach (var m in _active.TakeMessages())
            {
                MessageDecoded?.Invoke(m);
            }
        }
        else if (_frames >= UncodedAfterFrames && ConstellationBits > 0)
        {
            if (_frames == UncodedAfterFrames)
            {
                ModeFound?.Invoke(UncodedMode);
            }

            var demap = Stanag4285.Demap(ConstellationBits);
            for (var i = 0; i < frame.Symbols.Length; i++)
            {
                var n = Nearest(frame.Symbols[i], ConstellationBits);
                foreach (var bit in demap[n])
                {
                    _uncodedBits.Add((byte)bit);
                }
            }

            if (_uncodedBits.Count > MaxMessageBits)
            {
                _uncodedBits.RemoveRange(0, _uncodedBits.Count - MaxMessageBits);
            }
        }
    }

    /// <summary>The signal ended: the message under way (coded, cut short) or the uncoded data received.</summary>
    public void End()
    {
        if (_active?.Pending() is { } message)
        {
            MessageDecoded?.Invoke(message);
        }
        else if (_active is null && _uncodedBits.Count > 0)
        {
            MessageDecoded?.Invoke(new Stanag4285Message(UncodedMode, false, [.. _uncodedBits]));
        }
    }

    private static int Nearest(Complex z, int bits)
    {
        var step = 8 >> bits; // symbol numbers used: multiples of 4, 2 or 1
        var n = (int)Math.Round(z.Phase / (Math.PI / 4));
        n = ((n % 8) + 8) % 8;
        return (int)Math.Round((double)n / step) * step % 8;
    }

    /// <summary>One guess at the rate and interleaver.</summary>
    private sealed class Candidate(Stanag4285Mode mode)
    {
        private readonly Stanag4285Deinterleaver _deinterleaver = new(mode);
        private readonly StreamingViterbi _viterbi = new();
        private readonly int[][] _demap = Stanag4285.Demap(mode.BitsPerSymbol);
        private readonly List<float> _channel = [];
        private readonly List<float> _chips = [];
        private readonly List<byte> _message = [];
        private readonly Queue<Stanag4285Message> _done = new();
        private uint _window;
        private int _windowBits;
        private bool _inMessage;

        public Stanag4285Mode Mode { get; } = mode;

        /// <summary>Last judged disagreement (1 until judged).</summary>
        public double Rate { get; private set; } = 1;

        /// <summary>A start-of-message pattern was decoded.</summary>
        public bool SawStart { get; private set; }

        /// <summary>Windows running that fitted with data-like bits (between a fifth and four fifths ones).</summary>
        public int GoodWindows { get; private set; }

        private int _ones;
        private int _decided;

        public void Add(Stanag4285Frame frame)
        {
            var n = Mode.BitsPerSymbol;
            Span<float> llr = stackalloc float[3];
            for (var i = 0; i < frame.Symbols.Length; i++)
            {
                PskSoft.Llr(frame.Symbols[i], frame.Variance[i], n, _demap, llr);
                for (var k = 0; k < n; k++)
                {
                    _channel.Add(llr[k]);
                }
            }

            var cycle = _deinterleaver.CycleInput;
            var used = 0;
            for (; used + cycle <= _channel.Count; used += cycle)
            {
                _chips.AddRange(_deinterleaver.Cycle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_channel).Slice(used, cycle)));
            }

            _channel.RemoveRange(0, used);

            // Each code pair is sent Repetition times running: add them up.
            var group = 2 * Mode.Repetition;
            var taken = 0;
            for (; taken + group <= _chips.Count; taken += group)
            {
                float a = 0, b = 0;
                for (var r = 0; r < Mode.Repetition; r++)
                {
                    a += _chips[taken + (2 * r)];
                    b += _chips[taken + (2 * r) + 1];
                }

                var bit = _viterbi.Push(a, b);
                if (bit >= 0)
                {
                    Bit((byte)bit);
                }
            }

            _chips.RemoveRange(0, taken);

            if (_viterbi.Compared >= Window)
            {
                Rate = (double)_viterbi.Disagreed / _viterbi.Compared;
                var ones = _decided > 0 ? (double)_ones / _decided : 0;
                GoodWindows = Rate >= MidMessageLockRate ? 0 : ones is > 0.2 and < 0.8 ? GoodWindows + 1 : GoodWindows;
                _viterbi.ResetCounts();
                (_ones, _decided) = (0, 0);
            }
        }

        public IEnumerable<Stanag4285Message> TakeMessages()
        {
            while (_done.Count > 0)
            {
                yield return _done.Dequeue();
            }
        }

        public Stanag4285Message? Pending() =>
            _inMessage && _message.Count > 0 ? new Stanag4285Message(Mode, false, [.. _message]) : null;

        private void Bit(byte bit)
        {
            _ones += bit;
            _decided++;
            _window = (_window << 1) | bit;
            _windowBits++;
            if (!_inMessage)
            {
                if (_windowBits >= 32 && Matches(Stanag4285.StartOfMessage))
                {
                    SawStart = true;
                    _inMessage = true;
                    _message.Clear();
                    _windowBits = 0;
                }

                return;
            }

            _message.Add(bit);
            if (_windowBits >= 32 && Matches(Stanag4285.EndOfMessage))
            {
                _message.RemoveRange(_message.Count - 32, 32);
                _done.Enqueue(new Stanag4285Message(Mode, true, [.. _message]));
                _message.Clear();
                _inMessage = false;
                _windowBits = 0;
            }
            else if (_message.Count >= MaxMessageBits)
            {
                _done.Enqueue(new Stanag4285Message(Mode, false, [.. _message]));
                _message.Clear();
            }
        }

        /// <summary>The last 32 bits are the pattern, give or take 3 errors.</summary>
        private bool Matches(uint pattern) => System.Numerics.BitOperations.PopCount(_window ^ pattern) <= 3;
    }
}
