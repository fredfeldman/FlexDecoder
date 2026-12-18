using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Core.Frequencies;

/// <summary>A station or channel worth knowing about: shown on the waterfall, used by the scanner and identifier.</summary>
/// <param name="FrequencyHz">Published frequency.</param>
/// <param name="ModeId">Mode heard there (an <see cref="IDecoderMode.Id"/>, or a mode with no decoder yet such as "wefax").</param>
/// <param name="Name">Station or channel name.</param>
/// <param name="SignalOffsetHz">Signal centre minus published frequency.</param>
/// <param name="BandwidthHz">Approximate occupied bandwidth.</param>
/// <param name="IsBookmark">Added by the user rather than bundled.</param>
/// <param name="LearnedFrom">Set when learned on the air rather than bundled: where from (an HFDL squitter, a message).</param>
/// <param name="Regions">The regions where the channel is used; null when it is used everywhere.</param>
public sealed record KnownFrequency(
    double FrequencyHz,
    string ModeId,
    string Name,
    ModeCategory Category,
    double SignalOffsetHz,
    double BandwidthHz,
    bool IsBookmark = false,
    string? LearnedFrom = null,
    IReadOnlyList<RadioRegion>? Regions = null)
{
    public double CentreHz => FrequencyHz + SignalOffsetHz;
}
