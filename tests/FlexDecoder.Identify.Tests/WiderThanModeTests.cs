using FlexDecoder.Dsp;
using FlexDecoder.Simulation;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// A trial decode of a narrow mode inside a wider signal proves only a part of it: the Carrier
/// detector finds the steady white tone of WEFAX, 1.3 kHz wide.
/// </summary>
public sealed class WiderThanModeTests
{
    private static readonly Harness Shared = new();

    private static Identification Run(string type, int seed)
    {
        var signal = SyntheticSignals.Make(type, 12, new Random(seed));
        var capture = Harness.Capture(signal, HfChannelProfile.Awgn, 10, seed + 1000);
        return Shared.Run(capture, signal.CentreHz)!;
    }

    [Fact]
    public void A_carrier_found_inside_WEFAX_does_not_make_it_a_carrier()
    {
        var result = Run("wefax", 1);
        Assert.Equal("wefax", result.Best?.Signature.Id);
        Assert.False(result.Candidates.Single(c => c.Signature.Id == "carrier").Probe?.Confirmed ?? false);
    }

    [Fact]
    public void A_bare_carrier_is_still_confirmed()
    {
        var result = Run("carrier", 1);
        Assert.Equal("carrier", result.Best?.Signature.Id);
        Assert.True(result.Confirmed);
    }
}
