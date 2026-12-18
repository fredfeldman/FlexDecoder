namespace FlexDecoder.Modes.Psk;

/// <summary>
/// Makes BPSK31/63/125 signals as a PSK31 transmitter does: a Varicode bit 0 reverses the
/// phase, a 1 keeps it, and each reversal is shaped as a cosine (the amplitude passes through
/// zero mid-way), which keeps the signal about 1.2 × the symbol rate wide.
/// For tests and the simulator; the app never transmits.
/// </summary>
public static class PskEncoder
{
    /// <summary>Idle reversals sent before the text, as a transmitter does when it keys up.</summary>
    public const int PreambleSymbols = 32;

    /// <summary>Steady carrier after the text.</summary>
    public const int PostambleSymbols = 16;

    /// <summary>The bits for a text: each character's code followed by "00".</summary>
    public static IEnumerable<bool> Bits(string text) =>
        text.SelectMany(c => Varicode.Encode(c).Select(b => b == '1').Concat([false, false]));

    /// <summary>
    /// Complex baseband (interleaved I, Q) of the text at <paramref name="baud"/>, on a carrier
    /// <paramref name="toneHz"/> from 0 Hz, peak amplitude 1. With <paramref name="qpsk"/> the
    /// bits go through the QPSK31 convolutional code and each sets a 0, ±90 or 180° step.
    /// </summary>
    public static float[] Encode(string text, double baud, double sampleRate, double toneHz = 0, double phase = 0, bool qpsk = false)
    {
        var bits = Enumerable.Repeat(false, PreambleSymbols).Concat(Bits(text)).Concat(Enumerable.Repeat(true, PostambleSymbols)).ToList();

        // Symbol values: BPSK, a 0 reverses the previous one; QPSK, the code's phase step.
        var steps = qpsk ? [.. Qpsk.PhaseChanges(bits)] : bits.Select(b => b ? 0 : 2).ToArray();
        var symbols = new System.Numerics.Complex[bits.Count + 1];
        symbols[0] = 1;
        for (var k = 0; k < bits.Count; k++)
        {
            symbols[k + 1] = symbols[k] * System.Numerics.Complex.FromPolarCoordinates(1, steps[k] * Math.PI / 2);
        }

        var sps = sampleRate / baud;
        var n = (int)Math.Ceiling(bits.Count * sps);
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            var t = i / sps;
            var k = Math.Min((int)t, bits.Count - 1);
            var tau = t - k;
            // From the previous symbol's value to this one's, along a cosine when they differ.
            var a = symbols[k] + ((symbols[k + 1] - symbols[k]) * (1 - Math.Cos(Math.PI * tau)) / 2);
            var v = a * System.Numerics.Complex.FromPolarCoordinates(1, phase + (2 * Math.PI * toneHz * i / sampleRate));
            iq[2 * i] = (float)v.Real;
            iq[(2 * i) + 1] = (float)v.Imaginary;
        }

        return iq;
    }
}
