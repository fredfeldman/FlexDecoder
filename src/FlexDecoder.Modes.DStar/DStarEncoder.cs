namespace FlexDecoder.Modes.DStar;

/// <summary>Builds D-STAR DV transmissions, for tests and the simulator.</summary>
public static class DStarEncoder
{
    /// <summary>
    /// The bits of one transmission: bit sync, frame sync, the coded header, <paramref name="frames"/>
    /// voice frames (random voice bits; data frames carrying the sync every 21 and slow data
    /// otherwise), then the end pattern.
    /// </summary>
    /// <param name="slowData">The 6-byte slow-data blocks to send, in order; repeated when they run out.</param>
    /// <param name="withHeader">False starts at a sync frame with no bit sync or header (as a receiver joining late would hear it).</param>
    public static List<bool> Bits(DStarHeader header, IReadOnlyList<byte[]> slowData, int frames, int seed = 1, bool withHeader = true, bool end = true, int preambleBits = 64)
    {
        var bits = new List<bool>();
        if (withHeader)
        {
            for (var i = 0; i < preambleBits; i++)
            {
                bits.Add(i % 2 == 0);
            }

            bits.AddRange(DStar.FrameSync);
            bits.AddRange(DStar.EncodeHeader(header.ToBytes()));
        }

        var random = new Random(seed);
        var block = 0;
        for (var f = 0; f < frames; f++)
        {
            for (var i = 0; i < DStar.VoiceBits; i++)
            {
                bits.Add(random.Next(2) == 1);
            }

            var k = f % DStar.SuperFrame;
            if (k == 0)
            {
                bits.AddRange(DStar.DataSync);
                continue;
            }

            byte[] six = slowData.Count == 0 ? [0x66, 0x66, 0x66, 0x66, 0x66, 0x66] : slowData[block % slowData.Count];
            var half = (k - 1) % 2;
            var three = new byte[3];
            for (var i = 0; i < 3; i++)
            {
                three[i] = (byte)(six[(3 * half) + i] ^ DStar.DataScramble[i]);
            }

            bits.AddRange(DStar.ToBits(three));
            if (half == 1)
            {
                block++;
            }
        }

        if (end)
        {
            bits.AddRange(DStar.EndPattern);
        }

        return bits;
    }

    /// <summary>Slow-data blocks: the message (4 blocks), the header (9 blocks of up to 5 bytes) and GPS text, in that order.</summary>
    public static List<byte[]> SlowData(string? message = null, DStarHeader? header = null, string? gps = null)
    {
        var blocks = new List<byte[]>();
        if (message is not null)
        {
            var text = message.PadRight(20)[..20];
            for (var n = 0; n < 4; n++)
            {
                var block = new byte[6];
                block[0] = (byte)(0x40 | n);
                for (var i = 0; i < 5; i++)
                {
                    block[1 + i] = (byte)text[(5 * n) + i];
                }

                blocks.Add(block);
            }
        }

        if (header is not null)
        {
            blocks.AddRange(Chunks(header.ToBytes(), 0x50));
        }

        if (gps is not null)
        {
            blocks.AddRange(Chunks([.. gps.Select(c => (byte)c)], 0x30));
        }

        return blocks;
    }

    private static IEnumerable<byte[]> Chunks(byte[] bytes, int type)
    {
        for (var i = 0; i < bytes.Length; i += 5)
        {
            var n = Math.Min(5, bytes.Length - i);
            var block = new byte[] { (byte)(type | n), 0x66, 0x66, 0x66, 0x66, 0x66 };
            Array.Copy(bytes, i, block, 1, n);
            yield return block;
        }
    }

    /// <summary>Bits as GMSK (BT 0.5, ±1200 Hz) on a carrier: interleaved I/Q, unit amplitude.</summary>
    public static float[] Iq(IReadOnlyList<bool> bits, double sampleRate, double carrierHz = 0, bool inverted = false, double clockErrorPpm = 0, double deviationHz = DStar.DeviationHz)
    {
        var sps = sampleRate / (DStar.BitRate * (1 + (clockErrorPpm * 1e-6)));
        var n = (int)Math.Ceiling(bits.Count * sps);
        var nrz = new double[n];
        for (var i = 0; i < n; i++)
        {
            nrz[i] = bits[Math.Min(bits.Count - 1, (int)(i / sps))] != inverted ? 1 : -1;
        }

        var b = DStar.Bt * DStar.BitRate;
        var half = (int)Math.Ceiling(2 * sps);
        var g = new double[(2 * half) + 1];
        for (var k = -half; k <= half; k++)
        {
            var t = k / sampleRate;
            g[k + half] = Math.Exp(-2 * Math.PI * Math.PI * b * b * t * t / Math.Log(2));
        }

        var sum = g.Sum();
        var iq = new float[2 * n];
        double phase = 0;
        for (var i = 0; i < n; i++)
        {
            double f = 0;
            for (var k = -half; k <= half; k++)
            {
                f += g[k + half] * nrz[Math.Clamp(i - k, 0, n - 1)];
            }

            phase += 2 * Math.PI * ((deviationHz * f / sum) + carrierHz) / sampleRate;
            phase = Math.IEEERemainder(phase, 2 * Math.PI);
            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }
}
