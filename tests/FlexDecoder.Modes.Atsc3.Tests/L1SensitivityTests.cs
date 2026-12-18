using FlexDecoder.Core.Decoding;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>
/// Stage 2 sensitivity through the whole channel decoder at 6.912 MS/s: bootstrap found, then
/// L1-Basic and L1-Detail read, against white noise across the sampled band (a 6 MHz signal
/// occupies 5.83 MHz of the 6.912, so the in-band SNR is 0.7 dB higher), with a 2.345 kHz carrier
/// offset.
/// </summary>
public sealed class L1SensitivityTests(ITestOutputHelper output)
{
    private const double Rate = 6_912_000;

    [Theory]
    [InlineData(0, 0, -2.0)]    // 8K Dx 16, L1-Basic mode 1, L1-Detail mode 1
    [InlineData(2, 1, 2.0)]     // L1-Basic mode 3, L1-Detail mode 2
    [InlineData(48, 3, 10.0)]   // 16K Dx 12, L1-Basic mode 4, L1-Detail mode 4
    public void L1_is_read_at_a_moderate_snr(int structure, int detailFecType, double snrDb)
    {
        var (frames, bootstraps, basic, detail) = Measure(structure, detailFecType, snrDb, frames: 10, seed: 20 + structure);
        Assert.True(bootstraps >= 9 && basic >= 9 && detail >= 9, $"{bootstraps}/{basic}/{detail} of {frames}");
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_curve()
    {
        (int Structure, int DetailType, string Name)[] cases =
        [
            (0, 0, "8K Dx16, L1-Basic 1 (QPSK), L1-Detail 1"),
            (2, 1, "8K Dx16, L1-Basic 3 (QPSK), L1-Detail 2"),
            (48, 3, "16K Dx12, L1-Basic 4 (16-NUC), L1-Detail 4"),
            (4, 4, "8K Dx16, L1-Basic 5 (64-NUC), L1-Detail 5"),
        ];
        foreach (var (structure, detailType, name) in cases)
        {
            output.WriteLine(name);
            for (var snr = -8; snr <= 16; snr += 2)
            {
                var (frames, b, l1b, l1d) = Measure(structure, detailType, snr, frames: 30, seed: 1000 + snr);
                output.WriteLine($"{snr,4} dB: bootstrap {b,2}/{frames}, L1-Basic {l1b,2}, L1-Detail {l1d,2}");
                if (l1d == frames && snr > 0)
                {
                    break;
                }
            }
        }
    }

    private static (int Frames, int Bootstraps, int Basic, int Detail) Measure(int structure, int detailFecType, double snrDb, int frames, int seed)
    {
        var info = TestFrames.Info(structure);
        var list = Enumerable.Range(0, frames).Select(i =>
        {
            var (basic, detail) = TestFrames.Signalling(info, detailFecType, seed + i, plps: 2);
            return (info, basic, detail);
        }).ToList();
        var expected = list.Select(f => f.detail.ToBits(f.basic)).ToList();
        var iq = TestSignal.AddNoise(TestSignal.Shift(TestSignal.PreambleFrames(list, 0.05, seed), 2_345, Rate), snrDb, seed + 1);

        var mode = new Atsc3DecoderMode();
        int bootstraps = 0, basicRead = 0, detailRead = 0;
        mode.BootstrapDecoded += (_, _) => bootstraps++;
        mode.L1Decoded += (_, r) =>
        {
            basicRead++;
            if (r.L1.Detail is { } d && expected.Any(e => e.SequenceEqual(d.ToBits(r.L1.Basic))))
            {
                detailRead++;
            }
        };
        using var decoder = mode.CreateDecoder(new ChannelContext(557e6, Rate, "test", _ => { }));
        for (var i = 0; i < iq.Length; i += 200_000)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(200_000, iq.Length - i)), DateTimeOffset.UnixEpoch);
        }

        return (frames, bootstraps, basicRead, detailRead);
    }
}
