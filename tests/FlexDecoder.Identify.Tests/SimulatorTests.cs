using FlexDecoder.Simulation;
using Xunit;

namespace FlexDecoder.Identify.Tests;

public sealed class SimulatorTests
{
    [Fact]
    public async Task The_simulated_band_holds_its_signals_where_and_as_strong_as_asked()
    {
        const double centre = 4_230_000, rate = 48_000;
        SimulatedSignal[] signals =
        [
            new("carrier", 4_215_000, 20, "AWGN"),
            new("rtty50", 4_240_000, 20, "AWGN"),
            new("carrier", 4_250_000, 10, "AWGN", Enabled: false),
            new("psk31", 4_300_000, 20, "AWGN"), // outside the stream
        ];
        await using var source = new SimulatorSource(centre, rate, signals, seed: 7);
        await source.StartAsync();
        var blocks = new List<float>();
        while (blocks.Count < 2 * (int)(12 * rate))
        {
            var block = await source.Samples.ReadAsync();
            blocks.AddRange(block.Samples);
        }

        await source.StopAsync();
        Assert.Equal([true, true, false, false], source.Rendered.Select(r => r.Placed));
        Assert.Contains("outside", source.Rendered[3].Problem);

        var harness = new Harness();
        var capture = new SignalCapture([.. blocks], rate, centre, DateTimeOffset.UtcNow, "Simulator");
        var found = harness.Identifier.Detect(capture);
        Assert.Contains(found, d => d.LowHz <= 4_215_000 && d.HighHz >= 4_215_000);
        var rtty = Assert.Single(found, d => d.LowHz <= 4_240_000 && d.HighHz >= 4_240_000);
        Assert.DoesNotContain(found, d => d.LowHz <= 4_250_000 && d.HighHz >= 4_250_000);

        var id = harness.Identifier.Identify(capture, rtty.LowHz, rtty.HighHz);
        Assert.Equal("rtty50", id.Best?.Signature.Id);
        Assert.True(id.Confirmed);
        // 20 dB in 3 kHz is about 20 + 10·log(3000 / 900) ≈ 25 dB in the RTTY's own band.
        Assert.InRange(id.Features.SnrDb, 18, 32);
    }
}
