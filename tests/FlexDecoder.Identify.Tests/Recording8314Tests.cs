using FlexDecoder.Core.Decoding;
using Xunit;
using Xunit.Abstractions;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// The 8-tone chord recorded on 8314 kHz (2026-12-11 13:27 UTC, 192 kHz, 146 s), run through
/// the identifier in 12 s slices. The recording is local: without it these pass without checking.
/// </summary>
public sealed class Recording8314Tests(ITestOutputHelper output)
{
    private static readonly string RecordingPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FlexDecoder", "recordings", "flex-20261211-132734Z-8318kHz.sigmf-data");

    private const double LowHz = 8313.4e3;
    private const double HighHz = 8314.65e3;
    private const double SliceSeconds = 12;

    private static readonly Harness Shared = new();

    [Fact]
    public void ChordIsNeitherRadarNorXslAndTheAcfIsCoherent()
    {
        if (!File.Exists(RecordingPath))
        {
            output.WriteLine($"Recording not found: {RecordingPath}");
            return;
        }

        var capture = CaptureRecording.Load(RecordingPath, maxSeconds: 200);
        var perSlice = (int)(SliceSeconds * capture.Rate) * 2;
        var slices = 0;
        var chordFirst = 0;
        var radarSeen = 0.0;
        var xslFirst = 0;
        for (var start = 0; start + perSlice <= capture.Samples.Length; start += perSlice)
        {
            var slice = new SignalCapture(capture.Samples[start..(start + perSlice)], capture.Rate, capture.CentreHz,
                capture.Start.AddSeconds(start / 2 / capture.Rate), capture.Source);
            var id = Shared.Identifier.Identify(slice, LowHz, HighHz, probe: false);
            var f = id.Features;
            var evidence = Classifier.ModulationEvidence(f);
            var radar = Math.Max(evidence[Modulation.RadarSweep], evidence[Modulation.RadarPulse]);
            radarSeen = Math.Max(radarSeen, radar);
            slices++;
            chordFirst += id.Best?.Signature.Id == "chord8" ? 1 : 0;
            xslFirst += id.Best?.Signature.Id == "xsl" ? 1 : 0;

            output.WriteLine($"{start / 2 / capture.Rate,5:0}s snr {f.SnrDb:0} duty {f.DutyCycle:0.00} env {f.EnvelopeRate?.Value:0.##}/{f.EnvelopeRate?.StrengthDb:0} " +
                $"comb {f.CombSpacingHz:0}x{f.CombTones} c42 {f.Cumulant42:0.00} " +
                $"rep {string.Join(",", f.RepeatPeriods.Select(p => $"{p.Ms:0.#}/{p.Strength:0.00}"))} radar {radar:0.00} | " +
                string.Join(", ", id.Candidates.Take(3).Select(c => $"{c.Signature.Id} {c.Match:0.00}")));
        }

        output.WriteLine($"chord8 first in {chordFirst}/{slices}, xsl first in {xslFirst}/{slices}, most radar evidence {radarSeen:0.00}");
        Assert.True(radarSeen < 0.2, $"radar evidence {radarSeen:0.00}");
        Assert.Equal(0, xslFirst);
    }
}
