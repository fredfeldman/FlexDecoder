namespace FlexDecoder.Modes.Wefax;

/// <summary>
/// HF weather fax as transmitted: an FM sub-carrier, 1500 Hz black to 2300 Hz white with the
/// USB dial 1.9 kHz below the assigned frequency, so black and white sit 400 Hz either side of
/// the assigned (published) frequency.
/// </summary>
public static class WefaxSignal
{
    /// <summary>Black, relative to the assigned frequency.</summary>
    public const double BlackHz = -400;

    /// <summary>White, relative to the assigned frequency.</summary>
    public const double WhiteHz = 400;

    /// <summary>Start tone for IOC 576 (black/white alternation rate).</summary>
    public const double StartTone576Hz = 300;

    /// <summary>Start tone for IOC 288.</summary>
    public const double StartTone288Hz = 675;

    public const double StopToneHz = 450;

    public static readonly IReadOnlyList<int> LinesPerMinute = [60, 90, 120, 240];

    /// <summary>Pixels per line for an index of cooperation: π × IOC (1809 for IOC 576, 904 for IOC 288).</summary>
    public static int PixelsPerLine(int ioc) => (int)Math.Floor(Math.PI * ioc);

    /// <summary>Luminance 0 (black) – 1 (white) for a frequency relative to the assigned one.</summary>
    public static double Luminance(double hz) => Math.Clamp((hz - BlackHz) / (WhiteHz - BlackHz), 0, 1);

    public static double Frequency(double luminance) => BlackHz + (luminance * (WhiteHz - BlackHz));

    /// <summary>
    /// A phasing line: black, with a white pulse of 5 % of the line centred on the line start
    /// (2.5 % at each end of the line).
    /// </summary>
    public static double PhasingLuminance(double positionInLine) => positionInLine < 0.025 || positionInLine >= 0.975 ? 1 : 0;
}

/// <summary>Builds a complete WEFAX transmission as complex baseband (for tests and the scanner).</summary>
public static class WefaxEncoder
{
    /// <param name="lines">Image rows, each <see cref="WefaxSignal.PixelsPerLine"/> wide, 0 black – 255 white.</param>
    /// <param name="clockPpm">The transmitter's line period error, parts per million (slant).</param>
    /// <param name="offsetHz">Tuning error: the whole signal is moved by this much.</param>
    public static float[] Encode(
        IReadOnlyList<byte[]> lines,
        double sampleRate,
        int lpm = 120,
        int ioc = 576,
        bool startTone = true,
        double phasingSeconds = 30,
        bool stopTone = true,
        double clockPpm = 0,
        double offsetHz = 0,
        double leadSeconds = 2,
        double tailSeconds = 2)
    {
        var lineSamples = sampleRate * 60.0 / lpm * (1 + (clockPpm * 1e-6));
        var lum = new List<float>();

        void Constant(double seconds, double value)
        {
            for (var i = 0; i < (int)(seconds * sampleRate); i++)
            {
                lum.Add((float)value);
            }
        }

        void Tone(double hz, double seconds)
        {
            for (var i = 0; i < (int)(seconds * sampleRate); i++)
            {
                lum.Add(((i * hz / sampleRate) % 1) < 0.5 ? 1f : 0f);
            }
        }

        Constant(leadSeconds, 0);
        if (startTone)
        {
            Tone(ioc == 288 ? WefaxSignal.StartTone288Hz : WefaxSignal.StartTone576Hz, 5);
        }

        // Line starts fall on exact multiples of the line period from here.
        var origin = lum.Count;
        var phasingLines = (int)Math.Round(phasingSeconds * lpm / 60.0);
        var total = phasingLines + lines.Count;
        for (var n = origin; n < origin + (long)Math.Round(total * lineSamples); n++)
        {
            var t = (n - origin) / lineSamples;
            var line = (int)Math.Floor(t);
            var pos = t - line;
            if (line < phasingLines)
            {
                lum.Add((float)WefaxSignal.PhasingLuminance(pos));
            }
            else
            {
                var row = lines[line - phasingLines];
                lum.Add(row[Math.Min(row.Length - 1, (int)(pos * row.Length))] / 255f);
            }
        }

        if (stopTone)
        {
            Tone(WefaxSignal.StopToneHz, 5);
            Constant(10, 0);
        }

        Constant(tailSeconds, 0);

        var iq = new float[lum.Count * 2];
        var phase = 0.0;
        for (var i = 0; i < lum.Count; i++)
        {
            phase += 2 * Math.PI * (WefaxSignal.Frequency(lum[i]) + offsetHz) / sampleRate;
            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }
}
