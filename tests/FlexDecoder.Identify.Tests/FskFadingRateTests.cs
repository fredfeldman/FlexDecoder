using FlexDecoder.Dsp;
using FlexDecoder.Simulation;
using Xunit;

namespace FlexDecoder.Identify.Tests;

public sealed class FskFadingRateTests
{
    /// <summary>
    /// In selective fading (two paths 1 ms apart: a notch every kHz) one FSK tone at a time drops
    /// into the noise, and the frequency changes' line used to land on the text's character rate
    /// (26.7 Hz) or beside the clock (186.7 Hz for 200 Bd). The crossings between the two tones keep
    /// the clock: twice the baud for these 1.5-stop-bit signals.
    /// </summary>
    [Theory]
    [InlineData("fsk100", "Moderate", 10, 1, 200)]
    [InlineData("fsk200", "Moderate", 20, 1, 400)]
    [InlineData("fsk200", "Moderate", 20, 2, 400)]
    [InlineData("fsk200", "Moderate", 10, 2, 400)]
    [InlineData("rtty50", "AWGN", 10, 1, 100)]
    [InlineData("rtty45", "Moderate", 10, 1, 90.9)]
    public void The_FSK_clock_line_survives_fading(string type, string profile, double snrDb, int seed, double clockHz)
    {
        var signal = SyntheticSignals.Make(type, 12, new Random(seed));
        var capture = Harness.Capture(signal, HfChannelProfile.All.Single(p => p.Name == profile), snrDb, seed + 1000);
        var result = new Harness().Run(capture, signal.CentreHz, probe: false)!;

        var line = result.Features.FrequencyRate!;
        Assert.InRange(line.Value, clockHz - 1, clockHz + 1);
        Assert.True(line.Clear);
        Assert.Equal(type, result.Best?.Signature.Id);
    }

    /// <summary>
    /// In a deep fade at 10 dB the averaged spectrum of an 850 Hz-shift FSK signal shows two humps
    /// (each tone spread by its keying) with only a dip between, and the detector used to return each
    /// tone as a signal of its own: the identifier then saw one keyed tone and no shift.
    /// </summary>
    [Theory]
    [InlineData("fsk100", 2)]
    [InlineData("fsk200", 1)]
    public void A_deeply_faded_FSK_signal_is_detected_as_one(string type, int seed)
    {
        var signal = SyntheticSignals.Make(type, 12, new Random(seed));
        var capture = Harness.Capture(signal, HfChannelProfile.Moderate, 10, seed + 1000);
        var harness = new Harness();

        var region = Assert.Single(harness.Identifier.Detect(capture), r => r.LowHz - 100 <= signal.CentreHz && r.HighHz + 100 >= signal.CentreHz);
        Assert.InRange(region.WidthHz, 900, 1800);
        var result = harness.Identifier.Identify(capture, region.LowHz, region.HighHz, probe: false);
        Assert.Equal(2, result.Features.FrequencyLevels);
        Assert.Equal(type, result.Best?.Signature.Id);
    }
}
