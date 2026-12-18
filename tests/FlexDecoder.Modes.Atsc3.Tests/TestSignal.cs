using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>Channel impairments for the tests: frequency offset, noise, rate change.</summary>
internal static class TestSignal
{
    /// <summary>Shifts interleaved I/Q by <paramref name="offsetHz"/>.</summary>
    public static float[] Shift(float[] iq, double offsetHz, double sampleRate)
    {
        var output = new float[iq.Length];
        for (var t = 0; t < iq.Length / 2; t++)
        {
            var phase = 2 * Math.PI * offsetHz * t / sampleRate;
            double c = Math.Cos(phase), s = Math.Sin(phase);
            output[2 * t] = (float)((iq[2 * t] * c) - (iq[(2 * t) + 1] * s));
            output[(2 * t) + 1] = (float)((iq[2 * t] * s) + (iq[(2 * t) + 1] * c));
        }

        return output;
    }

    /// <summary>Adds complex white noise for an SNR in the whole sampled band, against unit signal power.</summary>
    public static float[] AddNoise(float[] iq, double snrDb, int seed)
    {
        var random = new Random(seed);
        var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) / 2);
        var output = new float[iq.Length];
        for (var i = 0; i < iq.Length; i++)
        {
            output[i] = iq[i] + (float)(sigma * Gaussian(random));
        }

        return output;
    }

    /// <summary>Noise alone, unit power.</summary>
    public static float[] Noise(int pairs, int seed) => AddNoise(new float[2 * pairs], 0, seed);

    /// <summary>Resamples from 6.144 MS/s to <paramref name="rate"/> (which must be a simple ratio of it).</summary>
    public static float[] Resample(float[] iq, double rate)
    {
        var (up, down) = Atsc3ChannelDecoder.Ratio(rate / Bootstrap.SampleRate);
        return new RationalResampler(up, down, Bootstrap.SampleRate, 2_950_000).Process(iq);
    }

    /// <summary>Resamples from <paramref name="from"/> to <paramref name="to"/>, keeping ±3 MHz.</summary>
    public static float[] Resample(float[] iq, double from, double to)
    {
        if (Math.Abs(from - to) < 1)
        {
            return iq;
        }

        var (up, down) = Atsc3ChannelDecoder.Ratio(to / from);
        return new RationalResampler(up, down, from, Math.Min(3_000_000, 0.49 * Math.Min(from, to))).Process(iq);
    }

    /// <summary>
    /// ATSC 3.0 frames with real preambles at the post-bootstrap rate (6.912 MS/s for bsr 2), one
    /// every <paramref name="frameSeconds"/>, OFDM-like filler between them.
    /// </summary>
    public static float[] PreambleFrames(IReadOnlyList<(BootstrapInfo Info, L1Basic Basic, L1Detail Detail)> frames, double frameSeconds, int seed)
    {
        var rate = frames[0].Info.PostBootstrapSampleRateHz!.Value;
        var frameLength = (int)Math.Round(frameSeconds * rate);
        var output = new float[frames.Count * frameLength * 2];
        var random = new Random(seed);
        for (var f = 0; f < frames.Count; f++)
        {
            var (samples, _) = PreambleModulator.Frame(frames[f].Info, frames[f].Basic, frames[f].Detail, seed + f);
            var frame = output.AsSpan(f * frameLength * 2, frameLength * 2);
            var n = Math.Min(samples.Length, frameLength);
            for (var i = 0; i < n; i++)
            {
                frame[2 * i] = (float)samples[i].Real;
                frame[(2 * i) + 1] = (float)samples[i].Imaginary;
            }

            BootstrapModulator.Filler(frame[(2 * n)..], random);
        }

        return output;
    }

    private static double Gaussian(Random random)
    {
        var u = 1 - random.NextDouble();
        var v = random.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v);
    }
}
