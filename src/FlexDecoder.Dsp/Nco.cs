using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace FlexDecoder.Dsp;

/// <summary>
/// Numerically controlled oscillator for frequency shifting I/Q. Keeps its phase between
/// calls, so a stream processed in blocks is shifted exactly as if processed in one go.
/// </summary>
public sealed class Nco
{
    /// <summary>Samples turned from one exact phase: long enough to make its cost small, short enough for float.</summary>
    private const int Run = 256;

    private readonly double _phaseIncrement;
    private double _phase;

    // The turn of each sample from the first of a run, every value twice, for I and for Q.
    private readonly float[] _cos = new float[2 * Run];
    private readonly float[] _sin = new float[2 * Run];

    /// <param name="frequencyHz">Frequency of the oscillator; positive shifts a signal down when mixing with <see cref="MixDown"/>.</param>
    /// <param name="sampleRate">Sample rate of the stream, Hz.</param>
    public Nco(double frequencyHz, double sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        FrequencyHz = frequencyHz;
        _phaseIncrement = 2 * Math.PI * frequencyHz / sampleRate;
        for (var i = 0; i < Run; i++)
        {
            var (s, c) = Math.SinCos(_phaseIncrement * i);
            _cos[2 * i] = _cos[(2 * i) + 1] = (float)c;
            _sin[2 * i] = _sin[(2 * i) + 1] = (float)s;
        }
    }

    public double FrequencyHz { get; }

    /// <summary>
    /// Multiplies interleaved I/Q by e^(−jωn), moving a signal at <see cref="FrequencyHz"/> to 0 Hz.
    /// <paramref name="output"/> may be the same buffer as <paramref name="input"/>.
    /// </summary>
    public void MixDown(ReadOnlySpan<float> input, Span<float> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output is shorter than input.", nameof(output));
        }

        if (input.Length % 2 != 0)
        {
            throw new ArgumentException("Interleaved I/Q must have an even number of values.", nameof(input));
        }

        for (var at = 0; at < input.Length; at += 2 * Run)
        {
            var length = Math.Min(2 * Run, input.Length - at);
            var (s, c) = Math.SinCos(_phase);
            Turn(input.Slice(at, length), output.Slice(at, length), (float)c, (float)s);
            _phase = Math.IEEERemainder(_phase + (_phaseIncrement * (length / 2)), 2 * Math.PI);
        }
    }

    /// <summary>(re + j·im) · (c − j·s) for each pair, with c and s those of the first turned on by the table.</summary>
    private void Turn(ReadOnlySpan<float> input, Span<float> output, float cos, float sin)
    {
        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var x = MemoryMarshal.Cast<float, Vector256<float>>(input);
            var y = MemoryMarshal.Cast<float, Vector256<float>>(output);
            var tableCos = MemoryMarshal.Cast<float, Vector256<float>>(_cos);
            var tableSin = MemoryMarshal.Cast<float, Vector256<float>>(_sin);
            var sign = Vector256.Create(1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f);
            var swap = Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6);
            for (var k = 0; k < x.Length; k++)
            {
                var c = (tableCos[k] * cos) - (tableSin[k] * sin);
                var s = ((tableSin[k] * cos) + (tableCos[k] * sin)) * sign;
                var v = x[k];
                y[k] = (v * c) + (Vector256.Shuffle(v, swap) * s);
            }

            i = x.Length * Vector256<float>.Count;
        }

        for (; i < input.Length; i += 2)
        {
            var c = (_cos[i] * cos) - (_sin[i] * sin);
            var s = (_sin[i] * cos) + (_cos[i] * sin);
            var re = input[i];
            var im = input[i + 1];
            output[i] = (re * c) + (im * s);
            output[i + 1] = (im * c) - (re * s);
        }
    }
}
