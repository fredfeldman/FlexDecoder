using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Fsk.Dsc;

/// <summary>
/// How a 10-bit DSC symbol is read from the air. ITU-R M.493: 7 information bits, then a 3-bit
/// count of the information bits that are 0 (Y). The receiver tries every combination and keeps
/// the one whose phasing sequence appears, so a wrong assumption here costs nothing.
/// </summary>
/// <param name="Polarity">+1: the higher tone is B (1); −1: the lower.</param>
/// <param name="InfoLsbFirst">Information bits sent least significant first.</param>
/// <param name="CheckMsbFirst">Check count sent most significant first.</param>
public sealed record DscBitOrder(int Polarity, bool InfoLsbFirst, bool CheckMsbFirst)
{
    /// <summary>What M.493 is understood to specify; tried first.</summary>
    public static DscBitOrder Standard { get; } = new(1, true, true);

    public static IReadOnlyList<DscBitOrder> All { get; } =
    [
        .. new[] { 1, -1 }.SelectMany(p => new[] { true, false }.SelectMany(i => new[] { true, false }.Select(c => new DscBitOrder(p, i, c)))),
    ];

    /// <summary>The symbol 0–127 in ten soft bits (oldest first), or −1 if its check fails.</summary>
    public int Decode(ReadOnlySpan<float> soft)
    {
        var info = 0;
        var zeros = 0;
        for (var k = 0; k < 7; k++)
        {
            var one = Polarity * soft[k] > 0;
            if (one)
            {
                info |= 1 << (InfoLsbFirst ? k : 6 - k);
            }
            else
            {
                zeros++;
            }
        }

        var check = 0;
        for (var k = 0; k < 3; k++)
        {
            if (Polarity * soft[7 + k] > 0)
            {
                check |= 1 << (CheckMsbFirst ? 2 - k : k);
            }
        }

        return check == zeros ? info : -1;
    }

    /// <summary>The ten bits of <paramref name="symbol"/> in transmission order, true = 1 (B).</summary>
    public IEnumerable<bool> Encode(int symbol)
    {
        var zeros = 7 - System.Numerics.BitOperations.PopCount((uint)symbol);
        for (var k = 0; k < 7; k++)
        {
            yield return Polarity > 0 == (((symbol >> (InfoLsbFirst ? k : 6 - k)) & 1) == 1);
        }

        for (var k = 0; k < 3; k++)
        {
            yield return Polarity > 0 == (((zeros >> (CheckMsbFirst ? 2 - k : k)) & 1) == 1);
        }
    }
}

/// <summary>A received DSC sequence: the message symbols after phasing, DX and RX combined.</summary>
/// <param name="Symbols">Format specifier(s) through EOS, then the ECC; −1 where both copies were lost.</param>
/// <param name="Errors">Symbols where neither copy checked out, or the two disagreed.</param>
/// <param name="EccOk">The error check character matches the message.</param>
/// <param name="Sample">Input sample where phasing was recognised.</param>
/// <param name="Corrected">Symbols that were lost in both copies and recovered from the ECC.</param>
public sealed record DscFrame(IReadOnlyList<int> Symbols, int Errors, bool EccOk, DscBitOrder Order, long Sample, int Corrected = 0);

/// <summary>
/// HF/MF DSC from FSK symbols: watches for the phasing sequence (DX 125, RX 111 counting down to
/// 104), which also fixes the symbol framing and the DX/RX alignment, then reads the message,
/// taking each symbol from its DX copy or, failing that, its RX copy five slots later.
/// </summary>
public sealed class DscReceiver
{
    public const int Dx = 125;
    public const int RxFirst = 111;
    public const int RxLast = 104;
    public const int EosAcknowledgeRequest = 117;
    public const int EosAcknowledgeGiven = 122;
    public const int EosOther = 127;

    private const int Bits = 10;
    private const int RepeatDelay = 5;
    private const int MaxSymbols = 64;

    /// <summary>Slot of the first format specifier, after six pairs of DX 125 and RX 111 to 106.</summary>
    private const int FormatSlot = 12;

    /// <summary>Slots up to the last RX phasing symbol, 104.</summary>
    private const int PhasingSlots = 16;

    /// <summary>Phasing symbols that must be in place, and how many of them RX. Random bits pass about once in 5·10¹⁰.</summary>
    private const int MinPhasing = 5;
    private const int MinPhasingRx = 2;

    private static readonly int[] Formats = [102, 112, 114, 116, 120, 121, 123];

    private readonly List<float> _bits = [];
    private readonly List<long> _samples = [];
    private long _base;

    private DscBitOrder? _order;
    private long _firstDxEnd;   // bit index where the first message DX symbol ends
    private long _startSample;
    private readonly List<int> _message = [];
    private int _errors;
    private int _eosAt = -1;
    private readonly List<int> _guessed = [];
    private DscBitOrder? _codebookOrder;
    private readonly bool[][] _codebook = new bool[128][];

    /// <summary>Reading a message now.</summary>
    public bool InMessage => _order is not null;

    /// <summary>Phasing sequences recognised.</summary>
    public long Found { get; private set; }

    public void Add(IReadOnlyList<FskSymbol> symbols, List<DscFrame> output)
    {
        foreach (var symbol in symbols)
        {
            _bits.Add(symbol.Soft);
            _samples.Add(symbol.Sample);
            var n = _base + _bits.Count - 1;
            if (_order is null)
            {
                Search(n);
            }
            else
            {
                Collect(n, output);
            }

            if (_bits.Count > 4000)
            {
                const int drop = 2000;
                _bits.RemoveRange(0, drop);
                _samples.RemoveRange(0, drop);
                _base += drop;
            }
        }
    }

    /// <summary>Input ended: a message in progress is given up.</summary>
    public void Reset()
    {
        _order = null;
        _message.Clear();
        _bits.Clear();
        _samples.Clear();
        _base = 0;
    }

    /// <summary>
    /// The most likely symbol from both copies' soft bits together: used when neither copy passes
    /// its own check, or the two disagree. The ECC decides later whether the guess was right.
    /// </summary>
    private int MostLikely(long dxEnd, long rxEnd)
    {
        if (_codebookOrder != _order)
        {
            _codebookOrder = _order;
            for (var v = 0; v < 128; v++)
            {
                _codebook[v] = [.. _order!.Encode(v)];
            }
        }

        var best = -1;
        var bestScore = double.NegativeInfinity;
        for (var v = 0; v < 128; v++)
        {
            var score = 0.0;
            for (var k = 0; k < Bits; k++)
            {
                var sum = BitAt(dxEnd - Bits + 1 + k) + BitAt(rxEnd - Bits + 1 + k);
                score += _codebook[v][k] ? sum : -sum;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = v;
            }
        }

        return best;
    }

    private float BitAt(long index) => index < _base ? 0 : _bits[(int)(index - _base)];

    private int SymbolEndingAt(long lastBit, DscBitOrder order)
    {
        var first = lastBit - Bits + 1;
        if (first < _base)
        {
            return -1;
        }

        Span<float> soft = stackalloc float[Bits];
        for (var k = 0; k < Bits; k++)
        {
            soft[k] = _bits[(int)(first + k - _base)];
        }

        return order.Decode(soft);
    }

    /// <summary>
    /// The phasing symbol sent in <paramref name="slot"/>, counted from the first DX 125: DX 125 in
    /// even slots, RX 111 counting down to 104 in odd ones. The last two RX fall between the copies
    /// of the format specifier (−1: not a phasing symbol).
    /// </summary>
    private static int PhasingAt(int slot) =>
        slot % 2 == 1 ? RxFirst - (slot / 2) : slot < FormatSlot ? Dx : -1;

    /// <summary>
    /// Looks for the phasing sequence with its latest symbol ending at <paramref name="n"/>. Damaged
    /// symbols may lie anywhere in it: enough of the others in their right places will do. DX 125
    /// is the same in every slot, so some must be RX, which tell the slots apart.
    /// </summary>
    private void Search(long n)
    {
        foreach (var order in DscBitOrder.All)
        {
            var latest = SymbolEndingAt(n, order);
            if (latest is not Dx and not (>= RxLast and <= RxFirst))
            {
                continue;
            }

            for (var slot = MinPhasing - 1; slot < PhasingSlots; slot++)
            {
                if (PhasingAt(slot) != latest || !IsPhasing(n, slot, order))
                {
                    continue;
                }

                _order = order;
                _firstDxEnd = n + ((FormatSlot - slot) * Bits);

                // The same instant of the call whichever symbol completed the match, unless the input
                // began after it.
                _startSample = _samples[(int)Math.Max(0, n - ((slot - MinPhasing + 1) * Bits) - _base)];
                _message.Clear();
                _errors = 0;
                _eosAt = -1;
                _guessed.Clear();
                Found++;
                return;
            }
        }
    }

    /// <summary>Enough phasing symbols are in place if the one ending at <paramref name="n"/> is in <paramref name="slot"/>.</summary>
    private bool IsPhasing(long n, int slot, DscBitOrder order)
    {
        var matches = 0;
        var rx = 0;
        for (var s = slot; s >= 0; s--)
        {
            var expected = PhasingAt(s);
            if (expected >= 0 && SymbolEndingAt(n - ((slot - s) * Bits), order) == expected)
            {
                matches++;
                rx += s % 2;
            }
        }

        return matches >= MinPhasing && rx >= MinPhasingRx;
    }

    private void Collect(long n, List<DscFrame> output)
    {
        var j = _message.Count;
        var rxEnd = _firstDxEnd + (((2 * j) + RepeatDelay) * Bits);
        if (n < rxEnd)
        {
            return;
        }

        var dx = SymbolEndingAt(_firstDxEnd + (2 * j * Bits), _order!);
        var rx = SymbolEndingAt(rxEnd, _order!);
        int value;
        if (dx >= 0 && (rx < 0 || rx == dx))
        {
            value = dx;
        }
        else if (rx >= 0 && dx < 0)
        {
            value = rx;
        }
        else
        {
            // Never guess the format specifier or the end of sequence: they frame the message.
            var guess = MostLikely(_firstDxEnd + (2 * j * Bits), rxEnd);
            value = j < 2 || guess is EosAcknowledgeRequest or EosAcknowledgeGiven or EosOther ? (dx >= 0 ? dx : -1) : guess;
            if (value >= 0 && value == guess)
            {
                _guessed.Add(j);
            }

            _errors++;
        }

        _message.Add(value);

        // The message must start with a format specifier, sent twice.
        if (j < 2 && value >= 0 && !Formats.Contains(value))
        {
            _order = null;
            return;
        }

        if (_eosAt < 0 && j >= 2 && value is EosAcknowledgeRequest or EosAcknowledgeGiven or EosOther)
        {
            _eosAt = j;
        }
        else if (_eosAt >= 0 && j == _eosAt + 1)
        {
            output.Add(Finish());
            return;
        }

        if (_message.Count >= MaxSymbols)
        {
            _order = null;
        }
    }

    private DscFrame Finish()
    {
        // ECC: the information bits of every symbol from the format specifier (once) to the EOS, XORed.
        var formatOnce = _message.Count > 1 && _message[1] == _message[0] ? 1 : 0;
        int Check() => _message.Skip(formatOnce).Take(_eosAt + 1 - formatOnce).Aggregate(0, (a, v) => a ^ Math.Max(0, v));
        bool Ok() => _message[_eosAt + 1] >= 0 && _message[_eosAt + 1] == Check() && !_message.Contains(-1);

        // One doubtful symbol (lost, or a guess) can be recovered from the ECC; with more, the
        // guesses must already agree with it.
        var corrected = 0;
        var doubtful = Enumerable.Range(formatOnce, _eosAt + 1 - formatOnce)
            .Where(i => _message[i] < 0 || _guessed.Contains(i)).ToList();
        if (!Ok() && doubtful.Count == 1 && _message[_eosAt + 1] >= 0 && !_guessed.Contains(_eosAt + 1))
        {
            var i = doubtful[0];
            _message[i] = 0;
            _message[i] = Check() ^ _message[_eosAt + 1];
            corrected = 1;
        }

        var frame = new DscFrame([.. _message], _errors, Ok(), _order!, _startSample, corrected);
        _order = null;
        _guessed.Clear();
        return frame;
    }

    /// <summary>The ECC for message symbols (format specifier once, through EOS).</summary>
    public static int Ecc(IEnumerable<int> formatThroughEos) => formatThroughEos.Aggregate(0, (a, s) => a ^ s);
}

/// <summary>DSC symbols to bits as transmitted, for tests: dot pattern, phasing, DX/RX interleave.</summary>
public static class DscEncoder
{
    /// <param name="message">Format specifier through EOS, with the format specifier once.</param>
    public static bool[] Encode(IReadOnlyList<int> message, DscBitOrder? order = null, int dotBits = 200)
    {
        order ??= DscBitOrder.Standard;

        // Format specifier twice, the message, ECC, then the EOS twice more (DX only in practice).
        var ecc = DscReceiver.Ecc(message);
        var dxSymbols = new List<int> { message[0] };
        dxSymbols.AddRange(message);
        dxSymbols.Add(ecc);
        dxSymbols.Add(message[^1]);
        dxSymbols.Add(message[^1]);

        var slots = new List<int>();
        for (var i = 0; i < 6; i++)
        {
            slots.Add(DscReceiver.Dx);
            slots.Add(DscReceiver.RxFirst - i);  // 111 … 106
        }

        // From here DX slot j carries message j and RX slot j carries 105, 104, then message j - 2.
        for (var j = 0; j < dxSymbols.Count; j++)
        {
            slots.Add(dxSymbols[j]);
            slots.Add(j switch { 0 => 105, 1 => 104, _ => dxSymbols[j - 2] });
        }

        var bits = new List<bool>();
        for (var i = 0; i < dotBits; i++)
        {
            bits.Add(i % 2 == 0);
        }

        foreach (var s in slots)
        {
            bits.AddRange(order.Encode(s));
        }

        return [.. bits];
    }
}
