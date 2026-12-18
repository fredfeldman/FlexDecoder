using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// Builds bootstrap waveforms exactly as A/321 §5 lays them out, and test frames around them:
/// the encoder the receiver is tested against.
/// </summary>
public static class BootstrapModulator
{
    /// <summary>
    /// The bootstrap for <paramref name="info"/>: <see cref="BootstrapInfo.SymbolCount"/> symbols of
    /// 3072 samples at 6.144 MS/s, interleaved I/Q, unit mean power. Symbols past the third carry 0.
    /// </summary>
    public static float[] Generate(BootstrapInfo info)
    {
        var count = info.SymbolCount;
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, Bootstrap.MaxSymbols);

        var sequences = Bootstrap.Sequences(info.MajorVersion, info.MinorVersion);
        var values = info.SymbolValues;
        var output = new float[count * Bootstrap.SymbolLength * 2];
        var absoluteShift = 0;
        for (var n = 0; n < count; n++)
        {
            if (n > 0)
            {
                var value = n - 1 < values.Count ? values[n - 1] : 0;
                absoluteShift = (absoluteShift + Bootstrap.RelativeShift(value)) % Bootstrap.FftSize; // §5.3.3
            }

            var a = SymbolA(sequences[n], n == count - 1, absoluteShift);
            var symbol = output.AsSpan(n * Bootstrap.SymbolLength * 2, Bootstrap.SymbolLength * 2);
            if (n == 0)
            {
                Cab(a, symbol);
            }
            else
            {
                Bca(a, symbol);
            }
        }

        return output;
    }

    /// <summary>
    /// A/321 §5.2.4 and §5.3.3: A_n(t) = Ã_n((t + M_n) mod 2048), Ã_n the IFFT of s_n (negated for
    /// the last symbol) scaled by 1/√(N_ZC − 1).
    /// </summary>
    private static Complex[] SymbolA(Complex[] s, bool last, int absoluteShift)
    {
        var buffer = new float[Bootstrap.FftSize * 2];
        var sign = last ? -1.0 : 1.0;
        for (var k = 0; k < Bootstrap.FftSize; k++)
        {
            // IFFT through the forward transform: ifft(x) = conj(fft(conj(x))).
            buffer[2 * k] = (float)(sign * s[k].Real);
            buffer[(2 * k) + 1] = (float)(-sign * s[k].Imaginary);
        }

        new Fft(Bootstrap.FftSize).Forward(buffer);
        var scale = 1 / Math.Sqrt(Bootstrap.ZcLength - 1);
        var a = new Complex[Bootstrap.FftSize];
        for (var t = 0; t < Bootstrap.FftSize; t++)
        {
            var u = (t + absoluteShift) % Bootstrap.FftSize;
            a[t] = new Complex(buffer[2 * u] * scale, -buffer[(2 * u) + 1] * scale);
        }

        return a;
    }

    /// <summary>A/321 §5.4.1: C = A(t + 1528), A, B = A(t − 1024)·e^(j2π fΔ t).</summary>
    private static void Cab(Complex[] a, Span<float> symbol)
    {
        for (var t = 0; t < Bootstrap.SymbolLength; t++)
        {
            var v = t < 520 ? a[t + 1528]
                : t < 2568 ? a[t - 520]
                : a[t - 1024] * Complex.FromPolarCoordinates(1, 2 * Math.PI * t / Bootstrap.FftSize);
            symbol[2 * t] = (float)v.Real;
            symbol[(2 * t) + 1] = (float)v.Imaginary;
        }
    }

    /// <summary>A/321 §5.4.2: B = A(t + 1528)·e^(−j2π fΔ (t − 520)), C = A(t + 1024), A.</summary>
    private static void Bca(Complex[] a, Span<float> symbol)
    {
        for (var t = 0; t < Bootstrap.SymbolLength; t++)
        {
            var v = t < 504 ? a[t + 1528] * Complex.FromPolarCoordinates(1, -2 * Math.PI * (t - 520) / Bootstrap.FftSize)
                : t < 1024 ? a[t + 1024]
                : a[t - 1024];
            symbol[2 * t] = (float)v.Real;
            symbol[(2 * t) + 1] = (float)v.Imaginary;
        }
    }

    /// <summary>
    /// Test frames at 6.144 MS/s: each a bootstrap followed by <paramref name="frameSeconds"/> less
    /// the bootstrap of random OFDM-like filler (independent QPSK on the 5.83 MHz a 6 MHz ATSC 3.0
    /// channel occupies), at the bootstrap's power. The filler stands in for the preamble and
    /// subframes, which are not generated.
    /// </summary>
    public static float[] Frames(IReadOnlyList<BootstrapInfo> frames, double frameSeconds, int seed)
    {
        var frameLength = (int)Math.Round(frameSeconds * Bootstrap.SampleRate);
        var random = new Random(seed);
        var output = new float[frames.Count * frameLength * 2];
        for (var f = 0; f < frames.Count; f++)
        {
            var bootstrap = Generate(frames[f]);
            var frame = output.AsSpan(f * frameLength * 2, frameLength * 2);
            bootstrap.AsSpan(0, Math.Min(bootstrap.Length, frame.Length)).CopyTo(frame);
            Filler(frame[Math.Min(bootstrap.Length, frame.Length)..], random);
        }

        return output;
    }

    /// <summary>Unit-power filler: random QPSK on the subcarriers within ±2.9 MHz of 2048-point blocks.</summary>
    public static void Filler(Span<float> output, Random random)
    {
        const int n = Bootstrap.FftSize;
        var used = (int)(2_916_000 / Bootstrap.SubcarrierSpacingHz);
        var scale = 1 / Math.Sqrt(4.0 * used); // 2·used subcarriers of power 2
        var fft = new Fft(n);
        var block = new float[2 * n];
        for (var start = 0; start < output.Length; start += 2 * n)
        {
            Array.Clear(block);
            for (var k = -used; k <= used; k++)
            {
                if (k == 0)
                {
                    continue;
                }

                var bin = (k + n) % n;
                block[2 * bin] = random.Next(2) == 0 ? 1 : -1;
                block[(2 * bin) + 1] = random.Next(2) == 0 ? 1 : -1;
            }

            fft.Forward(block);
            var count = Math.Min(2 * n, output.Length - start);
            for (var i = 0; i < count; i++)
            {
                output[start + i] = (float)(block[i] * scale);
            }
        }
    }
}
