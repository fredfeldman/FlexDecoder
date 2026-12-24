using FlexDecoder.Simulation;
using System.Text;
using FlexDecoder.Dsp;
using Xunit.Abstractions;

namespace FlexDecoder.Identify.Tests;

public sealed class CorpusTests(ITestOutputHelper output)
{
    private const double Seconds = 12;

    private static readonly Harness Shared = new();

    private (string Got, double Confidence, bool Confirmed, string Detail) One(string type, HfChannelProfile profile, double snr, int seed, bool probe = true)
    {
        var signal = SyntheticSignals.Make(type, Seconds, new Random(seed));
        var capture = Harness.Capture(signal, profile, snr, seed + 1000);
        var result = Shared.Run(capture, signal.CentreHz, probe);
        if (result?.Best is not { } best)
        {
            return ("(not found)", 0, false, "");
        }

        var f = result.Features;
        var detail = $"bw {f.BandwidthHz:0} snr {f.SnrDb:0} cv {f.EnvelopeCv:0.00} duty {f.DutyCycle:0.00} bursts {f.Bursts} " +
            $"burst {f.BurstSeconds:0.00} env {f.EnvelopeRate?.Value:0.#}/{f.EnvelopeRate?.StrengthDb:0} frq {f.FrequencyRate?.Value:0.#}/{f.FrequencyRate?.StrengthDb:0} " +
            $"psk {f.PskOrder}/{f.PskOrderStrengthDb:0} lv {f.FrequencyLevels} sp {f.LevelSpacingHz:0} sh {f.LevelSharpness:0.00} spr {f.FrequencySpreadHz:0} " +
            $"rep {f.Repeat:0.#}/{f.RepeatStrength:0.00} comb {f.CombSpacingHz:0}/{f.CombStrength:0.00}x{f.CombTones} " +
            $"c42 {f.Cumulant42:0.00} | " +
            string.Join(", ", result.Candidates.Take(3).Select(c => $"{c.Signature.Id} {c.Match:0.00}{(c.Probe is { } p ? $" [{p.Text}]" : "")}"));
        return (best.Signature.Id, best.Confidence, result.Confirmed, detail);
    }

    [Theory]
    [MemberData(nameof(AllTypes))]
    public void Each_type_is_identified_at_20_db(string type)
    {
        var (got, _, _, detail) = One(type, HfChannelProfile.Awgn, 20, 1);
        Assert.True(got == type, $"{type} taken for {got}: {detail}");
    }

    public static TheoryData<string> AllTypes()
    {
        var data = new TheoryData<string>();
        foreach (var t in SyntheticSignals.Types)
        {
            data.Add(t);
        }

        return data;
    }

    /// <summary>The fixed-seed corpus at 15 dB (3 kHz), plain and fading: the right type first in at least 90 %.</summary>
    [Fact]
    public void Corpus_at_15_db_is_at_least_90_percent_right()
    {
        var misses = new List<string>();
        var total = 0;
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Moderate })
        {
            foreach (var type in SyntheticSignals.Types)
            {
                total++;
                var (got, _, _, _) = One(type, profile, 15, 1);
                if (got != type)
                {
                    misses.Add($"{profile.Name} {type} -> {got}");
                }
            }
        }

        Assert.True(misses.Count <= total / 10, string.Join("; ", misses));
    }

    [Fact]
    public void Decodable_modes_are_confirmed_by_their_probe()
    {
        foreach (var type in new[] { "hfdl", "rtty45", "rtty50", "dsc", "pactor1", "cw", "psk31", "stanag4285", "milstd110a", "stanag4538" })
        {
            var (got, confidence, confirmed, detail) = One(type, HfChannelProfile.Awgn, 20, 1);
            Assert.True(got == type && confirmed && confidence > 0.9, $"{type}: {got} {confidence:P0} confirmed {confirmed}: {detail}");
        }
    }

    /// <summary>The features of every type, plain and fading, without probes: for tuning.</summary>
    [Fact]
    [Trait("Category", "Sweep")]
    public void Features()
    {
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Moderate })
        {
            foreach (var snr in new double[] { 10, 20 })
            {
                foreach (var type in SyntheticSignals.Types)
                {
                    var (got, _, _, detail) = One(type, profile, snr, 1, probe: false);
                    output.WriteLine($"{profile.Name,-8} {snr,2} {type,-11} -> {got,-11} {detail}");
                }
            }
        }
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Confusion()
    {
        var report = new StringBuilder();
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Moderate })
        {
            foreach (var snr in new double[] { 10, 15, 20 })
            {
                var right = 0;
                var total = 0;
                foreach (var type in SyntheticSignals.Types)
                {
                    for (var seed = 1; seed <= 2; seed++)
                    {
                        var (got, confidence, confirmed, detail) = One(type, profile, snr, seed);
                        total++;
                        if (got == type)
                        {
                            right++;
                        }
                        else
                        {
                            report.AppendLine($"  {profile.Name} {snr} dB {type} #{seed} -> {got} ({confidence:P0}{(confirmed ? ", confirmed" : "")}) {detail}");
                        }
                    }
                }

                output.WriteLine($"{profile.Name,-9} {snr,3} dB: {right}/{total} right ({100.0 * right / total:0}%)");
            }
        }

        output.WriteLine(report.ToString());
    }
}
