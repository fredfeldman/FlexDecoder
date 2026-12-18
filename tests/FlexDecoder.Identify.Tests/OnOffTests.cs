using Xunit;
using static FlexDecoder.Identify.Tests.SymbolRateTests;

namespace FlexDecoder.Identify.Tests;

/// <summary>When the feature extractor takes a signal to be on, at low SNR.</summary>
public sealed class OnOffTests
{
    private static string Seen(SignalFeatures f) => $"duty {f.DutyCycle:0.00}, {f.Bursts} bursts, snr {f.SnrDb:0.0} dB, bw {f.BandwidthHz:0} Hz, burst {f.BurstSeconds:0.000} s every {f.BurstPeriodSeconds:0.000} s";

    [Theory]
    [InlineData(4, 3.0, 1)] // wide (2000 baud)
    [InlineData(4, 4.0, 2)]
    [InlineData(4, 6.0, 3)]
    [InlineData(64, 3.0, 4)] // 125 baud
    [InlineData(256, 3.0, 5)] // 31.25 baud, as PSK31
    public void A_weak_continuous_signal_is_on_all_the_time(int sps, double snrDb, int seed)
    {
        var f = FeatureExtractor.Measure(Psk8(0.35, snrDb, 6, seed, sps), Rate, 0, Math.Max(100, 0.7 * Rate / sps));
        Assert.True(f.DutyCycle >= 0.95, Seen(f));
        Assert.True(f.Bursts <= 2, Seen(f));
    }

    [Theory]
    [InlineData(4, 4.0, 1)]
    [InlineData(4, 6.0, 2)]
    [InlineData(4, 3.0, 4)]
    [InlineData(16, 4.0, 5)] // 500 baud
    [InlineData(64, 4.0, 3)] // 125 baud: averaged over 370 ms, which once made each burst 40 ms long at each end
    [InlineData(64, 4.0, 6)]
    [InlineData(64, 4.0, 7)]
    [InlineData(64, 3.0, 8)]
    [InlineData(64, 6.0, 9)]
    [InlineData(128, 4.0, 10)] // 62.5 baud
    [InlineData(128, 4.0, 11)]
    public void Weak_bursts_keep_their_timing(int sps, double snrDb, int seed)
    {
        // 0.5 s on, 1 s off, starting 0.25 s in: 4 whole bursts in 6 s.
        var f = FeatureExtractor.Measure(
            Psk8(0.35, snrDb, 6, seed, sps, i => (i - (0.25 * Rate)) is var t && t >= 0 && t % (1.5 * Rate) < 0.5 * Rate),
            Rate, 0, Math.Max(100, 0.7 * Rate / sps));
        // An edge scatters by a few frames at these levels (30 ms at 62.5 baud and 4 dB).
        Assert.True(f.DutyCycle is >= 0.30 and <= 0.37, Seen(f));
        Assert.True(f.Bursts == 4, Seen(f));
        Assert.True(f.BurstSeconds is >= 0.46 and <= 0.54, Seen(f));
        Assert.True(f.BurstPeriodSeconds is >= 1.46 and <= 1.54, Seen(f));
    }

    [Theory]
    [InlineData(1300.0, 1)]
    [InlineData(1300.0, 2)]
    [InlineData(100.0, 3)]
    [InlineData(100.0, 4)]
    public void Noise_alone_is_not_taken_for_a_continuous_signal(double halfWidthHz, int seed)
    {
        var f = FeatureExtractor.Measure(Psk8(0.35, -60, 6, seed), Rate, 0, halfWidthHz);
        Assert.True(f.DutyCycle <= 0.3, Seen(f));
    }
}
