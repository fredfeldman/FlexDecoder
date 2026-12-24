namespace FlexDecoder.Modes.Tones.Cw;

/// <summary>Keyed carriers for tests, sweeps and the simulator.</summary>
public static class CwEncoder
{
    /// <summary>Length of a dot at <paramref name="wpm"/> words per minute (PARIS: 50 dots a word).</summary>
    public static double DotSeconds(double wpm) => 1.2 / wpm;

    /// <summary>Interleaved I/Q, amplitude 1, of <paramref name="text"/> keyed at <paramref name="offsetHz"/>.</summary>
    /// <param name="random">With <paramref name="jitter"/>: the operator's hand.</param>
    /// <param name="jitter">Standard deviation of each mark's and gap's length, as a fraction of it.</param>
    /// <param name="dashRatio">Dash length in dots (hand keys run from about 2.5 to 4).</param>
    /// <param name="edgeSeconds">Raised-cosine rise and fall of each mark.</param>
    public static float[] Encode(string text, double wpm, double sampleRate, double offsetHz = 0, Random? random = null, double jitter = 0,
        double dashRatio = 3, double edgeSeconds = 0.005)
    {
        var dot = DotSeconds(wpm);
        var marks = new List<(double Start, double End)>();
        var t = 0.0;
        foreach (var element in Morse.Elements(text))
        {
            var length = Math.Abs(element) * dot * (element == 3 ? dashRatio / 3 : 1);
            if (random is not null && jitter > 0)
            {
                length *= Math.Exp(jitter * Dsp.HfChannelSimulator.Gaussian(random));
            }

            if (element > 0)
            {
                marks.Add((t, t + length));
            }

            t += length;
        }

        var iq = new float[2 * (int)Math.Ceiling((t + edgeSeconds) * sampleRate)];
        foreach (var (start, end) in marks)
        {
            for (var i = (int)Math.Ceiling(start * sampleRate); i < Math.Min(iq.Length / 2, (end + edgeSeconds) * sampleRate); i++)
            {
                var at = i / sampleRate;
                var a = Ramp((at - start) / edgeSeconds) * Ramp((end + edgeSeconds - at) / edgeSeconds);
                var (sin, cos) = Math.SinCos(2 * Math.PI * offsetHz * at);
                iq[2 * i] = (float)(a * cos);
                iq[(2 * i) + 1] = (float)(a * sin);
            }
        }

        return iq;
    }

    private static double Ramp(double x) => x <= 0 ? 0 : x >= 1 ? 1 : 0.5 - (0.5 * Math.Cos(Math.PI * x));
}
