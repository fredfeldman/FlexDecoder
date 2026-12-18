using System.Numerics;

namespace FlexDecoder.Dsp;

/// <summary>
/// An HF channel model: two independently fading paths with a delay between them, each with a
/// Gaussian Doppler spectrum (Watterson; ITU-R F.1487 / F.520 test conditions), or a plain
/// non-fading path.
/// </summary>
/// <param name="DelayMs">Second path's delay after the first.</param>
/// <param name="DopplerSpreadHz">Frequency spread of each path: twice the standard deviation of its Gaussian Doppler spectrum.</param>
public sealed record HfChannelProfile(string Name, double DelayMs, double DopplerSpreadHz)
{
    /// <summary>No fading, no multipath: noise only.</summary>
    public static HfChannelProfile Awgn { get; } = new("AWGN", 0, 0);

    /// <summary>ITU-R F.1487 mid-latitude quiet: 0.5 ms, 0.1 Hz.</summary>
    public static HfChannelProfile Good { get; } = new("Good", 0.5, 0.1);

    /// <summary>ITU-R F.1487 mid-latitude moderate: 1 ms, 0.5 Hz.</summary>
    public static HfChannelProfile Moderate { get; } = new("Moderate", 1, 0.5);

    /// <summary>ITU-R F.1487 mid-latitude disturbed: 2 ms, 1 Hz.</summary>
    public static HfChannelProfile Poor { get; } = new("Poor", 2, 1);

    /// <summary>Flutter: 0.5 ms, 10 Hz.</summary>
    public static HfChannelProfile Flutter { get; } = new("Flutter", 0.5, 10);

    /// <summary>One Rayleigh-fading path (no multipath), 1 Hz spread: fading without intersymbol interference.</summary>
    public static HfChannelProfile Flat { get; } = new("Flat", 0, 1);

    public static IReadOnlyList<HfChannelProfile> All { get; } = [Awgn, Good, Moderate, Poor, Flutter, Flat];

    public bool Fading => DopplerSpreadHz > 0;

    public static HfChannelProfile Parse(string name) =>
        All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown channel '{name}'; use {string.Join(", ", All.Select(p => p.Name))}.", nameof(name));
}

/// <summary>
/// Passes complex baseband through an <see cref="HfChannelProfile"/>, adds a carrier offset and
/// white Gaussian noise for a given SNR, the way a receiver's channel would see it.
/// </summary>
public static class HfChannelSimulator
{
    /// <summary>Sinusoids per path; enough for a Rayleigh envelope and a Gaussian-shaped spectrum.</summary>
    private const int Sinusoids = 32;

    /// <summary>Mean power of interleaved I/Q (|x|² averaged over samples).</summary>
    public static double MeanPower(ReadOnlySpan<float> iq)
    {
        var sum = 0.0;
        for (var i = 0; i < iq.Length; i++)
        {
            sum += (double)iq[i] * iq[i];
        }

        return sum / Math.Max(1, iq.Length / 2);
    }

    /// <summary>
    /// The signal through the fading paths (mean gain 1), frequency-shifted by
    /// <paramref name="offsetHz"/>, placed after <paramref name="leadSamples"/> of silence and
    /// followed by <paramref name="tailSamples"/>, with white noise added over everything.
    /// </summary>
    /// <param name="signalPower">The signal's mean power before fading (see <see cref="MeanPower"/>).</param>
    /// <param name="snrDb">Signal over noise in <paramref name="noiseBandwidthHz"/>.</param>
    /// <param name="noiseBandwidthHz">Bandwidth the SNR is quoted in (3 kHz for HF modems); the noise itself fills the whole sample rate.</param>
    public static float[] Apply(
        ReadOnlySpan<float> signal,
        double sampleRate,
        HfChannelProfile profile,
        double signalPower,
        double snrDb,
        double offsetHz,
        int leadSamples,
        int tailSamples,
        Random random,
        double noiseBandwidthHz = 3000)
    {
        var n = signal.Length / 2;
        var total = leadSamples + n + tailSamples;
        var output = new float[total * 2];

        var delay = (int)Math.Round(profile.DelayMs * 1e-3 * sampleRate);
        var path1 = profile.Fading ? new FadingTap(profile.DopplerSpreadHz, random) : null;
        var path2 = profile.Fading ? new FadingTap(profile.DopplerSpreadHz, random) : null;
        var phase0 = random.NextDouble() * 2 * Math.PI;

        for (var i = 0; i < n + delay; i++)
        {
            var t = i / sampleRate;
            var v = Complex.Zero;
            if (profile.Fading)
            {
                // Equal mean power in the two paths, mean total gain 1.
                if (i < n)
                {
                    v += new Complex(signal[2 * i], signal[(2 * i) + 1]) * path1!.Gain(t) * Math.Sqrt(0.5);
                }

                if (i >= delay && i - delay < n)
                {
                    var j = i - delay;
                    v += new Complex(signal[2 * j], signal[(2 * j) + 1]) * path2!.Gain(t) * Math.Sqrt(0.5);
                }
            }
            else if (i < n)
            {
                v = new Complex(signal[2 * i], signal[(2 * i) + 1]);
            }

            v *= Complex.FromPolarCoordinates(1, phase0 + (2 * Math.PI * offsetHz * t));
            var at = leadSamples + i;
            if (at < total)
            {
                output[2 * at] = (float)v.Real;
                output[(2 * at) + 1] = (float)v.Imaginary;
            }
        }

        // N0 from the SNR in the quoted bandwidth; complex noise power over the sample rate is N0·fs.
        var n0 = signalPower / (Math.Pow(10, snrDb / 10) * noiseBandwidthHz);
        var sigma = Math.Sqrt(n0 * sampleRate / 2);
        for (var i = 0; i < output.Length; i++)
        {
            output[i] += (float)(sigma * Gaussian(random));
        }

        return output;
    }

    /// <summary>
    /// The signal as sent by a transmitter whose clock runs <paramref name="ppm"/> parts per
    /// million fast against the receiver's (positive: symbols arrive early, the burst is shorter).
    /// Cubic (Catmull-Rom) interpolation, which is plenty for a signal well inside its band.
    /// </summary>
    public static float[] ClockOffset(ReadOnlySpan<float> signal, double ppm)
    {
        var n = signal.Length / 2;
        var ratio = 1 + (ppm * 1e-6);
        var m = (int)Math.Floor((n - 1) / ratio);
        var output = new float[m * 2];
        var x = new Complex[n];
        for (var i = 0; i < n; i++)
        {
            x[i] = new Complex(signal[2 * i], signal[(2 * i) + 1]);
        }

        Complex At(int i) => i >= 0 && i < n ? x[i] : Complex.Zero;
        for (var k = 0; k < m; k++)
        {
            var t = k * ratio;
            var i = (int)Math.Floor(t);
            var f = t - i;
            var (p0, p1, p2, p3) = (At(i - 1), At(i), At(i + 1), At(i + 2));
            var v = p1 + (0.5 * f * (p2 - p0 + (f * ((2 * p0) - (5 * p1) + (4 * p2) - p3 + (f * ((3 * (p1 - p2)) + p3 - p0))))));
            output[2 * k] = (float)v.Real;
            output[(2 * k) + 1] = (float)v.Imaginary;
        }

        return output;
    }

    public static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>A Rayleigh-fading tap: a sum of sinusoids with Gaussian-distributed Doppler shifts, mean power 1.</summary>
    private sealed class FadingTap
    {
        private readonly double[] _frequency = new double[Sinusoids];
        private readonly double[] _phase = new double[Sinusoids];

        public FadingTap(double spreadHz, Random random)
        {
            var sd = spreadHz / 2;
            for (var k = 0; k < Sinusoids; k++)
            {
                _frequency[k] = sd * Gaussian(random);
                _phase[k] = random.NextDouble() * 2 * Math.PI;
            }
        }

        public Complex Gain(double t)
        {
            var g = Complex.Zero;
            for (var k = 0; k < Sinusoids; k++)
            {
                g += Complex.FromPolarCoordinates(1, _phase[k] + (2 * Math.PI * _frequency[k] * t));
            }

            return g / Math.Sqrt(Sinusoids);
        }
    }
}
