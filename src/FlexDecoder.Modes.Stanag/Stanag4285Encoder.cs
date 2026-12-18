using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// Builds STANAG 4285 transmissions: for a coded rate, SOM + message + EOM + flush zeros through
/// the K=7 code (pairs repeated at 75–300 bit/s), the interleaver (punctured at 2400 bit/s), Gray
/// mapping, frames, scrambling and RRC shaping. Uncoded rates map the message bits directly.
/// Used by the tests and the synthetic signals.
/// </summary>
public static class Stanag4285Encoder
{
    /// <summary>Flush zeros after the EOM: the interleaver's span in data bits, plus 102 (thesis table 2.7).</summary>
    public static int FlushBits(Stanag4285Mode mode) =>
        mode.Coded ? (1024 * mode.InterleaverIncrement / (2 * mode.Repetition)) + 102 : 0;

    /// <summary>Bits for a text message: ASCII, 8 bits a character, least significant bit first.</summary>
    public static byte[] AsciiBits(string text) =>
        [.. text.SelectMany(c => Enumerable.Range(0, 8).Select(k => (byte)((c >> k) & 1)))];

    /// <summary>The 32 bits of a pattern, leftmost (most significant) first.</summary>
    public static byte[] PatternBits(uint pattern) => [.. Enumerable.Range(0, 32).Select(k => (byte)((pattern >> (31 - k)) & 1))];

    /// <summary>Symbol numbers (0…7) of every frame, before scrambling for data and probes.</summary>
    public static int[] DataSymbols(Stanag4285Mode mode, ReadOnlySpan<byte> message)
    {
        List<byte> channelBits;
        if (mode.Coded)
        {
            var bits = new List<byte>();
            bits.AddRange(PatternBits(Stanag4285.StartOfMessage));
            bits.AddRange(message.ToArray());
            bits.AddRange(PatternBits(Stanag4285.EndOfMessage));
            bits.AddRange(new byte[FlushBits(mode)]);
            var chips = ConvolutionalCode.Encode([.. bits]);
            var repeated = new List<byte>(chips.Length * mode.Repetition);
            for (var i = 0; i < chips.Length; i += 2)
            {
                for (var r = 0; r < mode.Repetition; r++)
                {
                    repeated.Add(chips[i]);
                    repeated.Add(chips[i + 1]);
                }
            }

            // Whole frames of interleaver input.
            var perFrame = mode.InterleaverInputPerFrame;
            while (repeated.Count % perFrame != 0)
            {
                repeated.Add(0);
            }

            var interleaver = new Stanag4285Interleaver(mode);
            channelBits = new List<byte>();
            var input = repeated.ToArray();
            for (var i = 0; i < input.Length; i += Stanag4285Interleaver.Rows)
            {
                channelBits.AddRange(interleaver.Cycle(input.AsSpan(i, Stanag4285Interleaver.Rows)));
            }
        }
        else
        {
            channelBits = [.. message.ToArray()];
            var perFrame = Stanag4285.DataSymbolsPerFrame * mode.BitsPerSymbol;
            while (channelBits.Count % perFrame != 0)
            {
                channelBits.Add(0);
            }
        }

        var n = mode.BitsPerSymbol;
        var symbols = new int[channelBits.Count / n];
        var group = new byte[n];
        for (var s = 0; s < symbols.Length; s++)
        {
            for (var k = 0; k < n; k++)
            {
                group[k] = channelBits[(s * n) + k];
            }

            symbols[s] = Stanag4285.Map(group);
        }

        return symbols;
    }

    /// <summary>
    /// Every symbol of the transmission (phase numbers 0…7, sync, scrambled data and probes), whole
    /// frames. Probes are symbol 0 before scrambling.
    /// </summary>
    public static int[] FrameSymbols(IReadOnlyList<int> data, ScramblerVariant? scrambler = null)
    {
        var scrambling = scrambler is { } v ? Stanag4285.ScramblingSymbols(v) : [.. Stanag4285.Scrambling];
        var frames = data.Count / Stanag4285.DataSymbolsPerFrame;
        var symbols = new int[frames * Stanag4285.FrameSymbols];
        var d = 0;
        for (var f = 0; f < frames; f++)
        {
            for (var i = 0; i < Stanag4285.FrameSymbols; i++)
            {
                var slot = Stanag4285.Layout[i];
                symbols[(f * Stanag4285.FrameSymbols) + i] = slot switch
                {
                    Stanag4285.Slot.Sync => Stanag4285.MapBit(Stanag4285.Sync[i]),
                    Stanag4285.Slot.Probe => scrambling[i - Stanag4285.SyncSymbols],
                    _ => (data[d++] + scrambling[i - Stanag4285.SyncSymbols]) % 8,
                };
            }
        }

        return symbols;
    }

    /// <summary>
    /// Complex baseband I/Q (interleaved) at <paramref name="sampleRate"/> (a multiple of 2400) with
    /// the carrier at <paramref name="carrierHz"/>, RRC shaped, peak about 1.
    /// </summary>
    public static float[] Modulate(IReadOnlyList<int> symbols, double sampleRate, double carrierHz = 0)
    {
        var sps = (int)Math.Round(sampleRate / Stanag4285.SymbolRate);
        if (Math.Abs((sps * Stanag4285.SymbolRate) - sampleRate) > 1e-6)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "The rate must be a multiple of 2400.");
        }

        const int span = 8;
        var taps = FirDesign.RootRaisedCosine(sps, Stanag4285.RollOff, span);
        var impulses = new float[2 * ((symbols.Count + (2 * span)) * sps)];
        for (var s = 0; s < symbols.Count; s++)
        {
            var p = Stanag4285.Point(symbols[s]);
            impulses[2 * s * sps] = (float)p.Real;
            impulses[(2 * s * sps) + 1] = (float)p.Imaginary;
        }

        var shaped = new float[impulses.Length];
        new ComplexFirDecimator(taps, 1).Process(impulses, shaped);
        var gain = 1 / taps.Max();
        var w = 2 * Math.PI * carrierHz / sampleRate;
        for (var i = 0; i < shaped.Length / 2; i++)
        {
            var (sin, cos) = Math.SinCos(w * i);
            var re = shaped[2 * i] * gain;
            var im = shaped[(2 * i) + 1] * gain;
            shaped[2 * i] = (float)((re * cos) - (im * sin));
            shaped[(2 * i) + 1] = (float)((re * sin) + (im * cos));
        }

        return shaped;
    }

    /// <summary>A whole transmission of <paramref name="message"/> in <paramref name="mode"/>.</summary>
    public static float[] Transmit(Stanag4285Mode mode, ReadOnlySpan<byte> message, double sampleRate, double carrierHz = 0) =>
        Modulate(FrameSymbols(DataSymbols(mode, message)), sampleRate, carrierHz);
}
