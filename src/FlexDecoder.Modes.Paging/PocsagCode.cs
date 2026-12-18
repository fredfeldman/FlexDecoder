using System.Numerics;
using System.Text;

namespace FlexDecoder.Modes.Paging;

/// <summary>
/// POCSAG, ITU-R M.584-2 Annex 1 ("Radio-paging code No. 1"). A transmission is a preamble of at
/// least 576 reversals, then batches: a synchronization codeword and 8 frames of 2 codewords. A
/// pager listens only in the frame given by the 3 low bits of its 21-bit identity. Codewords are 32
/// bits, sent most significant bit first: a flag (0 address, 1 message), 20 information bits, 10
/// BCH(31,21) check bits and an even parity bit. An address codeword carries the 18 high bits of the
/// identity and two function bits (00 numeric, 11 alphanumeric); message codewords carry 20 bits.
/// A message ends at the next address or idle codeword.
/// </summary>
public static class Pocsag
{
    public const uint SyncWord = 0x7CD215D8;
    public const uint IdleWord = 0x7A89C197;
    public const int PreambleBits = 576;
    public const int WordsPerBatch = 16;

    /// <summary>The rates in use: 512 bit/s (the original), 1200 and 2400 ("Super-POCSAG").</summary>
    public static readonly int[] BitRates = [512, 1200, 2400];

    /// <summary>Wideband deviation, ±4.5 kHz (narrowband systems use ±2.5 kHz).</summary>
    public const double DeviationHz = 4500;

    /// <summary>x^10 + x^9 + x^8 + x^6 + x^5 + x^3 + 1.</summary>
    private const uint Generator = 0x769;

    /// <summary>Error patterns (bits 1–31 of a codeword) by syndrome, for one and two errors.</summary>
    private static readonly uint[] Patterns = BuildPatterns();

    /// <summary>The whole codeword for 21 information bits (flag first): BCH check bits and even parity added.</summary>
    public static uint Codeword(uint info21)
    {
        var cw = ((info21 & 0x1FFFFF) << 11) | (Remainder((info21 & 0x1FFFFF) << 10) << 1);
        return BitOperations.PopCount(cw) % 2 == 1 ? cw | 1 : cw;
    }

    public static uint AddressWord(int capcode, int function) =>
        Codeword(((uint)(capcode >> 3) & 0x3FFFF) << 2 | ((uint)function & 3));

    public static uint MessageWord(uint data20) => Codeword((1u << 20) | (data20 & 0xFFFFF));

    /// <summary>The 10-bit syndrome of bits 31–1 (zero for a codeword without errors).</summary>
    public static uint Syndrome(uint cw) => Remainder(cw >> 1);

    /// <summary>
    /// Corrects up to two bit errors with the BCH code, using the parity bit to refuse three. Returns
    /// false when the word cannot be put right.
    /// </summary>
    public static bool TryCorrect(uint received, out uint corrected, out int bits)
    {
        var syndrome = Syndrome(received);
        var parityOk = BitOperations.PopCount(received) % 2 == 0;
        if (syndrome == 0)
        {
            corrected = parityOk ? received : received ^ 1;
            bits = parityOk ? 0 : 1;
            return true;
        }

        var mask = Patterns[syndrome];
        corrected = received ^ mask;
        bits = BitOperations.PopCount(mask);
        if (mask == 0)
        {
            return false;
        }

        if (BitOperations.PopCount(corrected) % 2 == 0)
        {
            return true;
        }

        if (bits == 1)
        {
            // One error in the BCH part and one in the parity bit.
            corrected ^= 1;
            bits = 2;
            return true;
        }

        return false;
    }

    private static uint Remainder(uint value)
    {
        // value holds the polynomial in bits 30–0.
        for (var i = 30; i >= 10; i--)
        {
            if (((value >> i) & 1) != 0)
            {
                value ^= Generator << (i - 10);
            }
        }

        return value & 0x3FF;
    }

    private static uint[] BuildPatterns()
    {
        var table = new uint[1024];
        for (var a = 1; a < 32; a++)
        {
            var m = 1u << a;
            table[Syndrome(m)] = m;
            for (var b = a + 1; b < 32; b++)
            {
                var m2 = m | (1u << b);
                table[Syndrome(m2)] = m2;
            }
        }

        return table;
    }
}

/// <summary>The kind of message a page carries.</summary>
public enum PocsagFormat
{
    /// <summary>An address with no message: the pager only beeps.</summary>
    ToneOnly,

    /// <summary>4-bit BCD characters: digits, space, hyphen, brackets and U for urgent.</summary>
    Numeric,

    /// <summary>7-bit characters (International Alphabet No. 5).</summary>
    Alphanumeric,
}

/// <summary>Packing and unpacking message text into 20-bit message codeword payloads.</summary>
public static class PocsagText
{
    /// <summary>
    /// The numeric character set (M.584-2 table 3; 1010 is "spare", shown as '*'). The table's last
    /// two rows did not survive in the copy read; ')' and '(' follow the usual reading.
    /// </summary>
    public const string NumericCharacters = "0123456789*U -)(";

    /// <summary>Numeric text in 20-bit payloads; each character's bit 1 is sent first, the last word is filled with spaces.</summary>
    public static uint[] Numeric(string text)
    {
        var nibbles = new List<int>();
        foreach (var c in text)
        {
            var v = NumericCharacters.IndexOf(c);
            nibbles.Add(v < 0 ? 0xC : v);
        }

        while (nibbles.Count == 0 || nibbles.Count % 5 != 0)
        {
            nibbles.Add(0xC);
        }

        var bits = new List<bool>();
        foreach (var v in nibbles)
        {
            for (var i = 0; i < 4; i++)
            {
                bits.Add(((v >> i) & 1) != 0);
            }
        }

        return Pack(bits);
    }

    /// <summary>7-bit text in 20-bit payloads; each character's bit 1 first, characters may span words, the rest filled with NUL.</summary>
    public static uint[] Alphanumeric(string text)
    {
        var bits = new List<bool>();
        foreach (var c in text)
        {
            for (var i = 0; i < 7; i++)
            {
                bits.Add(((c >> i) & 1) != 0);
            }
        }

        while (bits.Count == 0 || bits.Count % 20 != 0)
        {
            bits.Add(false);
        }

        return Pack(bits);
    }

    private static uint[] Pack(List<bool> bits)
    {
        var words = new uint[bits.Count / 20];
        for (var k = 0; k < bits.Count; k++)
        {
            if (bits[k])
            {
                words[k / 20] |= 1u << (19 - (k % 20));
            }
        }

        return words;
    }

    /// <summary>Numeric text from payloads; an unreadable word (null) reads as five '?'.</summary>
    public static string ReadNumeric(IReadOnlyList<uint?> words)
    {
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            for (var j = 0; j < 5; j++)
            {
                if (w is not { } word)
                {
                    sb.Append('?');
                    continue;
                }

                var v = 0;
                for (var i = 0; i < 4; i++)
                {
                    v |= (int)((word >> (19 - (4 * j) - i)) & 1) << i;
                }

                sb.Append(NumericCharacters[v]);
            }
        }

        return sb.ToString().TrimEnd(' ');
    }

    /// <summary>
    /// 7-bit text from payloads. A character touching an unreadable word reads as '?'. Text stops at
    /// ETX, EOT or ETB; NUL is dropped and other control characters (except line breaks and tab) show as '·'.
    /// </summary>
    public static string ReadAlphanumeric(IReadOnlyList<uint?> words)
    {
        var sb = new StringBuilder();
        var total = words.Count * 20;
        for (var start = 0; start + 7 <= total; start += 7)
        {
            var v = 0;
            var bad = false;
            for (var i = 0; i < 7; i++)
            {
                var k = start + i;
                if (words[k / 20] is not { } word)
                {
                    bad = true;
                    continue;
                }

                v |= (int)((word >> (19 - (k % 20))) & 1) << i;
            }

            if (bad)
            {
                sb.Append('?');
                continue;
            }

            if (v is 0x03 or 0x04 or 0x17)
            {
                break;
            }

            if (v == 0)
            {
                continue;
            }

            sb.Append(v is >= 0x20 and < 0x7F or '\n' or '\r' or '\t' ? (char)v : '·');
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>How much of a text looks like a message a person would send: share of letters, digits, spaces and common punctuation.</summary>
    public static double Plausibility(string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var good = text.Count(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or ',' or ':' or '-' or '/' or '(' or ')' or '\n' or '\r' or '!' or '?' or '\'' or '"' or '+' or '#' or '=' or '@' or '*' or '&' or ';' or '%' or '<' or '>' or '[' or ']' or '_');
        return (double)good / text.Length;
    }

    /// <summary>True when every character is one the numeric set really sends (no spare code).</summary>
    public static bool LooksNumeric(string text) => text.Length > 0 && text.All(c => c != '*' && NumericCharacters.Contains(c));

    /// <summary>
    /// The format and text of a page. Function 00 is numeric and 11 alphanumeric by the
    /// Recommendation, but networks use the four functions as they like, so the other reading is
    /// taken when it is plainly better.
    /// </summary>
    public static (PocsagFormat Format, string Text) Read(int function, IReadOnlyList<uint?> words)
    {
        if (words.Count == 0)
        {
            return (PocsagFormat.ToneOnly, "");
        }

        var numeric = ReadNumeric(words);
        var alpha = ReadAlphanumeric(words);
        var alphaGood = Plausibility(alpha) >= 0.9 && alpha.Length > 0;
        var numericGood = LooksNumeric(numeric);
        var asNumeric = function switch
        {
            0 => numericGood || !alphaGood,
            3 => !alphaGood && numericGood,
            _ => !alphaGood && numericGood,
        };
        return asNumeric ? (PocsagFormat.Numeric, numeric) : (PocsagFormat.Alphanumeric, alpha);
    }
}

/// <summary>One page to send: the pager's 21-bit identity (capcode), function bits and message payload words.</summary>
public sealed record PocsagMessage(int Capcode, int Function, IReadOnlyList<uint> Data)
{
    public static PocsagMessage Numeric(int capcode, string text, int function = 0) => new(capcode, function, PocsagText.Numeric(text));

    public static PocsagMessage Alphanumeric(int capcode, string text, int function = 3) => new(capcode, function, PocsagText.Alphanumeric(text));

    public static PocsagMessage Tone(int capcode, int function = 1) => new(capcode, function, []);
}

/// <summary>Builds POCSAG transmissions, for tests and the simulator.</summary>
public static class PocsagEncoder
{
    /// <summary>The batches' codewords (sync words not included), each address in its pager's frame, idle elsewhere.</summary>
    public static List<uint> Codewords(IEnumerable<PocsagMessage> messages)
    {
        var words = new List<uint>();
        foreach (var m in messages)
        {
            var frame = m.Capcode & 7;
            while ((words.Count % Pocsag.WordsPerBatch) / 2 != frame)
            {
                words.Add(Pocsag.IdleWord);
            }

            words.Add(Pocsag.AddressWord(m.Capcode, m.Function));
            words.AddRange(m.Data.Select(Pocsag.MessageWord));

            // At least one address or idle codeword between messages.
            words.Add(Pocsag.IdleWord);
        }

        while (words.Count == 0 || words.Count % Pocsag.WordsPerBatch != 0)
        {
            words.Add(Pocsag.IdleWord);
        }

        return words;
    }

    /// <summary>The bits on the air: preamble of reversals, then a sync word before every 16 codewords.</summary>
    public static List<bool> Bits(IEnumerable<PocsagMessage> messages, int preambleBits = Pocsag.PreambleBits)
    {
        var bits = new List<bool>();
        for (var i = 0; i < preambleBits; i++)
        {
            bits.Add(i % 2 == 0);
        }

        var words = Codewords(messages);
        for (var k = 0; k < words.Count; k++)
        {
            if (k % Pocsag.WordsPerBatch == 0)
            {
                Append(bits, Pocsag.SyncWord);
            }

            Append(bits, words[k]);
        }

        return bits;
    }

    private static void Append(List<bool> bits, uint word)
    {
        for (var i = 31; i >= 0; i--)
        {
            bits.Add(((word >> i) & 1) != 0);
        }
    }

    /// <summary>
    /// The transmission as FM I/Q (interleaved, unit amplitude): binary 1 is the lower frequency
    /// (−deviation), 0 the higher, unless <paramref name="inverted"/>. <paramref name="clockErrorPpm"/>
    /// stretches the bit clock. <paramref name="leadSeconds"/> of unmodulated carrier come first.
    /// </summary>
    public static float[] Encode(IEnumerable<PocsagMessage> messages, int bitRate, double sampleRate, double deviationHz = Pocsag.DeviationHz,
        double carrierHz = 0, bool inverted = false, double clockErrorPpm = 0, int preambleBits = Pocsag.PreambleBits, double leadSeconds = 0)
    {
        var bits = Bits(messages, preambleBits);
        var samplesPerBit = sampleRate / (bitRate * (1 + (clockErrorPpm * 1e-6)));
        var lead = (int)(leadSeconds * sampleRate);
        var n = lead + (int)Math.Ceiling(bits.Count * samplesPerBit);
        var iq = new float[2 * n];

        // A little shaping, as transmitters filter the data before the modulator: a moving average over a quarter bit.
        var smooth = Math.Max(1, (int)(samplesPerBit / 4));
        var level = new double[n];
        for (var i = lead; i < n; i++)
        {
            var b = bits[Math.Min(bits.Count - 1, (int)((i - lead) / samplesPerBit))];
            level[i] = (b ^ inverted) ? -1 : 1;
        }

        double phase = 0, sum = 0;
        for (var i = 0; i < n; i++)
        {
            sum += level[i] - (i >= smooth ? level[i - smooth] : 0);
            var f = (deviationHz * sum / smooth) + carrierHz;
            phase += 2 * Math.PI * f / sampleRate;
            if (phase > Math.PI)
            {
                phase -= 2 * Math.PI;
            }
            else if (phase < -Math.PI)
            {
                phase += 2 * Math.PI;
            }

            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }
}
