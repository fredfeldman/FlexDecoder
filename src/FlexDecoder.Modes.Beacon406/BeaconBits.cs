using System.Text;

namespace FlexDecoder.Modes.Beacon406;

/// <summary>
/// The 112 or 144 bits of one first-generation beacon message, numbered from 1 as C/S T.001 does:
/// 1–15 bit synchronisation, 16–24 frame synchronisation, 25–85 first protected data, 86–106 its
/// BCH code, then 6 unprotected bits (short) or 26 protected bits and their BCH code (long).
/// </summary>
public sealed class BeaconBits
{
    public const int ShortLength = 112;
    public const int LongLength = 144;
    public const int SyncLength = 24;

    /// <summary>The modified-Baudot code (C/S T.001 table A3), indexed by its six bits.</summary>
    private static readonly char[] Baudot = BuildBaudot();

    private readonly bool[] _bits;

    public BeaconBits(ReadOnlySpan<bool> bits)
    {
        if (bits.Length is not (ShortLength or LongLength))
        {
            throw new ArgumentException("A beacon message has 112 or 144 bits.", nameof(bits));
        }

        _bits = bits.ToArray();
    }

    private BeaconBits(int length) => _bits = new bool[length];

    public int Length => _bits.Length;

    public bool IsLong => _bits.Length == LongLength;

    /// <summary>Bit synchronisation and frame synchronisation, normal or self-test.</summary>
    public static bool[] Sync(bool selfTest) =>
        [.. ("111111111111111" + (selfTest ? "011010000" : "000101111")).Select(c => c == '1')];

    /// <summary>From the 22 or 30 hexadecimal digits beacon messages are usually quoted in: bit 25 to the end.</summary>
    public static BeaconBits FromHex(string hex, bool selfTest = false)
    {
        hex = hex.Replace(" ", "", StringComparison.Ordinal);
        if (hex.Length is not (22 or 30))
        {
            throw new ArgumentException("A beacon message has 22 or 30 hexadecimal digits.", nameof(hex));
        }

        var m = new BeaconBits(SyncLength + (4 * hex.Length));
        Sync(selfTest).CopyTo(m._bits, 0);
        for (var i = 0; i < hex.Length; i++)
        {
            m.Set(SyncLength + 1 + (4 * i), SyncLength + 4 + (4 * i), (ulong)Convert.ToInt32(hex[i].ToString(), 16));
        }

        return m;
    }

    /// <summary>An empty message with its synchronisation bits, to fill with <see cref="Set"/> and finish with <see cref="Seal"/>.</summary>
    public static BeaconBits Create(bool isLong, bool selfTest = false)
    {
        var m = new BeaconBits(isLong ? LongLength : ShortLength);
        Sync(selfTest).CopyTo(m._bits, 0);
        m._bits[24] = isLong;
        return m;
    }

    /// <summary>Bit <paramref name="n"/>, counted from 1.</summary>
    public bool this[int n] => _bits[n - 1];

    public bool[] ToArray() => [.. _bits];

    /// <summary>Bits <paramref name="from"/> to <paramref name="to"/>, the first the most significant.</summary>
    public ulong U(int from, int to)
    {
        ulong v = 0;
        for (var i = from; i <= to; i++)
        {
            v = (v << 1) | (this[i] ? 1UL : 0);
        }

        return v;
    }

    public BeaconBits Set(int from, int to, ulong value)
    {
        for (var i = to; i >= from; i--)
        {
            _bits[i - 1] = (value & 1) != 0;
            value >>= 1;
        }

        return this;
    }

    /// <summary>Text in modified Baudot, six bits a character.</summary>
    public BeaconBits SetText(int from, string text)
    {
        foreach (var c in text)
        {
            Set(from, from + 5, (ulong)Array.IndexOf(Baudot, c));
            from += 6;
        }

        return this;
    }

    /// <summary>Fills in the BCH codes.</summary>
    public BeaconBits Seal()
    {
        Field(BchCode.First, 25, BchCode.First.Encode(Wide(25, 85)));
        if (IsLong)
        {
            Field(BchCode.Second, 107, BchCode.Second.Encode(Wide(107, 132)));
        }

        return this;
    }

    /// <summary>Characters of six bits each from bit <paramref name="from"/>; codes not in the table read '?'.</summary>
    public string Text(int from, int characters)
    {
        var s = new StringBuilder();
        for (var i = 0; i < characters; i++, from += 6)
        {
            s.Append(Baudot[U(from, from + 5)]);
        }

        return s.ToString();
    }

    /// <summary>Letters of five bits each: the six-bit code without its first bit, which is 1 for every letter.</summary>
    public string ShortText(int from, int characters)
    {
        var s = new StringBuilder();
        for (var i = 0; i < characters; i++, from += 5)
        {
            s.Append(Baudot[32 + U(from, from + 4)]);
        }

        return s.ToString();
    }

    /// <summary>Bit 25 to the end, 22 or 30 digits.</summary>
    public string ToHex()
    {
        var s = new StringBuilder();
        for (var i = SyncLength + 1; i <= Length; i += 4)
        {
            s.Append(U(i, i + 3).ToString("X"));
        }

        return s.ToString();
    }

    private UInt128 Wide(int from, int to) => ((UInt128)U(from, to - 1) << 1) | (this[to] ? UInt128.One : UInt128.Zero);

    private void Field(BchCode code, int from, UInt128 word)
    {
        for (var i = 0; i < code.Length; i++)
        {
            _bits[from - 1 + i] = ((word >> (code.Length - 1 - i)) & 1) != 0;
        }
    }

    private static char[] BuildBaudot()
    {
        var t = new char[64];
        Array.Fill(t, '?');
        (string Characters, string Codes)[] rows =
        [
            ("ABCDEFGHIJKLM", "111000 110011 101110 110010 110000 110110 101011 100101 101100 111010 111110 101001 100111"),
            ("NOPQRSTUVWXYZ", "100110 100011 101101 111101 101010 110100 100001 111100 101111 111001 110111 110101 110001"),
            (" -/0123456789", "100100 011000 010111 001101 011101 011001 010000 001010 000001 010101 011100 001100 000011"),
        ];
        foreach (var (characters, codes) in rows)
        {
            var c = codes.Split(' ');
            for (var i = 0; i < characters.Length; i++)
            {
                t[Convert.ToInt32(c[i], 2)] = characters[i];
            }
        }

        return t;
    }
}
