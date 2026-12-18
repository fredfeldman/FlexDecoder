using FlexDecoder.Signal;

namespace FlexDecoder.Engine;

/// <summary>What frequencies a stream covers right now.</summary>
/// <param name="Kind">Complex I/Q covers centre ± rate/2; real audio covers centre (the USB dial) to centre + rate/2.</param>
/// <param name="SampleRate">Samples (or pairs) per second.</param>
/// <param name="CenterFrequencyHz">I/Q centre, or USB dial for audio.</param>
public readonly record struct StreamTuning(SampleKind Kind, double SampleRate, double CenterFrequencyHz)
{
    /// <summary>Fraction of the Nyquist band treated as usable: the radio's own filters roll off at the edges.</summary>
    public const double UsableFraction = 0.95;

    public bool IsKnown => SampleRate > 0 && CenterFrequencyHz > 0;

    public double LowHz => Kind == SampleKind.Complex
        ? CenterFrequencyHz - (SampleRate / 2 * UsableFraction)
        : CenterFrequencyHz + 100;

    public double HighHz => Kind == SampleKind.Complex
        ? CenterFrequencyHz + (SampleRate / 2 * UsableFraction)
        : CenterFrequencyHz + (SampleRate / 2 * UsableFraction);

    /// <summary>Whether the band [<paramref name="lowHz"/>, <paramref name="highHz"/>] fits inside the stream.</summary>
    public bool Covers(double lowHz, double highHz) => IsKnown && lowHz >= LowHz && highHz <= HighHz;
}
