namespace FlexDecoder.Modes.Ft8;

/// <summary>
/// FT8 and FT4 transmit waveforms, for tests and the simulator (the app never transmits):
/// continuous-phase FSK with Gaussian-smoothed frequency steps, as the protocol specifies (QEX
/// 2020, section 5). FT8 ramps up and down over T/8; FT4 adds a ramp symbol on tone 0 at each
/// end and ramps over all of it.
/// </summary>
public static class Ft8Waveform
{
    /// <summary>An FT8 waveform (79 symbols).</summary>
    public static float[] Generate(int[] tones, double sampleRate, double baseHz, double phase = 0) =>
        Generate(FtxProtocol.Ft8, tones, sampleRate, baseHz, phase);

    /// <summary>
    /// Complex baseband (interleaved I, Q), peak amplitude 1, of the frame's tones with tone 0 at
    /// <paramref name="baseHz"/>; ramp symbols included (FT4: 105 symbols).
    /// </summary>
    public static float[] Generate(FtxProtocol protocol, int[] frame, double sampleRate, double baseHz, double phase = 0)
    {
        var sps = (int)Math.Round(sampleRate * protocol.SymbolSeconds);
        int[] tones = protocol.RampSymbols > 0 ? [0, .. frame, 0] : frame;
        var bt = protocol.Bt;
        var n = tones.Length * sps;

        // Frequency (in tones) at each sample: each tone step smoothed by the GFSK pulse,
        // which spans three symbols.
        var pulse = new double[3 * sps];
        for (var i = 0; i < pulse.Length; i++)
        {
            pulse[i] = Pulse(((i - (1.5 * sps)) / sps), bt);
        }

        // The first and last tones continue one symbol past each end, so the ends are not pulled.
        int[] padded = [tones[0], .. tones, tones[^1]];
        var dtone = new double[padded.Length * sps];
        for (var k = 0; k < padded.Length; k++)
        {
            // Pulse centred on the middle of padded symbol k.
            var start = (k - 1) * sps;
            for (var i = 0; i < pulse.Length; i++)
            {
                var at = start + i;
                if (at >= 0 && at < dtone.Length)
                {
                    dtone[at] += pulse[i] * padded[k];
                }
            }
        }

        var iq = new float[2 * n];
        var ramp = protocol.RampSymbols > 0 ? sps : sps / 8;
        for (var i = 0; i < n; i++)
        {
            var hz = baseHz + (protocol.ToneSpacingHz * dtone[i + sps]);
            phase += 2 * Math.PI * hz / sampleRate;
            var a = i < ramp ? (1 - Math.Cos(Math.PI * i / ramp)) / 2 : i >= n - ramp ? (1 - Math.Cos(Math.PI * (n - 1 - i) / ramp)) / 2 : 1;
            iq[2 * i] = (float)(a * Math.Cos(phase));
            iq[(2 * i) + 1] = (float)(a * Math.Sin(phase));
        }

        return iq;
    }

    /// <summary>A unit frequency step smoothed by a Gaussian with bandwidth-time product BT (t in symbols).</summary>
    private static double Pulse(double t, double bt)
    {
        var c = Math.PI * Math.Sqrt(2 / Math.Log(2));
        return 0.5 * (Erf(c * bt * (t + 0.5)) - Erf(c * bt * (t - 0.5)));
    }

    /// <summary>Error function (Abramowitz and Stegun 7.1.26, |error| &lt; 1.5e-7).</summary>
    internal static double Erf(double x)
    {
        var sign = Math.Sign(x);
        x = Math.Abs(x);
        var t = 1 / (1 + (0.3275911 * x));
        var y = 1 - ((((((((1.061405429 * t) - 1.453152027) * t) + 1.421413741) * t) - 0.284496736) * t) + 0.254829592) * t * Math.Exp(-x * x);
        return sign * y;
    }
}
