namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// MIL-STD-188-110A block interleaver (5.3.2.3.4–5): bits are loaded column by column, the row
/// advancing by 9 (7 at 75 bps) modulo the rows; they are fetched from row 0, column 0, each next
/// bit one row down and 17 (7) columns back, the column moving one on each time the row wraps.
/// </summary>
internal static class MilStd110AInterleaver
{
    /// <summary>For each fetched position, the load index of the bit sent there.</summary>
    public static int[] FetchOrder(MilStd110AMode mode)
    {
        var rows = mode.Rows;
        var columns = mode.Columns;
        var inverse = Enumerable.Range(1, rows).First(i => i * mode.LoadStep % rows == 1);
        var order = new int[rows * columns];
        for (var j = 0; j < order.Length; j++)
        {
            var row = j % rows;
            var column = ((((j / rows) - (mode.FetchStep * row)) % columns) + columns) % columns;
            // Loaded bit k went to column k / rows, row LoadStep·(k mod rows) mod rows.
            order[j] = (column * rows) + (row * inverse % rows);
        }

        return order;
    }
}

/// <summary>
/// Builds MIL-STD-188-110A serial-tone transmissions (fixed frequency): preamble, data frames
/// with probes, EOM and flush. Used by the tests and the synthetic signals.
/// </summary>
public static class MilStd110AEncoder
{
    /// <summary>Every symbol (tribit numbers 0…7, scrambled) of a transmission of <paramref name="message"/>.</summary>
    public static int[] Symbols(MilStd110AMode mode, ReadOnlySpan<byte> message)
    {
        var symbols = new List<int>();
        var (d1, d2) = mode.Designators;

        // Preamble: segments counting down to 0.
        for (var count = mode.PreambleSegments - 1; count >= 0; count--)
        {
            var (c1, c2, c3) = MilStd110A.Count(count);
            int[] channel = [.. MilStd110A.SegmentStart, d1, d2, c1, c2, c3, 0];
            foreach (var c in channel)
            {
                var tribits = MilStd110A.PreambleSymbol(c);
                for (var i = 0; i < 32; i++)
                {
                    symbols.Add((tribits[i] + MilStd110A.SyncScrambler[i]) % 8);
                }
            }
        }

        // Data: message, EOM, coder flush, then zeros to the end of the interleaver block.
        var bits = new List<byte>(message.ToArray());
        bits.AddRange(Stanag4285Encoder.PatternBits(MilStd110A.EndOfMessage));
        List<byte> channelBits;
        if (mode.Coded)
        {
            bits.AddRange(new byte[MilStd110A.CoderFlushBits]);
            var chips = ConvolutionalCode.Encode([.. bits]);
            channelBits = [];
            for (var i = 0; i < chips.Length; i += 2)
            {
                for (var r = 0; r < mode.Repetition; r++)
                {
                    channelBits.Add(chips[i]);
                    channelBits.Add(chips[i + 1]);
                }
            }
        }
        else
        {
            channelBits = bits;
        }

        var block = mode.BlockBits;
        while (channelBits.Count % block != 0)
        {
            channelBits.Add(0);
        }

        if (mode.Interleaved)
        {
            var order = MilStd110AInterleaver.FetchOrder(mode);
            var interleaved = new List<byte>(channelBits.Count);
            for (var b = 0; b < channelBits.Count; b += block)
            {
                interleaved.AddRange(order.Select(k => channelBits[b + k]));
            }

            channelBits = interleaved;
        }

        // Frames of unknown and known symbols, scrambled by the 160-symbol data sequence.
        var n = mode.BitsPerSymbol;
        var dataStart = symbols.Count;
        var at = 0;
        var position = 0; // symbols since the data phase began
        while (at < channelBits.Count)
        {
            if (mode.BitRate == 75)
            {
                var value = (channelBits[at] << 1) | channelBits[at + 1];
                at += 2;
                var set = position / 32;
                var exceptional = (set + 1) % (mode.BlockSymbols / 32) == 0;
                foreach (var t in MilStd110A.WalshSet(new[] { 0, 1, 3, 2 }[value], exceptional))
                {
                    Add(t);
                }

                continue;
            }

            for (var u = 0; u < mode.UnknownSymbols && at < channelBits.Count; u++)
            {
                var value = 0;
                for (var k = 0; k < n; k++)
                {
                    value = (value << 1) | channelBits[at++];
                }

                Add(MilStd110A.Tribit(value, n));
            }

            // The last two probes of each interleaver block carry D1, then D2.
            var frameInBlock = (position / mode.FrameSymbols) % (mode.BlockSymbols / mode.FrameSymbols);
            var framesPerBlock = mode.BlockSymbols / mode.FrameSymbols;
            var probe = new int[mode.KnownSymbols];
            if (frameInBlock == framesPerBlock - 2 || frameInBlock == framesPerBlock - 1)
            {
                MilStd110A.DesignatorProbe(frameInBlock == framesPerBlock - 2 ? d1 : d2).CopyTo(probe, 0);
            }

            foreach (var t in probe)
            {
                Add(t);
            }
        }

        return [.. symbols];

        void Add(int tribit)
        {
            symbols.Add((tribit + MilStd110A.DataScrambler[(symbols.Count - dataStart) % 160]) % 8);
            position++;
        }
    }

    /// <summary>A whole transmission as complex baseband at <paramref name="sampleRate"/> (a multiple of 2400), carrier at <paramref name="carrierHz"/>.</summary>
    public static float[] Transmit(MilStd110AMode mode, ReadOnlySpan<byte> message, double sampleRate, double carrierHz = 0) =>
        Stanag4285Encoder.Modulate(Symbols(mode, message), sampleRate, carrierHz);
}
