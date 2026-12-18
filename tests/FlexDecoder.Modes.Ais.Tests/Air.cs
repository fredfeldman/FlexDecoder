using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Ais.Tests;

/// <summary>Builds received I/Q: GMSK bursts placed in time, a carrier offset, white noise.</summary>
internal static class Air
{
    public const double Rate = 48_000;

    /// <summary>Noise is quoted in this bandwidth: about the occupied bandwidth of 9600 bit/s GMSK.</summary>
    public const double NoiseBandwidthHz = 14_000;

    /// <summary>Messages taken from NMEA sentences of several types (positions, static data, base station, safety text).</summary>
    public static readonly string[][] Sentences =
    [
        ["!AIVDM,1,1,,A,15RTgt0PAso;90TKcjM8h6g208CQ,0*4A"],
        ["!AIVDM,2,1,1,A,55?MbV02;H;s<HtKR20EHE:0@T4@Dn2222222216L961O5Gf0NSQEp6ClRp8,0*1C", "!AIVDM,2,2,1,A,88888888880,2*25"],
    ];

    public static List<byte[]> Messages()
    {
        var list = Sentences.Select(s => AisText.FromNmea(s).Message).ToList();
        list.Add(new AisBitWriter().U(14, 6).U(0, 2).U(970_012_345, 30).U(0, 2).Text("SART ACTIVE", 14).ToBytes());
        list.Add(new AisBitWriter().U(4, 6).U(0, 2).U(2_320_001, 30).U(2026, 14).U(12, 4).U(15, 5).U(10, 5).U(30, 6).U(0, 6)
            .B(true).S(-1 * 600_000, 28).S(51 * 600_000, 27).U(7, 4).U(0, 10).B(false).U(0, 19).ToBytes());
        return list;
    }

    /// <summary>Bursts one after another with gaps (noise only in between), as one stream.</summary>
    public static float[] Stream(IEnumerable<byte[]> messages, double gapSeconds = 0.02, double rate = Rate)
    {
        var parts = new List<float[]>();
        var gap = new float[2 * (int)(gapSeconds * rate)];
        parts.Add(gap);
        foreach (var m in messages)
        {
            parts.Add(GmskEncoder.Encode(m, rate));
            parts.Add(gap);
        }

        return [.. parts.SelectMany(p => p)];
    }

    /// <summary>
    /// Shifts by <paramref name="offsetHz"/> and adds complex white noise so that the carrier
    /// (unit power while on) is <paramref name="cnrDb"/> over the noise in <see cref="NoiseBandwidthHz"/>.
    /// </summary>
    public static float[] Channel(float[] iq, double cnrDb, double offsetHz, int seed, double rate = Rate)
    {
        var random = new Random(seed);
        var noisePerHz = Math.Pow(10, -cnrDb / 10) / NoiseBandwidthHz;
        var sigma = Math.Sqrt(noisePerHz * rate / 2);
        var result = new float[iq.Length];
        var phase = random.NextDouble() * 2 * Math.PI;
        var step = 2 * Math.PI * offsetHz / rate;
        for (var i = 0; i < iq.Length / 2; i++)
        {
            var c = Math.Cos(phase);
            var s = Math.Sin(phase);
            phase += step;
            var re = (iq[2 * i] * c) - (iq[(2 * i) + 1] * s);
            var im = (iq[2 * i] * s) + (iq[(2 * i) + 1] * c);
            result[2 * i] = (float)(re + (sigma * HfChannelSimulator.Gaussian(random)));
            result[(2 * i) + 1] = (float)(im + (sigma * HfChannelSimulator.Gaussian(random)));
        }

        return result;
    }

    public static List<AisPacket> Receive(float[] iq, double rate = Rate, int block = 1000)
    {
        var receiver = new AisReceiver(rate);
        var found = new List<AisPacket>();
        for (var i = 0; i < iq.Length; i += 2 * block)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2 * block, iq.Length - i)), found);
        }

        return found;
    }
}
