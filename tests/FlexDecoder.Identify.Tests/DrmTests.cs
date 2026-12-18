using FlexDecoder.Dsp;
using FlexDecoder.Simulation;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// DRM 10 dB in 3 kHz is a plateau only 3–6 dB over the noise across 9.6 kHz: too weak bin by bin
/// for the detector's threshold, and in a fade weaker still in-band.
/// </summary>
public sealed class DrmTests
{
    private static readonly Harness Shared = new();

    [Theory]
    [InlineData("Awgn", 1)]
    [InlineData("Awgn", 2)]
    [InlineData("Moderate", 1)]
    [InlineData("Moderate", 2)]
    public void Weak_DRM_is_detected_whole_and_identified(string profileName, int seed)
    {
        var profile = profileName == "Awgn" ? HfChannelProfile.Awgn : HfChannelProfile.Moderate;
        var signal = SyntheticSignals.Make("drm", 12, new Random(seed));
        var capture = Harness.Capture(signal, profile, 10, seed + 1000);

        var region = Assert.Single(Shared.Identifier.Detect(capture), r => r.LowHz <= signal.CentreHz && r.HighHz >= signal.CentreHz);
        Assert.InRange(region.WidthHz, 9000, 13000);

        var result = Shared.Run(capture, signal.CentreHz);
        Assert.Equal("drm", result?.Best?.Signature.Id);
    }
}
