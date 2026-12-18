using FlexDecoder.Dsp;
using FlexDecoder.Simulation;
using Xunit.Abstractions;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// PACTOR-IV at speed levels 5–10: one carrier at 1800 Bd, 2.4 kHz wide, in ARQ packets of the
/// short (1.25 s) or long (3.75 s) cycle. Its look-alikes are HFDL (also 1800 Bd, which the
/// frequency tells apart) and the 2400 Bd serial-tone modems.
/// </summary>
public sealed class Pactor4Tests(ITestOutputHelper output)
{
    private static readonly Harness Shared = new();

    /// <summary>Seeds 1–6 between them hold both cycles and every constellation, BPSK to 32QAM.</summary>
    [Theory]
    [InlineData("Awgn", 1)]
    [InlineData("Awgn", 2)]
    [InlineData("Awgn", 3)]
    [InlineData("Awgn", 4)]
    [InlineData("Awgn", 5)]
    [InlineData("Awgn", 6)]
    [InlineData("Moderate", 1)]
    [InlineData("Moderate", 2)]
    [InlineData("Moderate", 3)]
    [InlineData("Moderate", 4)]
    [InlineData("Moderate", 5)]
    [InlineData("Moderate", 6)]
    public void Pactor4_is_identified_at_10_db(string profileName, int seed)
    {
        var profile = profileName == "Awgn" ? HfChannelProfile.Awgn : HfChannelProfile.Moderate;
        var signal = SyntheticSignals.Make("pactor4", 12, new Random(seed));

        var result = Shared.Run(Harness.Capture(signal, profile, 10, seed + 1000), signal.CentreHz);

        Assert.Equal("pactor4", result?.Best?.Signature.Id);
        Assert.InRange(result!.Features.BandwidthHz, 1800, 2700);
        Assert.InRange(result.Features.EnvelopeRate?.Value ?? 0, 1790, 1810);
    }

    /// <summary>What each seed is taken for, plain and fading, 10–20 dB: for tuning.</summary>
    [Fact]
    [Trait("Category", "Sweep")]
    public void Sweep()
    {
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Moderate })
        {
            foreach (var snr in new double[] { 10, 15, 20 })
            {
                for (var seed = 1; seed <= 12; seed++)
                {
                    var signal = SyntheticSignals.Make("pactor4", 12, new Random(seed));
                    var result = Shared.Run(Harness.Capture(signal, profile, snr, seed + 1000), signal.CentreHz, probe: false);
                    var f = result?.Features;
                    output.WriteLine($"{profile.Name,-8} {snr,2} #{seed,-2} -> {result?.Best?.Signature.Id ?? "(none)",-11} " +
                        $"bw {f?.BandwidthHz:0} cv {f?.EnvelopeCv:0.00} duty {f?.DutyCycle:0.00} bursts {f?.Bursts} burst {f?.BurstSeconds:0.00} " +
                        $"env {f?.EnvelopeRate?.Value:0.#}/{f?.EnvelopeRate?.StrengthDb:0} psk {f?.PskOrder}/{f?.PskOrderStrengthDb:0} c42 {f?.Cumulant42:0.00} | " +
                        string.Join(", ", result?.Candidates.Take(3).Select(c => $"{c.Signature.Id} {c.Match:0.00}") ?? []));
                }
            }
        }
    }
}
