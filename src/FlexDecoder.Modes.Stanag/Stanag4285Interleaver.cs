namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// STANAG 4285's convolutional interleaver: 32 rows, row r delaying by r·k cycles of 32 bits. In
/// each cycle input bit j goes to row 9j mod 32 and the rows are read out 0…31, leaving out every
/// fourth row (3, 7, …) at 2400 bit/s (puncturing ½ to ⅔). Shift registers start at zero.
/// </summary>
internal sealed class Stanag4285Interleaver
{
    public const int Rows = 32;

    private readonly Queue<byte>[] _rows = new Queue<byte>[Rows];
    private readonly bool _punctured;

    public Stanag4285Interleaver(Stanag4285Mode mode)
    {
        _punctured = mode.Punctured;
        for (var r = 0; r < Rows; r++)
        {
            _rows[r] = new Queue<byte>(Enumerable.Repeat((byte)0, r * mode.InterleaverIncrement));
        }
    }

    /// <summary>Row that input bit <paramref name="j"/> of a cycle goes into.</summary>
    public static int RowOf(int j) => 9 * j % Rows;

    /// <summary>Input position of a cycle that row <paramref name="r"/> carries (9 · 25 ≡ 1 mod 32).</summary>
    public static int InputOf(int r) => 25 * r % Rows;

    /// <summary>Whether row <paramref name="r"/>'s output is sent.</summary>
    public static bool Sent(int r, bool punctured) => !punctured || r % 4 != 3;

    /// <summary>One cycle: 32 bits in, 32 (24 if punctured) out.</summary>
    public IEnumerable<byte> Cycle(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(Rows);
        for (var r = 0; r < Rows; r++)
        {
            var q = _rows[r];
            q.Enqueue(input[InputOf(r)]);
            var bit = q.Dequeue();
            if (Sent(r, _punctured))
            {
                output.Add(bit);
            }
        }

        return output;
    }
}

/// <summary>The receiver's side of <see cref="Stanag4285Interleaver"/>: row r delays by (31 − r)·k cycles; punctured chips come out as erasures (0).</summary>
internal sealed class Stanag4285Deinterleaver
{
    private readonly Queue<float>[] _rows = new Queue<float>[Stanag4285Interleaver.Rows];
    private readonly bool _punctured;

    public Stanag4285Deinterleaver(Stanag4285Mode mode)
    {
        _punctured = mode.Punctured;
        var k = mode.InterleaverIncrement;
        for (var r = 0; r < _rows.Length; r++)
        {
            _rows[r] = new Queue<float>(Enumerable.Repeat(0f, (Stanag4285Interleaver.Rows - 1 - r) * k));
        }

        CycleInput = _punctured ? 24 : 32;
    }

    /// <summary>Soft chips received per cycle.</summary>
    public int CycleInput { get; }

    /// <summary>One cycle: <see cref="CycleInput"/> soft chips in (in row order), 32 out in the encoder's order.</summary>
    public float[] Cycle(ReadOnlySpan<float> received)
    {
        var output = new float[Stanag4285Interleaver.Rows];
        var n = 0;
        for (var r = 0; r < _rows.Length; r++)
        {
            var q = _rows[r];
            q.Enqueue(Stanag4285Interleaver.Sent(r, _punctured) ? received[n++] : 0f);
            output[Stanag4285Interleaver.InputOf(r)] = q.Dequeue();
        }

        return output;
    }
}
