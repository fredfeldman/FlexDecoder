using System.Text.Json.Nodes;
using FlexDecoder.Dsp;
using FlexDecoder.Signal.Recording;
using FlexDecoder.Simulation;
using Xunit;

namespace FlexDecoder.Identify.Tests;

public sealed class CaptureRecordingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void A_capture_is_saved_with_its_signals_labelled_and_reads_back_the_same()
    {
        var signal = SyntheticSignals.Make("rtty50", 8, new Random(1));
        var capture = Harness.Capture(signal, HfChannelProfile.Awgn, 20, 1001);
        var harness = new Harness();
        var result = harness.Run(capture, signal.CentreHz, probe: false)!;
        Assert.Equal("rtty50", result.Best?.Signature.Id);

        var metaPath = CaptureRecording.Save(capture, [result], _dir);
        Assert.EndsWith(SigMfMeta.MetaExtension, metaPath);
        Assert.True(File.Exists(SigMfMeta.DataPath(metaPath)));

        // Labelled: the band the signal takes, its type, and FlexDecoder's own fields.
        var meta = SigMfMeta.Load(metaPath);
        Assert.Equal(capture.Rate, meta.SampleRate);
        Assert.Equal(capture.CentreHz, meta.FrequencyHz);
        var label = Assert.Single(meta.Annotations);
        Assert.Equal(result.Best!.Signature.Name, label.Label);
        Assert.InRange(signal.CentreHz, label.FreqLowerEdgeHz!.Value, label.FreqUpperEdgeHz!.Value);
        Assert.InRange(label.FreqUpperEdgeHz!.Value - label.FreqLowerEdgeHz!.Value, 400, 900);
        Assert.Equal(capture.Samples.Length / 2, label.SampleCount);
        Assert.Equal("rtty50", (string?)label.Extra!["flexdecoder:signature"]);
        Assert.Equal("Fsk", (string?)label.Extra["flexdecoder:modulation"]);
        Assert.NotNull(label.Extra["flexdecoder:features"]!["bandwidth_hz"]);
        var root = JsonNode.Parse(File.ReadAllText(metaPath))!;
        Assert.Equal("flexdecoder", (string?)root["global"]!["core:extensions"]![0]!["name"]);

        // Read back, it identifies the same.
        var back = CaptureRecording.Load(metaPath);
        Assert.Equal(capture.Samples, back.Samples);
        Assert.Equal(capture.CentreHz, back.CentreHz);
        Assert.Equal(capture.Start, back.Start);
        Assert.Equal("rtty50", harness.Run(back, signal.CentreHz, probe: false)?.Best?.Signature.Id);

        // A second save of the same capture does not overwrite the first.
        var second = CaptureRecording.Save(capture, [result], _dir);
        Assert.NotEqual(metaPath, second);
    }

    [Fact]
    public void Only_the_first_seconds_are_read_from_a_long_recording()
    {
        var capture = new SignalCapture(new float[2 * 10 * 1000], 1000, 7_000_000, DateTimeOffset.UnixEpoch, "test");
        CaptureRecording.Save(capture, [], _dir);
        var saved = Directory.GetFiles(_dir, "*.sigmf-meta").Single();

        Assert.Equal(4, CaptureRecording.Load(saved, maxSeconds: 4).Seconds, 3);
        Assert.Empty(SigMfMeta.Load(saved).Annotations);
    }
}
