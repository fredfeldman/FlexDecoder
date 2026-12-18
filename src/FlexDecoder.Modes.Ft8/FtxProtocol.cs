namespace FlexDecoder.Modes.Ft8;

/// <summary>
/// What tells FT8 and FT4 apart on the air. Both carry the same 77-bit messages with CRC-14
/// and the (174,91) LDPC code. Values are from "The FT4 and FT8 Communication Protocols"
/// (Franke, Somerville and Taylor, QEX July/August 2020), sections 4 and 5 and table 4.
/// </summary>
public sealed class FtxProtocol
{
    /// <summary>FT8: 8-GFSK (BT 2), 0.16 s symbols, three 7-symbol Costas arrays, 15 s slots.</summary>
    public static readonly FtxProtocol Ft8 = new()
    {
        Name = "FT8",
        ToneCount = 8,
        SymbolSeconds = 0.16,
        SlotSeconds = 15,
        Bt = 2.0,
        SyncPatterns = [Ft8Tables.Ft8Costas, Ft8Tables.Ft8Costas, Ft8Tables.Ft8Costas],
        Gray = Ft8Tables.Ft8Gray,
        RampSymbols = 0,
        FineRate = 375,
        SearchSlackSeconds = 1.5,
    };

    /// <summary>
    /// FT4: 4-GFSK (BT 1), 0.048 s symbols, four different 4-symbol Costas arrays, a ramp symbol
    /// (tone 0) at each end, 7.5 s slots (twice as fast as FT8), and the message scrambled
    /// before the CRC so that CQ is not a long run of zeros.
    /// </summary>
    public static readonly FtxProtocol Ft4 = new()
    {
        Name = "FT4",
        ToneCount = 4,
        SymbolSeconds = 0.048,
        SlotSeconds = 7.5,
        Bt = 1.0,
        SyncPatterns = Ft8Tables.Ft4Costas,
        Gray = Ft8Tables.Ft4Gray,
        RampSymbols = 1,
        Scramble = Ft8Tables.Ft4Xor,
        FineRate = 1500,
        SearchSlackSeconds = 1.0,
    };

    /// <summary>Data symbols between two sync arrays.</summary>
    public const int DataGroup = 29;

    private FtxProtocol()
    {
    }

    public required string Name { get; init; }

    /// <summary>Tones (8 or 4).</summary>
    public required int ToneCount { get; init; }

    public int BitsPerSymbol => ToneCount == 8 ? 3 : 2;

    public required double SymbolSeconds { get; init; }

    /// <summary>Tone spacing: the symbol rate (modulation index 1).</summary>
    public double ToneSpacingHz => 1 / SymbolSeconds;

    public required double SlotSeconds { get; init; }

    /// <summary>Transmissions start this long after the UTC slot boundary (QEX: 0.5 s for FT8; assumed the same for FT4).</summary>
    public double StartSeconds { get; init; } = 0.5;

    /// <summary>Gaussian smoothing, bandwidth × symbol time.</summary>
    public required double Bt { get; init; }

    /// <summary>The Costas arrays, in order; one starts the frame, the others follow each group of data.</summary>
    public required int[][] SyncPatterns { get; init; }

    public int SyncLength => SyncPatterns[0].Length;

    /// <summary>Tone for each value of the bits of a symbol.</summary>
    public required int[] Gray { get; init; }

    /// <summary>Extra symbols (tone 0, amplitude ramped over the whole symbol) before and after the frame.</summary>
    public required int RampSymbols { get; init; }

    /// <summary>XOR applied to the 77 message bits before the CRC (FT4), MSB first.</summary>
    public byte[]? Scramble { get; init; }

    /// <summary>Sample rate of the fine demodulator: a whole number of samples per symbol.</summary>
    public required double FineRate { get; init; }

    /// <summary>How far before or after the samples a transmission may start and still be looked for.</summary>
    public required double SearchSlackSeconds { get; init; }

    public int DataSymbols => Ft8Codec.CodeBits / BitsPerSymbol;

    /// <summary>Symbols of the frame (sync and data, without ramp symbols): 79 or 103.</summary>
    public int FrameSymbols => DataSymbols + (SyncPatterns.Length * SyncLength);

    /// <summary>First symbol of each sync array within the frame.</summary>
    public IEnumerable<int> SyncStarts => Enumerable.Range(0, SyncPatterns.Length).Select(i => i * (SyncLength + DataGroup));

    /// <summary>Frame symbol of data symbol <paramref name="d"/>.</summary>
    public int DataSymbolIndex(int d) => SyncLength + d + (SyncLength * (d / DataGroup));

    /// <summary>The frame's tones for a 77-bit message.</summary>
    public int[] Tones(bool[] message77)
    {
        var cw = Ft8Codec.Encode174(Ft8Codec.AddCrc(Scrambled(message77)));
        var tones = new int[FrameSymbols];
        var k = 0;
        foreach (var start in SyncStarts)
        {
            SyncPatterns[k++].CopyTo(tones, start);
        }

        var bits = BitsPerSymbol;
        for (var d = 0; d < DataSymbols; d++)
        {
            var v = 0;
            for (var b = 0; b < bits; b++)
            {
                v = (v << 1) | (cw[(bits * d) + b] ? 1 : 0);
            }

            tones[DataSymbolIndex(d)] = Gray[v];
        }

        return tones;
    }

    /// <summary>The message bits with the scrambling applied (or removed: it is its own inverse).</summary>
    public bool[] Scrambled(bool[] message77)
    {
        if (Scramble is null)
        {
            return message77;
        }

        var result = new bool[message77.Length];
        for (var i = 0; i < message77.Length; i++)
        {
            result[i] = message77[i] ^ (((Scramble[i / 8] >> (7 - (i % 8))) & 1) != 0);
        }

        return result;
    }

    public override string ToString() => Name;
}
