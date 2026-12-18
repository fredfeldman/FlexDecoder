namespace FlexDecoder.Modes.Wspr;

/// <summary>A standard (type 1) WSPR message: callsign, four-character locator and power in dBm.</summary>
public sealed record WsprMessage(string Callsign, string Locator, int PowerDbm)
{
    public override string ToString() => $"{Callsign} {Locator} {PowerDbm}";
}

/// <summary>
/// WSPR source coding, convolutional code, interleaving and sync, after Andy Talbot G4JNT,
/// "The WSPR Coding Process" (non-normative specification, June 2009): 28 bits of callsign and
/// 22 of locator and power, a K = 32 rate-½ code (taps 0xF2D05351, 0xE4613C47) over the 50 bits
/// and 31 zeros, a bit-reversal interleaver, and channel symbol = sync bit + 2 × data bit.
/// </summary>
public static class WsprCodec
{
    public const int MessageBits = 50;
    public const int TailBits = 31;
    public const int InputBits = MessageBits + TailBits;
    public const int Symbols = 162;

    public const uint Poly0 = 0xF2D05351;
    public const uint Poly1 = 0xE4613C47;

    /// <summary>Tone spacing and keying rate: 12000 / 8192 Hz.</summary>
    public const double ToneSpacingHz = 12000.0 / 8192;

    public const double SymbolSeconds = 8192.0 / 12000;

    /// <summary>The 162-bit synchronisation vector, from the specification's table.</summary>
    public static readonly byte[] Sync =
    [
        .. "110000001000111000100101111000000010010100000010110011010001101000011010101010010010110001101010001000001001001110110011010001110000010100110000000110101100011000"
            .Select(c => (byte)(c - '0')),
    ];

    /// <summary>Interleaver: source bit P goes to channel position <c>Interleave[P]</c>.</summary>
    public static readonly int[] Interleave = BuildInterleave();

    /// <summary>The 162 channel symbols (0–3) for a message, or null if it cannot be coded.</summary>
    public static int[]? Tones(WsprMessage message)
    {
        if (Pack(message) is not { } bits)
        {
            return null;
        }

        var code = Encode(bits);
        var tones = new int[Symbols];
        for (var p = 0; p < Symbols; p++)
        {
            var j = Interleave[p];
            tones[j] = Sync[j] + (2 * code[p]);
        }

        return tones;
    }

    /// <summary>The 50 message bits, most significant first: callsign N (28) then M (22).</summary>
    public static byte[]? Pack(WsprMessage message)
    {
        if (PackCallsign(message.Callsign) is not { } n || PackLocator(message.Locator) is not { } m1
            || message.PowerDbm is < 0 or > 60)
        {
            return null;
        }

        var m = (m1 * 128) + message.PowerDbm + 64;
        var bits = new byte[MessageBits];
        for (var i = 0; i < 28; i++)
        {
            bits[i] = (byte)((n >> (27 - i)) & 1);
        }

        for (var i = 0; i < 22; i++)
        {
            bits[28 + i] = (byte)((m >> (21 - i)) & 1);
        }

        return bits;
    }

    /// <summary>
    /// The message in 50 bits, or null when they are not a standard message: a callsign of the
    /// standard shape, a locator AA00–RR99 and a power of 0–60 dBm ending in 0, 3 or 7 (the
    /// values WSPR sends; others mark the compound-callsign messages, not decoded here).
    /// </summary>
    public static WsprMessage? Unpack(ReadOnlySpan<byte> bits)
    {
        long n = 0;
        for (var i = 0; i < 28; i++)
        {
            n = (n << 1) | bits[i];
        }

        long m = 0;
        for (var i = 0; i < 22; i++)
        {
            m = (m << 1) | bits[28 + i];
        }

        if (UnpackCallsign(n) is not { } call)
        {
            return null;
        }

        var power = (int)(m % 128) - 64;
        var m1 = m / 128;
        if (power is < 0 or > 60 || (power % 10) is not (0 or 3 or 7) || m1 > (179 * 180) + 179)
        {
            return null;
        }

        var q = (int)(m1 / 180);
        var r = (int)(m1 % 180);
        int l1 = (179 - q) / 10, l3 = (179 - q) % 10, l2 = r / 10, l4 = r % 10;
        if (l1 > 17 || l2 > 17)
        {
            return null;
        }

        var locator = string.Concat((char)('A' + l1), (char)('A' + l2), (char)('0' + l3), (char)('0' + l4));
        return new WsprMessage(call, locator, power);
    }

    /// <summary>The 162 code bits for 50 message bits (31 zeros appended), in source order.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> messageBits)
    {
        var code = new byte[Symbols];
        uint reg = 0;
        for (var i = 0; i < InputBits; i++)
        {
            reg = (reg << 1) | (i < MessageBits ? messageBits[i] : 0u);
            code[2 * i] = Parity(reg & Poly0);
            code[(2 * i) + 1] = Parity(reg & Poly1);
        }

        return code;
    }

    internal static byte Parity(uint x) => (byte)(System.Numerics.BitOperations.PopCount(x) & 1);

    /// <summary>The callsign as the integer N, or null if it does not fit the standard shape.</summary>
    internal static long? PackCallsign(string callsign)
    {
        var c = callsign.Trim().ToUpperInvariant();
        if (c.Length is < 3 or > 6)
        {
            return null;
        }

        // The third character must be a digit: "G4JNT" becomes " G4JNT".
        if (!char.IsAsciiDigit(c[2]) && char.IsAsciiDigit(c[1]))
        {
            c = " " + c;
        }

        c = c.PadRight(6);
        if (c.Length != 6 || !char.IsAsciiDigit(c[2]))
        {
            return null;
        }

        var v = c.Select(Value).ToArray();
        if (v.Any(x => x < 0) || v[1] == 36 || v[3] < 10 || v[4] < 10 || v[5] < 10)
        {
            return null;
        }

        long n = v[0];
        n = (n * 36) + v[1];
        n = (n * 10) + v[2];
        n = (27 * n) + v[3] - 10;
        n = (27 * n) + v[4] - 10;
        n = (27 * n) + v[5] - 10;
        return n;
    }

    internal static string? UnpackCallsign(long n)
    {
        if (n >= 37L * 36 * 10 * 27 * 27 * 27)
        {
            return null;
        }

        var c = new char[6];
        for (var i = 5; i >= 3; i--)
        {
            c[i] = Character((int)(n % 27) + 10);
            n /= 27;
        }

        c[2] = Character((int)(n % 10));
        n /= 10;
        c[1] = Character((int)(n % 36));
        n /= 36;
        c[0] = Character((int)n);

        // Spaces only lead the callsign or pad its end, and it needs a letter.
        var s = new string(c);
        var trimmed = s.Trim();
        if (trimmed.Contains(' ') || (s[0] == ' ' && !char.IsAsciiDigit(s[2])) || !trimmed.Any(char.IsAsciiLetter))
        {
            return null;
        }

        return trimmed;
    }

    internal static int? PackLocator(string locator)
    {
        var l = locator.Trim().ToUpperInvariant();
        if (l.Length != 4 || l[0] is < 'A' or > 'R' || l[1] is < 'A' or > 'R' || !char.IsAsciiDigit(l[2]) || !char.IsAsciiDigit(l[3]))
        {
            return null;
        }

        return ((179 - (10 * (l[0] - 'A')) - (l[2] - '0')) * 180) + (10 * (l[1] - 'A')) + (l[3] - '0');
    }

    private static int Value(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'Z' => c - 'A' + 10,
        ' ' => 36,
        _ => -1,
    };

    private static char Character(int v) => v switch
    {
        < 10 => (char)('0' + v),
        < 36 => (char)('A' + v - 10),
        _ => ' ',
    };

    private static int[] BuildInterleave()
    {
        var map = new int[Symbols];
        var p = 0;
        for (var i = 0; i < 256 && p < Symbols; i++)
        {
            var j = 0;
            for (var b = 0; b < 8; b++)
            {
                j |= ((i >> b) & 1) << (7 - b);
            }

            if (j < Symbols)
            {
                map[p++] = j;
            }
        }

        return map;
    }
}
