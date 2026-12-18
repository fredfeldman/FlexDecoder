using Xunit;

namespace FlexDecoder.Identify.Tests;

public sealed class NoiseFloorTests
{
    [Theory]
    [InlineData(1, 2000)]
    [InlineData(2, 1200)]
    [InlineData(3, 600)]
    [InlineData(4, 100)]
    [InlineData(5, 4000)]
    [InlineData(6, 10000)]
    public void A_band_of_bare_noise_is_not_taken_for_a_signal(int seed, double width)
    {
        const double rate = 48_000, centre = 4_230_000;
        var random = new Random(seed);
        var iq = new float[(int)(2 * 10 * rate)];
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] = (float)(0.003 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
        }

        var capture = new SignalCapture(iq, rate, centre, DateTimeOffset.UtcNow, "test");
        var id = new Harness().Identifier.Identify(capture, centre - 6000 - width / 2, centre - 6000 + width / 2);

        Assert.True(id.OnlyNoiseFloor, $"SNR {id.Features.SnrDb:0.0} dB");
        Assert.Null(id.Best);
    }
}
