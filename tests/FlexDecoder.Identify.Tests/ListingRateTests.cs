using FlexDecoder.Dsp;
using FlexDecoder.Simulation;
using Xunit;

namespace FlexDecoder.Identify.Tests;

public sealed class ListingRateTests
{
    /// <summary>
    /// RTTY 50 Bd with 1.5 stop bits shows its clock line at 100 Bd, which FSK 100 Bd also lists, and
    /// both are RTTY-mode signatures, so a DWD listing used to fit both. When the trial decode only locks
    /// (no speed reported) the credit went to whichever ranked first. The listing's "50 Bd" decides.
    /// </summary>
    [Theory]
    [InlineData(8, 1001, 20)]
    [InlineData(20, 1001, 55)]
    [InlineData(8, 1003, 20)]
    public void A_station_listed_at_50_Bd_is_RTTY_50_not_FSK_100(int seconds, int seed, double snrDb)
    {
        var signal = SyntheticSignals.Make("rtty50", seconds, new Random(1));
        var capture = Harness.Capture(signal, HfChannelProfile.Awgn, snrDb, seed);
        var result = new Harness().Run(capture, signal.CentreHz)!;

        Assert.Equal("rtty50", result.Best?.Signature.Id);
        var fsk100 = result.Candidates.Single(c => c.Signature.Id == "fsk100");
        Assert.Equal(0.8, fsk100.Checks.Single(c => c.Feature == "Frequency").Fit);
    }
}
