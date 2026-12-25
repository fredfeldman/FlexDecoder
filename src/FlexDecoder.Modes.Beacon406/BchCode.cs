namespace FlexDecoder.Modes.Beacon406;

/// <summary>
/// The two shortened BCH codes of C/S T.001 Annex B, at most 128 bits long. A codeword is held as
/// an integer with its first bit sent as the most significant. Errors are found from the
/// remainder: every error pattern the code can correct has a remainder of its own.
/// </summary>
public sealed class BchCode
{
    /// <summary>First protected field, bits 25 to 106: 61 data bits, corrects 3 errors.</summary>
    public static BchCode First { get; } = new(82, 61, 0b1001101101100111100011, 3);

    /// <summary>Second protected field of a long message, bits 107 to 144: 26 data bits, corrects 2 errors.</summary>
    public static BchCode Second { get; } = new(38, 26, 0b1010100111001, 2);

    private readonly uint _generator;
    private readonly uint[] _remainders;
    private readonly Dictionary<uint, int> _positions = [];

    private BchCode(int length, int dataBits, uint generator, int corrects)
    {
        Length = length;
        DataBits = dataBits;
        Corrects = corrects;
        _generator = generator;
        _remainders = new uint[length];
        for (var i = 0; i < length; i++)
        {
            _remainders[i] = Remainder(UInt128.One << i);
            _positions[_remainders[i]] = i;
        }
    }

    public int Length { get; }

    public int DataBits { get; }

    /// <summary>Bit errors it can correct.</summary>
    public int Corrects { get; }

    private int ParityBits => Length - DataBits;

    /// <summary>The codeword for <paramref name="data"/>: the data, then the remainder.</summary>
    public UInt128 Encode(UInt128 data) => (data << ParityBits) | Remainder(data << ParityBits);

    /// <summary>The nearest codeword and how many bits it differs in, or null when none is near enough.</summary>
    public (UInt128 Codeword, int Errors)? Correct(UInt128 received)
    {
        var s = Remainder(received);
        if (s == 0)
        {
            return (received, 0);
        }

        if (_positions.TryGetValue(s, out var a))
        {
            return (received ^ (UInt128.One << a), 1);
        }

        for (var i = 0; i < Length; i++)
        {
            var one = s ^ _remainders[i];
            if (_positions.TryGetValue(one, out a))
            {
                return (received ^ (UInt128.One << a) ^ (UInt128.One << i), 2);
            }
        }

        for (var i = 0; Corrects >= 3 && i < Length; i++)
        {
            for (var j = i + 1; j < Length; j++)
            {
                if (_positions.TryGetValue(s ^ _remainders[i] ^ _remainders[j], out a))
                {
                    return (received ^ (UInt128.One << a) ^ (UInt128.One << i) ^ (UInt128.One << j), 3);
                }
            }
        }

        return null;
    }

    private uint Remainder(UInt128 word)
    {
        for (var i = Length - 1; i >= ParityBits; i--)
        {
            if (((word >> i) & 1) != 0)
            {
                word ^= (UInt128)_generator << (i - ParityBits);
            }
        }

        return (uint)word;
    }
}
