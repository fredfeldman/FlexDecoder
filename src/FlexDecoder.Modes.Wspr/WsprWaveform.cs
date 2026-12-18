namespace FlexDecoder.Modes.Wspr;

/// <summary>WSPR transmissions for tests and the simulator: continuous-phase 4-FSK, 1.4648 Bd.</summary>
public static class WsprWaveform
{
    /// <summary>
    /// Complex baseband I/Q (interleaved) of the 162 symbols at <paramref name="rate"/>, tone 0 at
    /// <paramref name="baseHz"/>, drifting linearly by <paramref name="driftHzPerMinute"/>.
    /// </summary>
    public static float[] Generate(IReadOnlyList<int> tones, double rate, double baseHz, double phase = 0, double driftHzPerMinute = 0)
    {
        var sps = rate * WsprCodec.SymbolSeconds;
        var total = (int)Math.Round(tones.Count * sps);
        var iq = new float[2 * total];
        var mid = total / 2.0;
        for (var i = 0; i < total; i++)
        {
            var symbol = Math.Min(tones.Count - 1, (int)(i / sps));
            var drift = driftHzPerMinute / 60 * ((i - mid) / rate);
            var f = baseHz + drift + (tones[symbol] * WsprCodec.ToneSpacingHz);
            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
            phase += 2 * Math.PI * f / rate;
        }

        return iq;
    }
}
