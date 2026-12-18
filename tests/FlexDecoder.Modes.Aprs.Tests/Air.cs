using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Aprs.Tests;

/// <summary>Builds received I/Q: FM packets placed in time, a carrier offset, white noise.</summary>
internal static class Air
{
    public const double Rate = 24_000;

    /// <summary>Noise is quoted in this bandwidth: about the occupied bandwidth of 1200 bit/s AFSK on FM with 3 kHz deviation.</summary>
    public const double NoiseBandwidthHz = 16_000;

    /// <summary>Frames one after another with gaps, then a tail, as one stream.</summary>
    public static float[] Stream(IEnumerable<Ax25Frame> frames, double gapSeconds = 0.4, double spaceGainDb = 0, double deviationHz = AfskEncoder.DefaultDeviationHz, double rate = Rate)
    {
        var parts = new List<float[]>();
        var gap = new float[2 * (int)(gapSeconds * rate)];
        parts.Add(gap);
        foreach (var f in frames)
        {
            parts.Add(AfskEncoder.Encode(f, rate, preambleFlags: 32, deviationHz: deviationHz, spaceGainDb: spaceGainDb));
            parts.Add(gap);
        }

        return [.. parts.SelectMany(p => p)];
    }

    /// <summary>
    /// Shifts by <paramref name="offsetHz"/> and adds complex white noise so that the carrier
    /// (unit power while on) is <paramref name="cnrDb"/> over the noise in <see cref="NoiseBandwidthHz"/>.
    /// Where nothing is sent, only noise remains (what a receiver hears between packets).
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

    /// <summary>Runs a receiver over the stream in blocks; returns the frames that parsed.</summary>
    public static List<(Ax25Frame Frame, HdlcFrame Raw)> Receive(float[] iq, double rate = Rate, int block = 1000)
    {
        var receiver = new AfskReceiver(rate);
        var found = new List<HdlcFrame>();
        for (var i = 0; i < iq.Length; i += 2 * block)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2 * block, iq.Length - i)), found);
        }

        return [.. found.Select(f => (Ax25Frame.TryParse(f.Octets), f)).Where(p => p.Item1 is not null).Select(p => (p.Item1!, p.f))];
    }

    /// <summary>A handful of typical APRS packets (monitor form).</summary>
    public static readonly string[] Packets =
    [
        "N0CALL-9>APRS,WIDE1-1,WIDE2-1:!4903.50N/07201.75W-Test 001234",
        "W1KU-2>APDW16,W1MRA,N3LLO-3*:!4220.00N/07138.00W-PHG2020Northborough MA",
        "WB2OSZ-7>APK003::N2GH     :Hi, Dave!{001",
        "W1OEM-5>APWW11,EKONCT,WA1PLE-4*:;ELYME    *190116z4122.06N/07212.98W#145.03",
        "W1TG2>APU25N,UNCAN*:@091842z4256.20N/07049.42W_310/004g015t081r000p033P002h54b10001",
        "N0CALL>APZ123:>Net Control Center ~~~ ÿÿ stuffing test",
    ];

    public static Ax25Frame Frame(string monitor) => Ax25Frame.ParseMonitor(monitor);
}
