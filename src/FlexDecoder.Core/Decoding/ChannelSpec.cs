namespace FlexDecoder.Core.Decoding;

/// <summary>
/// What a mode needs cut out of a wideband stream. Channels are always given by their
/// <b>published</b> frequency (the one in station lists); <see cref="SignalOffsetHz"/> says where
/// the signal's centre lies relative to it, e.g. +1440 Hz for HFDL (published = USB dial),
/// 0 for NAVTEX, DSC and WEFAX (published = assigned centre frequency).
/// </summary>
/// <param name="SignalOffsetHz">Signal centre minus published frequency, Hz.</param>
/// <param name="PassbandHalfWidthHz">One-sided bandwidth to keep around the signal centre, Hz.</param>
/// <param name="TargetRate">Baseband rate aimed for, samples per second; the actual rate is an integer division of the stream's.</param>
public sealed record ChannelSpec(double SignalOffsetHz, double PassbandHalfWidthHz, double TargetRate)
{
    /// <summary>Signal centre for a channel published at <paramref name="publishedHz"/>.</summary>
    public double CentreHz(double publishedHz) => publishedHz + SignalOffsetHz;

    /// <summary>Lowest frequency the channel occupies.</summary>
    public double LowHz(double publishedHz) => CentreHz(publishedHz) - PassbandHalfWidthHz;

    /// <summary>Highest frequency the channel occupies.</summary>
    public double HighHz(double publishedHz) => CentreHz(publishedHz) + PassbandHalfWidthHz;
}
