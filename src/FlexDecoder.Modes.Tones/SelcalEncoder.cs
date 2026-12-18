namespace FlexDecoder.Modes.Tones;

/// <summary>Generates SELCAL calls as channel baseband, for tests and the simulator.</summary>
public static class SelcalEncoder
{
    /// <summary>
    /// A call as complex baseband centred on <paramref name="centreHz"/> of USB audio (the
    /// decoder's channel centre is <see cref="SelcalMode.AudioCentreHz"/>): two pulses of two tones,
    /// each tone of amplitude <paramref name="amplitude"/>, with <paramref name="leadSeconds"/> of
    /// silence before and <paramref name="tailSeconds"/> after.
    /// </summary>
    /// <param name="mistuneHz">Added to every tone, as a receiver tuned off the channel would hear it.</param>
    /// <param name="secondLevel">Amplitude of each pulse's second tone relative to the first.</param>
    public static float[] Call(
        string code,
        double sampleRate,
        double centreHz = SelcalMode.AudioCentreHz,
        double pulseSeconds = Selcal.PulseSeconds,
        double gapSeconds = Selcal.GapSeconds,
        double secondPulseSeconds = -1,
        double amplitude = 0.5,
        double mistuneHz = 0,
        double secondLevel = 1,
        double leadSeconds = 0.5,
        double tailSeconds = 0.5,
        int rampSamples = 0)
    {
        if (!Selcal.TryParse(code, out var tones))
        {
            throw new ArgumentException($"Not a SELCAL code: {code}", nameof(code));
        }

        if (secondPulseSeconds < 0)
        {
            secondPulseSeconds = pulseSeconds;
        }

        var lead = (int)Math.Round(leadSeconds * sampleRate);
        var p1 = (int)Math.Round(pulseSeconds * sampleRate);
        var gap = (int)Math.Round(gapSeconds * sampleRate);
        var p2 = (int)Math.Round(secondPulseSeconds * sampleRate);
        var tail = (int)Math.Round(tailSeconds * sampleRate);
        var iq = new float[2 * (lead + p1 + gap + p2 + tail)];
        Pulse(iq, lead, p1, tones[0], tones[1]);
        Pulse(iq, lead + p1 + gap, p2, tones[2], tones[3]);
        return iq;

        void Pulse(float[] buffer, int start, int length, int a, int b)
        {
            var fa = Selcal.FrequenciesHz[a] + mistuneHz - centreHz;
            var fb = Selcal.FrequenciesHz[b] + mistuneHz - centreHz;
            for (var i = 0; i < length; i++)
            {
                var ramp = rampSamples <= 0 ? 1 : Math.Min(1, Math.Min(i, length - 1 - i) / (double)rampSamples);
                var t = i / sampleRate;
                var pa = 2 * Math.PI * fa * t;
                var pb = 2 * Math.PI * fb * t;
                var n = start + i;
                buffer[2 * n] += (float)(ramp * amplitude * (Math.Cos(pa) + (secondLevel * Math.Cos(pb))));
                buffer[(2 * n) + 1] += (float)(ramp * amplitude * (Math.Sin(pa) + (secondLevel * Math.Sin(pb))));
            }
        }
    }
}
