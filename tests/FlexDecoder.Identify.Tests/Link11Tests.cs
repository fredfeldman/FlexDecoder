using FlexDecoder.Core.Decoding;
using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>Link-11 CLEW found by its preamble: the 605 Hz tone and the phase-turning 2915 Hz tone.</summary>
public sealed class Link11Tests
{
    private const double Rate = 24000;
    private const double CentreHz = 11_020_000;
    private const double DialHz = 11_016_000;

    /// <summary>
    /// A net of short transmissions, one every <paramref name="cycleSeconds"/>: five preamble frames
    /// (605 Hz, and 2915 Hz turned 180° each frame), one phase-reference and a few data frames
    /// (605 Hz and 15 QPSK tones from 935 Hz), then silence. Noise <paramref name="snrDb"/> under
    /// a tone, in 100 Hz.
    /// </summary>
    internal static SignalCapture Net(double frameRate, double snrDb, int seed, bool turnPhase = true, double cycleSeconds = 0.347, double seconds = 12)
    {
        var random = new Random(seed);
        var n = (int)(seconds * Rate);
        var iq = new float[2 * n];
        var frame = Rate / frameRate;
        var cycle = (int)(cycleSeconds * Rate);
        double[] data = [.. Enumerable.Range(0, 14).Select(k => 935.0 + (110 * k)), 2365];
        var phases = new double[data.Length];
        var noise = Math.Sqrt(Math.Pow(10, -snrDb / 10) * Rate / 100 / 2);
        for (var i = 0; i < n; i++)
        {
            var inCycle = i % cycle;
            var f = (int)(inCycle / frame);
            double re = 0, im = 0;
            void Tone(double audioHz, double phase, double amplitude)
            {
                var a = (2 * Math.PI * (DialHz + audioHz - CentreHz) * i / Rate) + phase;
                re += amplitude * Math.Cos(a);
                im += amplitude * Math.Sin(a);
            }

            if (f < 5)
            {
                Tone(605, 0, 1);
                Tone(2915, turnPhase ? Math.PI * f : 0, 1);
            }
            else if (f < 9)
            {
                if (inCycle % (int)frame == 0)
                {
                    for (var k = 0; k < phases.Length; k++)
                    {
                        phases[k] += Math.PI / 2 * random.Next(4);
                    }
                }

                Tone(605, 0, 0.5);
                for (var k = 0; k < data.Length; k++)
                {
                    Tone(data[k], phases[k], 0.25);
                }
            }

            iq[2 * i] = (float)(re + (noise * Gaussian(random)));
            iq[(2 * i) + 1] = (float)(im + (noise * Gaussian(random)));
        }

        return new SignalCapture(iq, Rate, CentreHz, new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero), "synthetic");
    }

    private static double Gaussian(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    [Theory]
    [InlineData(75, 20)]
    [InlineData(75, 10)]
    [InlineData(45.45, 20)]
    public void FindsTheNetFromEitherTone(double frameRate, double snrDb)
    {
        var capture = Net(frameRate, snrDb, 1);
        foreach (var toneHz in new[] { DialHz + 605, DialHz + 2915 })
        {
            var net = Link11.Find(capture, toneHz - 50, toneHz + 50);
            Assert.NotNull(net);
            Assert.Equal(frameRate, net.FrameRate);
            Assert.InRange(net.DialHz, DialHz - 5, DialHz + 5);
        }
    }

    [Fact]
    public void TwoSteadyTonesAreNotLink11()
    {
        // Same tones, same keying, but the 2915 Hz tone keeps its phase: no frame-rate sidebands.
        Assert.Null(Link11.Find(Net(75, 10, 2, turnPhase: false), DialHz + 555, DialHz + 655));
    }

    [Fact]
    public void IdentifiedAsLink11ClewOverTheWholeWaveform()
    {
        var harness = new Harness();
        var capture = Net(75, 20, 3);
        var regions = harness.Identifier.Detect(capture);
        var region = Assert.Single(regions, r => r.LowHz <= DialHz + 605 && r.HighHz >= DialHz + 2915);
        var id = harness.Identifier.Identify(capture, region.LowHz, region.HighHz, probe: false);
        Assert.Equal(SignalIdentifier.Link11ClewId, id.Best?.Signature.Id);
        Assert.True(id.Link11?.Fast);
        Assert.Contains(id.Best!.Checks, c => c.Feature == "Link-11 preamble");
    }
}
