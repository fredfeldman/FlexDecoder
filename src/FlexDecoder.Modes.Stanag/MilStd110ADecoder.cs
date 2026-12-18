namespace FlexDecoder.Modes.Stanag;

/// <summary>A MIL-STD-188-110A message: the data bits before the EOM (or up to where the signal was lost).</summary>
internal sealed record MilStd110AMessage(MilStd110AMode Mode, bool Complete, IReadOnlyList<byte> Bits);

/// <summary>
/// Turns a transmission's soft channel bits into its message: deinterleave each block, add up
/// repeated pairs, Viterbi, and stop at the EOM. The short setting's D1/D2 also stand for the
/// zero (bypassed) interleaver, so both are decoded and the one that reaches its EOM (or whose
/// decisions fit best) is taken.
/// </summary>
internal sealed class MilStd110ADecoder
{
    private const int MaxMessageBits = 1 << 21;

    private readonly List<Candidate> _candidates;
    private bool _done;

    public MilStd110ADecoder(MilStd110AMode announced)
    {
        _candidates = announced.Interleave == MilStd110AInterleave.Short && announced.Coded
            ? [new(announced), new(announced with { Interleave = MilStd110AInterleave.Zero })]
            : [new(announced)];
    }

    /// <summary>The message ended with its EOM.</summary>
    public bool Finished => _done;

    public event Action<MilStd110AMessage>? MessageDecoded;

    public void Add(ReadOnlySpan<float> soft)
    {
        if (_done)
        {
            return;
        }

        foreach (var c in _candidates)
        {
            c.Add(soft);
            if (c.Complete is { } message)
            {
                _done = true;
                MessageDecoded?.Invoke(message);
                return;
            }
        }
    }

    /// <summary>The signal ended before an EOM: what the best-fitting candidate has.</summary>
    public void End()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        foreach (var c in _candidates)
        {
            c.Drain();
        }

        var best = _candidates.MinBy(c => c.ErrorRate);
        if (best is { Bits.Count: > 0 })
        {
            MessageDecoded?.Invoke(new MilStd110AMessage(best.Mode, false, [.. best.Bits]));
        }
    }

    private sealed class Candidate(MilStd110AMode mode)
    {
        private readonly int[]? _order = mode.Interleaved ? MilStd110AInterleaver.FetchOrder(mode) : null;
        private readonly List<float> _soft = [];
        private readonly StreamingViterbi _viterbi = new();
        private long _compared;
        private long _disagreed;
        private uint _window;
        private int _windowBits;

        public MilStd110AMode Mode { get; } = mode;

        public List<byte> Bits { get; } = [];

        public MilStd110AMessage? Complete { get; private set; }

        /// <summary>Share of chips the re-encoded decisions disagree with (1 when nothing compared).</summary>
        public double ErrorRate => _compared == 0 ? 1 : (double)(_disagreed + _viterbi.Disagreed) / (_compared + _viterbi.Compared);

        public void Add(ReadOnlySpan<float> soft)
        {
            foreach (var s in soft)
            {
                _soft.Add(s);
            }

            var block = Mode.BlockBits;
            var used = 0;
            for (; used + block <= _soft.Count && Complete is null; used += block)
            {
                Decode(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_soft).Slice(used, block));
            }

            _soft.RemoveRange(0, used);
        }

        /// <summary>Decodes what is left of a block (no interleaver only: an interleaved block is useless unfinished).</summary>
        public void Drain()
        {
            if (_order is null && _soft.Count > 0)
            {
                Decode([.. _soft]);
                _soft.Clear();
            }
        }

        private void Decode(ReadOnlySpan<float> received)
        {
            var chips = received.ToArray();
            if (_order is not null)
            {
                // Received position j holds the bit loaded at _order[j].
                chips = new float[received.Length];
                for (var j = 0; j < received.Length; j++)
                {
                    chips[_order[j]] = received[j];
                }
            }

            if (!Mode.Coded)
            {
                foreach (var c in chips)
                {
                    Bit((byte)(c < 0 ? 1 : 0));
                }

                return;
            }

            var group = 2 * Mode.Repetition;
            for (var i = 0; i + group <= chips.Length && Complete is null; i += group)
            {
                float a = 0, b = 0;
                for (var r = 0; r < Mode.Repetition; r++)
                {
                    a += chips[i + (2 * r)];
                    b += chips[i + (2 * r) + 1];
                }

                var bit = _viterbi.Push(a, b);
                if (bit >= 0)
                {
                    Bit((byte)bit);
                }
            }

            _compared += _viterbi.Compared;
            _disagreed += _viterbi.Disagreed;
            _viterbi.ResetCounts();
        }

        private void Bit(byte bit)
        {
            Bits.Add(bit);
            _window = (_window << 1) | bit;
            _windowBits++;
            if (_windowBits >= 32 && System.Numerics.BitOperations.PopCount(_window ^ MilStd110A.EndOfMessage) <= 3)
            {
                Complete = new MilStd110AMessage(Mode, true, Bits[..^32]);
            }
            else if (Bits.Count >= MaxMessageBits)
            {
                Complete = new MilStd110AMessage(Mode, false, [.. Bits]);
            }
        }
    }
}
