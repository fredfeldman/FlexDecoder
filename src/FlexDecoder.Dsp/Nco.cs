namespace FlexDecoder.Dsp;

/// <summary>
/// Numerically controlled oscillator for frequency shifting I/Q. Keeps its phase between
/// calls, so a stream processed in blocks is shifted exactly as if processed in one go.
/// </summary>
public sealed class Nco
{
    private readonly double _phaseIncrement;
    private double _phase;

    /// <param name="frequencyHz">Frequency of the oscillator; positive shifts a signal down when mixing with <see cref="MixDown"/>.</param>
    /// <param name="sampleRate">Sample rate of the stream, Hz.</param>
    public Nco(double frequencyHz, double sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        FrequencyHz = frequencyHz;
        _phaseIncrement = 2 * Math.PI * frequencyHz / sampleRate;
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

        var phase = _phase;
        for (var i = 0; i + 1 < input.Length; i += 2)
        {
            var c = Math.Cos(phase);
            var s = Math.Sin(phase);
            var re = input[i];
            var im = input[i + 1];

            // (re + j·im) · (c − j·s)
            output[i] = (float)((re * c) + (im * s));
            output[i + 1] = (float)((im * c) - (re * s));

            phase += _phaseIncrement;
            if (phase > Math.PI)
            {
                phase -= 2 * Math.PI;
            }
            else if (phase < -Math.PI)
            {
                phase += 2 * Math.PI;
            }
        }

        _phase = phase;
    }
}
