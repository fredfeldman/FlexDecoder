namespace FlexDecoder.Modes.Radiosonde;

/// <summary>Frequency-shift keying with Gaussian-shaped bits, as a phase over time.</summary>
public static class Gfsk
{
    /// <summary>Bandwidth of the shaping filter times the bit period.</summary>
    public const double Bt = 0.5;

    private static readonly double Shape = Math.PI * Bt * Math.Sqrt(2 / Math.Log(2));

    /// <summary>How much of a bit's phase change has happened <paramref name="t"/> bit periods after its middle, 0 to 1.</summary>
    internal static double Step(double t) => t <= -2 ? 0 : t >= 2 ? 1 : (0.5 * (Ramp(t + 0.5) - Ramp(t - 0.5))) + 0.5;

    private static double Ramp(double x) => (x * Erf(Shape * x)) + (Math.Exp(-Shape * Shape * x * x) / (Shape * Math.Sqrt(Math.PI)));

    /// <summary>Abramowitz and Stegun 7.1.26, to 1.5e-7.</summary>
    private static double Erf(double x)
    {
        var t = 1 / (1 + (0.3275911 * Math.Abs(x)));
        var y = 1 - (((((((((1.061405429 * t) - 1.453152027) * t) + 1.421413741) * t) - 0.284496736) * t) + 0.254829592) * t * Math.Exp(-x * x));
        return x < 0 ? -y : y;
    }

    /// <summary>The bits of a message, each byte's lowest first.</summary>
    public static IEnumerable<bool> Bits(IEnumerable<byte> bytes) =>
        bytes.SelectMany(b => Enumerable.Range(0, 8).Select(i => ((b >> i) & 1) == 1));

    /// <summary>I/Q of amplitude 1 for <paramref name="bits"/>, a one being the higher frequency.</summary>
    /// <param name="index">Modulation index: the two frequencies' distance over the bit rate.</param>
    public static float[] Modulate(IReadOnlyList<bool> bits, double sampleRate, double bitRate, double index)
    {
        var n = (int)(bits.Count * sampleRate / bitRate);
        var iq = new float[2 * n];
        double done = 0;
        var next = 0;
        for (var i = 0; i < n; i++)
        {
            var t = i * bitRate / sampleRate; // in bits; bit k has its middle at k + 0.5
            while (next < bits.Count && t - next - 0.5 >= 2)
            {
                done += bits[next++] ? 1 : -1;
            }

            var phase = done;
            for (var k = next; k < bits.Count && t - k - 0.5 > -2; k++)
            {
                phase += (bits[k] ? 1 : -1) * Step(t - k - 0.5);
            }

            var (s, c) = Math.SinCos(Math.PI * index * phase);
            iq[2 * i] = (float)c;
            iq[(2 * i) + 1] = (float)s;
        }

        return iq;
    }

    /// <summary>A frame as sent: 40 bytes of alternating bits, ending in a one, then the frame.</summary>
    public static float[] Transmission(byte[] frame, double sampleRate, double index = 0.8, double bitRate = Rs41Frame.BitRate) =>
        Modulate([.. Enumerable.Range(0, 320).Select(i => i % 2 == 1), .. Bits(frame)], sampleRate, bitRate, index);
}
