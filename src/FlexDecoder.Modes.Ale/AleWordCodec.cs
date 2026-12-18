namespace FlexDecoder.Modes.Ale;

/// <summary>
/// Turns a 24-bit ALE word into the 147 transmitted bits and back (§A.5.2.2):
/// split into halves A (W1–W12) and B (W13–W24), Golay-encode each, invert B's check bits,
/// interleave A1 B1 A2 B2 … A24 B24, add a stuff bit (49 bits), and send that three times.
/// </summary>
public sealed class AleWordCodec
{
    private const int CheckMask = 0xFFF;

    private readonly Golay24 _golay = new(AleSignal.GolayParityRows);

    /// <summary>Minimum 3-of-3 votes (of 48) to accept a word; random bits average about 12.</summary>
    public int MinUnanimous { get; init; } = 30;

    /// <summary>Maximum bits the two Golay decodes may correct together.</summary>
    public int MaxCorrected { get; init; } = 4;

    /// <summary>The 147 bits (0/1) sent for <paramref name="word"/>, first bit first.</summary>
    public byte[] Encode(int word)
    {
        var a = _golay.Encode((word >> 12) & 0xFFF);
        var b = _golay.Encode(word & 0xFFF) ^ CheckMask;

        var copy = new byte[AleSignal.BitsPerCopy];
        for (var i = 0; i < 24; i++)
        {
            copy[2 * i] = (byte)((a >> (23 - i)) & 1);
            copy[(2 * i) + 1] = (byte)((b >> (23 - i)) & 1);
        }

        copy[48] = 0; // stuff bit

        return [.. copy, .. copy, .. copy];
    }

    /// <summary>
    /// Decodes 147 received bits that start at a word boundary. Returns null if the votes are
    /// too split, either Golay half cannot be corrected, or the result fails the checks.
    /// </summary>
    public (int Word, int Unanimous, int Corrected)? TryDecode(ReadOnlySpan<byte> bits)
    {
        if (bits.Length != AleSignal.BitsPerWord)
        {
            throw new ArgumentException($"Need {AleSignal.BitsPerWord} bits.", nameof(bits));
        }

        var unanimous = 0;
        var a = 0;
        var b = 0;
        for (var i = 0; i < 48; i++)
        {
            var votes = bits[i] + bits[i + AleSignal.BitsPerCopy] + bits[i + (2 * AleSignal.BitsPerCopy)];
            if (votes is 0 or 3)
            {
                unanimous++;
            }

            var bit = votes >= 2 ? 1 : 0;
            if (i % 2 == 0)
            {
                a = (a << 1) | bit;
            }
            else
            {
                b = (b << 1) | bit;
            }
        }

        if (unanimous < MinUnanimous)
        {
            return null;
        }

        if (!_golay.TryDecode(a, out var aData, out var aFixed) || !_golay.TryDecode(b ^ CheckMask, out var bData, out var bFixed))
        {
            return null;
        }

        var corrected = aFixed + bFixed;
        if (corrected > MaxCorrected)
        {
            return null;
        }

        var word = (aData << 12) | bData;
        return IsPlausible(word) ? (word, unanimous, corrected) : null;
    }

    /// <summary>Character-set check per preamble (§A.5.2.4): addresses use the basic 38 set, text the expanded 64.</summary>
    public static bool IsPlausible(int word)
    {
        var w = new AleWord(word, 0, 0, 0);
        return w.Preamble switch
        {
            AlePreamble.To or AlePreamble.Tis or AlePreamble.Twas or AlePreamble.Thru or AlePreamble.From
                => w.Text.All(AleWord.IsBasic),
            AlePreamble.Data or AlePreamble.Rep
                => w.Text.All(AleWord.IsExpanded),
            // CMD words carry commands (lowercase first character, binary fields after it) or AMD text.
            _ => AleWord.IsCommand(w.Char1) || w.Text.All(AleWord.IsExpanded),
        };
    }

    /// <summary>Tones (0–7, 750 Hz first) for 147 bits: each tone carries 3 bits, first bit most significant.</summary>
    public static int[] BitsToTones(ReadOnlySpan<byte> bits)
    {
        var tones = new int[bits.Length / 3];
        for (var t = 0; t < tones.Length; t++)
        {
            var tribit = (bits[3 * t] << 2) | (bits[(3 * t) + 1] << 1) | bits[(3 * t) + 2];
            tones[t] = AleSignal.ToneOf(tribit);
        }

        return tones;
    }

    /// <summary>Writes the 3 bits carried by <paramref name="tone"/> into <paramref name="bits"/>.</summary>
    public static void ToneToBits(int tone, Span<byte> bits)
    {
        var tribit = AleSignal.TribitOf(tone);
        bits[0] = (byte)((tribit >> 2) & 1);
        bits[1] = (byte)((tribit >> 1) & 1);
        bits[2] = (byte)(tribit & 1);
    }
}
