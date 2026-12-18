using System.Text;

namespace FlexDecoder.Modes.Stanag;

/// <summary>What a message's bits turned out to hold.</summary>
/// <param name="Text">Readable text, if the bits read as text in one of the framings tried.</param>
/// <param name="Framing">The framing that read best, e.g. "ASCII 8-bit, LSB first".</param>
/// <param name="Bytes">The bits packed in that framing (or as 8-bit LSB-first bytes when none read).</param>
public sealed record SerialTonePayload(string? Text, string Framing, byte[] Bytes)
{
    /// <summary>Share of printable characters needed to call it text.</summary>
    public const double TextThreshold = 0.9;

    /// <summary>
    /// Reads <paramref name="bits"/> as text in the framings links commonly carry over the modem:
    /// 8-bit characters (LSB or MSB first, any bit offset), and asynchronous 7- or 8-bit ASCII and
    /// 5-bit ITA2 with start and stop bits. Text must have spaces and vowels: most data is
    /// encrypted and reads as none.
    /// </summary>
    public static SerialTonePayload Read(IReadOnlyList<byte> bits)
    {
        (string Text, string Framing, byte[] Bytes, double Score)? best = null;
        void Try(string framing, byte[] bytes, Func<byte[], string> decode)
        {
            var text = decode(bytes);
            if (text.Length < 4)
            {
                return;
            }

            var score = text.Count(c => c is >= ' ' and <= '~' or '\r' or '\n' or '\t') / (double)text.Length;

            // Words, not just printable characters: ITA2 makes letters of anything.
            var spaces = text.Count(c => c is ' ' or '\r' or '\n') / (double)text.Length;
            var letters = text.Count(char.IsAsciiLetter);
            var vowels = text.Count(c => "AEIOUaeiou".Contains(c));
            if (spaces < 0.05 || (letters > 0 && vowels < 0.3 * letters))
            {
                score = Math.Min(score, 0.5);
            }
            if (best is null || score > best.Value.Score)
            {
                best = (text, framing, bytes, score);
            }
        }

        for (var offset = 0; offset < 8; offset++)
        {
            Try($"ASCII 8-bit, LSB first (offset {offset})", Pack(bits, offset, 8, lsbFirst: true), Latin);
            Try($"ASCII 8-bit, MSB first (offset {offset})", Pack(bits, offset, 8, lsbFirst: false), Latin);
        }

        Try("ASCII async 8N1", Async(bits, 8), Latin);
        Try("ASCII async 7N1", Async(bits, 7), Latin);
        Try("ITA2 async 5N1.5", Async(bits, 5), Ita2);

        if (best is { } b && b.Score >= TextThreshold)
        {
            return new SerialTonePayload(b.Text.Trim('\0'), b.Framing, b.Bytes);
        }

        return new SerialTonePayload(null, "unknown (encrypted or binary)", Pack(bits, 0, 8, lsbFirst: true));
    }

    /// <summary>
    /// A decoded message's one-line summary (its first line of text, or its size), raw content
    /// (the text, or hex) and fields.
    /// </summary>
    internal static (string Summary, string Raw, List<KeyValuePair<string, string>> Fields) Describe(string rate, bool complete, IReadOnlyList<byte> bits)
    {
        var payload = Read(bits);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Rate", rate),
            new("Bits", bits.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("Ended", complete ? "EOM" : "signal lost"),
            new("Framing", payload.Framing),
        };

        if (payload.Text is { } text)
        {
            var line = text.Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return (line.Length > 100 ? line[..100] : line, text, fields);
        }

        var hex = Convert.ToHexString(payload.Bytes.AsSpan(0, Math.Min(payload.Bytes.Length, 4096)));
        return ($"{rate}: {payload.Bytes.Length} bytes, no readable text (encrypted or binary)", hex, fields);
    }

    private static byte[] Pack(IReadOnlyList<byte> bits, int offset, int width, bool lsbFirst)
    {
        var bytes = new byte[Math.Max(0, (bits.Count - offset) / width)];
        for (var i = 0; i < bytes.Length; i++)
        {
            var v = 0;
            for (var k = 0; k < width; k++)
            {
                var bit = bits[offset + (i * width) + k];
                v |= bit << (lsbFirst ? k : width - 1 - k);
            }

            bytes[i] = (byte)v;
        }

        return bytes;
    }

    /// <summary>Asynchronous characters: a 0 start bit, <paramref name="width"/> data bits LSB first, a 1 stop bit; idle is 1s.</summary>
    private static byte[] Async(IReadOnlyList<byte> bits, int width)
    {
        var bytes = new List<byte>();
        var i = 0;
        while (i + width + 1 < bits.Count)
        {
            if (bits[i] == 1)
            {
                i++;
                continue;
            }

            var v = 0;
            for (var k = 0; k < width; k++)
            {
                v |= bits[i + 1 + k] << k;
            }

            if (bits[i + 1 + width] != 1)
            {
                // Framing error: resynchronise one bit on.
                i++;
                continue;
            }

            bytes.Add((byte)v);
            i += width + 2;
        }

        return [.. bytes];
    }

    private static string Latin(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    private const string Ita2Letters = "\0E\nA SIU\rDRJNFCKTZLWHYPQOBG\u000eMXV\u000f";
    private const string Ita2Figures = "\03\n- '87\r$4\a,!:(5\")2#6019?&\u000e./;\u000f";

    private static string Ita2(byte[] codes)
    {
        var text = new StringBuilder();
        var figures = false;
        foreach (var c in codes)
        {
            switch (c)
            {
                case 0x1F:
                    figures = false;
                    break;
                case 0x1B:
                    figures = true;
                    break;
                default:
                    var ch = (figures ? Ita2Figures : Ita2Letters)[c & 0x1F];
                    if (ch != '\0')
                    {
                        text.Append(ch);
                    }

                    break;
            }
        }

        return text.ToString();
    }
}
