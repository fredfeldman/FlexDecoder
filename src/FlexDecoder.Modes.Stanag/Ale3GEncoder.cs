namespace FlexDecoder.Modes.Stanag;

/// <summary>Builds BW0 bursts (C.5.1.3). Used by the tests and the synthetic signals.</summary>
public static class Ale3GEncoder
{
    /// <summary>The 52 coded bits of a 26-bit payload: tail-biting, the register starting with the last six bits (C.5.1.3.3).</summary>
    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        var n = payload.Length;
        var state = 0;
        for (var i = n - 6; i < n; i++)
        {
            state = (state << 1) | payload[i];
        }

        var chips = new byte[2 * n];
        for (var i = 0; i < n; i++)
        {
            state = ((state << 1) | payload[i]) & 0x7F;
            chips[2 * i] = ConvolutionalCode.Parity(state & ConvolutionalCode.G1);
            chips[(2 * i) + 1] = ConvolutionalCode.Parity(state & ConvolutionalCode.G2);
        }

        return chips;
    }

    /// <summary>The 832 data tribits (after PN spreading) for a 26-bit payload.</summary>
    public static int[] DataSymbols(ReadOnlySpan<byte> payload)
    {
        var coded = Encode(payload);
        var order = Ale3G.InterleaverOrder;
        var symbols = new int[Ale3G.DataSymbols];
        for (var block = 0; block < 13; block++)
        {
            var value = 0;
            for (var k = 0; k < 4; k++)
            {
                value = (value << 1) | coded[order[(4 * block) + k]];
            }

            var walsh = Ale3G.Walsh(value);
            for (var i = 0; i < 64; i++)
            {
                var n = (64 * block) + i;
                symbols[n] = (walsh[i % 16] + Ale3G.Pn[n % 256]) % 8;
            }
        }

        return symbols;
    }

    /// <summary>A whole BW0 burst: guard (if <paramref name="guard"/>), preamble, data.</summary>
    public static int[] Burst(Ale3GPdu pdu, bool guard = true) =>
        [.. guard ? Ale3G.Guard : [], .. Ale3G.Preamble, .. DataSymbols(pdu.Bits())];

    /// <summary>Bursts with silence between them, as complex baseband at <paramref name="sampleRate"/> (a multiple of 2400).</summary>
    public static float[] Transmit(IEnumerable<(Ale3GPdu Pdu, bool Guard, double GapSeconds)> bursts, double sampleRate, double carrierHz = 0) =>
        Transmit(bursts.Select(b => (Burst(b.Pdu, b.Guard), b.GapSeconds)), sampleRate, carrierHz);

    /// <summary>Tribit bursts with silence between them, as complex baseband.</summary>
    public static float[] Transmit(IEnumerable<(int[] Symbols, double GapSeconds)> bursts, double sampleRate, double carrierHz = 0)
    {
        var iq = new List<float>();
        foreach (var (symbols, gap) in bursts)
        {
            iq.AddRange(Stanag4285Encoder.Modulate(symbols, sampleRate, carrierHz));
            iq.AddRange(new float[2 * (int)(gap * sampleRate)]);
        }

        return [.. iq];
    }

    /// <summary>
    /// A BW1 burst (C.5.1.4) for a 48-bit TM, HDL_ACK or HDL_EOM PDU: guard, the 576-symbol
    /// preamble, then 36 Walsh blocks of 64 symbols from the tail-biting K=9 rate-⅓ code.
    /// </summary>
    public static int[] Bw1Burst(Ale3GPdu pdu, bool guard = true)
    {
        var coded = Ale3GCodes.EncodeTailBiting(pdu.Bits(), Ale3G.Bw1Code);
        return [.. guard ? Ale3G.Guard : [], .. Ale3G.Bw1Preamble, .. WalshData(coded, Ale3G.Bw1InterleaverOrder, 64, Ale3G.Pn)];
    }

    /// <summary>
    /// A BW3 burst (C.5.1.6) for an LDL data packet of n bytes: the 640-symbol preamble, then the
    /// packet with its CRC and 7 flush bits, K=7 coded, only encoded block
    /// <paramref name="forwardCount"/> mod 2 sent, in Walsh blocks of 16 symbols.
    /// </summary>
    public static int[] Bw3Burst(Ale3GLdlData packet, int forwardCount = 0)
    {
        var n = packet.Payload.Length;
        if (n != Ale3G.Bw3DecodedSize)
        {
            throw new ArgumentException($"Only {Ale3G.Bw3DecodedSize}-byte packets: table C-XVI defines no working interleaver for larger ones.", nameof(packet));
        }

        var bits = new List<byte>(packet.Bits());
        Ale3GBw1.Put(bits, Ale3G.Crc([.. bits], Ale3G.Crc32, 32), 32);
        bits.AddRange(new byte[7]);
        var block = Ale3GCodes.Encode([.. bits], [Ale3G.Bw0Code[forwardCount % 2]]);
        return [.. Ale3G.Bw3Preamble, .. WalshData(block, Ale3G.Bw3InterleaverOrder(n), 16, Ale3G.Bw3Pn)];
    }

    /// <summary>A BW4 burst (C.5.1.7): guard, then the two bits' 16-symbol pattern (table C-XVIII) 80 times, PN-spread by table C-XIX.</summary>
    public static int[] Bw4Burst(Ale3GLdlAck ack, bool guard = true) =>
        [.. guard ? Ale3G.Guard : [], .. Bw4Data((ack.Ack ? 2 : 0) | (ack.Complete ? 1 : 0))];

    /// <summary>BW4's 1280 data symbols for the 2-bit value (first bit high).</summary>
    public static int[] Bw4Data(int value)
    {
        var w = Ale3G.Walsh(value & 3);
        return [.. Enumerable.Range(0, Ale3G.Bw4Pn.Count).Select(i => (w[i % 16] + Ale3G.Bw4Pn[i]) % 8)];
    }

    /// <summary>
    /// Interleaved coded bits taken four at a time (the first fetched the high bit) as Walsh
    /// sequences (table C-VIII) of <paramref name="length"/> symbols (16, or 64 = sent 4 times), PN-spread.
    /// </summary>
    private static int[] WalshData(byte[] coded, int[] order, int length, IReadOnlyList<int> pn)
    {
        var blocks = coded.Length / 4;
        var symbols = new int[blocks * length];
        for (var block = 0; block < blocks; block++)
        {
            var value = 0;
            for (var k = 0; k < 4; k++)
            {
                value = (value << 1) | coded[order[(4 * block) + k]];
            }

            var walsh = Ale3G.Walsh(value);
            for (var i = 0; i < length; i++)
            {
                var n = (length * block) + i;
                symbols[n] = (walsh[i % 16] + pn[n % pn.Count]) % 8;
            }
        }

        return symbols;
    }
}

/// <summary>
/// Soft Viterbi decoding of a short tail-biting block of the K=7 code: the chips are run through
/// three times from every state at once and the middle pass is read back, which settles the
/// unknown start state.
/// </summary>
internal static class TailBitingViterbi
{
    private const int States = 64;

    /// <summary>The bits for <paramref name="soft"/> (pairs of chips, positive = 0).</summary>
    public static byte[] Decode(ReadOnlySpan<float> soft)
    {
        var n = soft.Length / 2;
        var steps = 3 * n;
        var metric = new float[States];
        var next = new float[States];
        var decisions = new byte[steps][];
        for (var t = 0; t < steps; t++)
        {
            var a = soft[2 * (t % n)];
            var b = soft[(2 * (t % n)) + 1];
            var d = decisions[t] = new byte[States];
            for (var ns = 0; ns < States; ns++)
            {
                var bit = ns & 1;
                var best = float.NegativeInfinity;
                for (var oldest = 0; oldest < 2; oldest++)
                {
                    var ps = (ns >> 1) | (oldest << 5);
                    var reg = (ps << 1) | bit;
                    var m = metric[ps]
                        + (ConvolutionalCode.Parity(reg & ConvolutionalCode.G1) == 0 ? a : -a)
                        + (ConvolutionalCode.Parity(reg & ConvolutionalCode.G2) == 0 ? b : -b);
                    if (m > best)
                    {
                        best = m;
                        d[ns] = (byte)oldest;
                    }
                }

                next[ns] = best;
            }

            (metric, next) = (next, metric);
        }

        var state = 0;
        for (var s = 1; s < States; s++)
        {
            if (metric[s] > metric[state])
            {
                state = s;
            }
        }

        var bits = new byte[steps];
        for (var t = steps - 1; t >= 0; t--)
        {
            bits[t] = (byte)(state & 1);
            state = (state >> 1) | (decisions[t][state] << 5);
        }

        return bits[n..(2 * n)];
    }
}
