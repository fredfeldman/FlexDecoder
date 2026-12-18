using FlexDecoder.Core.Decoding;
using Xunit;
using Xunit.Abstractions;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// A Link-11 CLEW net recorded on 11017 kHz (2026-12-11 15:54 UTC, 192 kHz, 155 s), run through
/// the identifier in 12 s slices. Every 347 ms: five frames of the 605 and 2915 Hz preamble tones
/// (dial 11016.015 kHz), a few data frames, silence; the data tones barely clear the noise on
/// average. The recording is local: without it these pass without checking.
/// </summary>
public sealed class Recording11017Tests(ITestOutputHelper output)
{
    private static readonly string RecordingPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FlexDecoder", "recordings", "flex-20261211-155408Z-11021kHz.sigmf-data");

    private const double DopplerToneHz = 11016.62e3;
    private const double SliceSeconds = 12;

    private static readonly Harness Shared = new();

    [Fact]
    public void TheTwoPreambleTonesAreOneLink11Signal()
    {
        if (!File.Exists(RecordingPath))
        {
            output.WriteLine($"Recording not found: {RecordingPath}");
            return;
        }

        var capture = CaptureRecording.Load(RecordingPath, maxSeconds: 200);
        var perSlice = (int)(SliceSeconds * capture.Rate) * 2;
        var slices = 0;
        var link11First = 0;
        for (var start = 0; start + perSlice <= capture.Samples.Length; start += perSlice)
        {
            var slice = new SignalCapture(capture.Samples[start..(start + perSlice)], capture.Rate, capture.CentreHz,
                capture.Start.AddSeconds(start / 2 / capture.Rate), capture.Source);
            slices++;
            var regions = Shared.Identifier.Detect(slice).Where(r => r.HighHz > 11015e3 && r.LowHz < 11020e3).ToList();
            // One region for the whole net, else (one tone too faint to detect) the tone that was.
            var region = regions.FirstOrDefault(r => r.LowHz <= DopplerToneHz && r.HighHz >= DopplerToneHz + Link11.ToneSpacingHz)
                ?? regions.FirstOrDefault(r => r.WidthHz < 400);
            output.WriteLine($"{start / 2 / capture.Rate,5:0}s regions {string.Join(", ", regions.Select(r => $"{r.LowHz / 1e3:0.000}-{r.HighHz / 1e3:0.000}"))}");
            if (region is null)
            {
                continue;
            }

            var id = Shared.Identifier.Identify(slice, region.LowHz, region.HighHz, probe: false);
            output.WriteLine($"       {id.Link11?.Describe()} | " + string.Join(", ", id.Candidates.Take(3).Select(c => $"{c.Signature.Id} {c.Confidence:0.00}")));
            if (id.Best?.Signature.Id == SignalIdentifier.Link11ClewId && id.Link11 is { Fast: true } net
                && Math.Abs(net.DopplerToneHz - DopplerToneHz) < 20)
            {
                link11First++;
            }
        }

        output.WriteLine($"Link-11 CLEW first in {link11First}/{slices}");
        Assert.True(link11First >= slices - 1, $"Link-11 CLEW first in {link11First}/{slices}");
    }

    [Fact]
    public void EitherToneAloneNamesTheNet()
    {
        if (!File.Exists(RecordingPath))
        {
            output.WriteLine($"Recording not found: {RecordingPath}");
            return;
        }

        var capture = CaptureRecording.Load(RecordingPath, maxSeconds: 12);
        foreach (var (low, high) in new[] { (11016.57e3, 11016.68e3), (11018.79e3, 11019.08e3) })
        {
            var id = Shared.Identifier.Identify(capture, low, high, probe: false);
            output.WriteLine($"{low / 1e3:0.000}: {id.LowHz / 1e3:0.000}-{id.HighHz / 1e3:0.000} {id.Link11?.Describe()} -> {id.Best?.Signature.Id}");
            Assert.Equal(SignalIdentifier.Link11ClewId, id.Best?.Signature.Id);
            Assert.True(id.LowHz < DopplerToneHz && id.HighHz > DopplerToneHz + Link11.ToneSpacingHz);
        }
    }
}
