namespace FlexDecoder.Signal;

/// <summary>Whether a source delivers real samples (audio) or complex I/Q.</summary>
public enum SampleKind
{
    Real,
    Complex,
}

/// <summary>
/// A run of samples from a source. For <see cref="SampleKind.Complex"/> the buffer holds
/// interleaved I, Q pairs, so <see cref="SampleCount"/> is half its length.
/// </summary>
/// <param name="Samples">Sample data, normalised to roughly ±1.0 full scale.</param>
/// <param name="Kind">Real or complex (interleaved I/Q).</param>
/// <param name="SampleRate">Samples (or I/Q pairs) per second.</param>
/// <param name="CenterFrequencyHz">I/Q centre frequency, or the USB dial frequency for audio.</param>
/// <param name="ReceivedAt">When the block arrived.</param>
public sealed record SampleBlock(
    float[] Samples,
    SampleKind Kind,
    double SampleRate,
    double CenterFrequencyHz,
    DateTimeOffset ReceivedAt)
{
    public int SampleCount => Kind == SampleKind.Complex ? Samples.Length / 2 : Samples.Length;
}
