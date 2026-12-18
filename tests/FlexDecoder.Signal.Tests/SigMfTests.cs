using System.Text.Json.Nodes;
using FlexDecoder.Signal.Recording;

namespace FlexDecoder.Signal.Tests;

public sealed class SigMfTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    public SigMfTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static async Task<(List<float> Samples, IqFileSource Source)> PlayAsync(string path)
    {
        var source = new IqFileSource(path, realTime: false);
        await source.StartAsync();
        var played = new List<float>();
        if (source.State != SignalSourceState.Faulted)
        {
            await foreach (var block in source.Samples.ReadAllAsync())
            {
                played.AddRange(block.Samples);
            }
        }

        return (played, source);
    }

    [Fact]
    public async Task A_recording_is_written_as_sigmf_and_plays_back_identically()
    {
        var path = Path.Combine(_dir, "rec.sigmf-data");
        var samples = VitaTestPackets.Tone(5000, 0.01);
        using (var recorder = new IqRecorder(path, "Airspy HF+"))
        {
            Assert.True(recorder.Write(new SampleBlock(samples, SampleKind.Complex, 48_000, 8_900_000, DateTimeOffset.UtcNow)));
        }

        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "rec.sigmf-meta")))!;
        Assert.Equal("cf32_le", (string?)root["global"]!["core:datatype"]);
        Assert.Equal(48_000, (double)root["global"]!["core:sample_rate"]!);
        Assert.Equal("1.2.0", (string?)root["global"]!["core:version"]);
        Assert.Equal("Airspy HF+", (string?)root["global"]!["core:hw"]);
        Assert.Equal(8_900_000, (double)root["captures"]![0]!["core:frequency"]!);
        Assert.EndsWith("Z", (string?)root["captures"]![0]!["core:datetime"]);
        Assert.Empty(root["annotations"]!.AsArray());
        Assert.False(File.Exists(Path.Combine(_dir, "rec.json")));

        // Either file of the pair opens it.
        foreach (var name in new[] { "rec.sigmf-data", "rec.sigmf-meta" })
        {
            var (played, source) = await PlayAsync(Path.Combine(_dir, name));
            await using (source)
            {
                Assert.Equal(samples, played);
                Assert.Equal(8_900_000, source.CenterFrequencyHz);
                Assert.Equal("File rec", source.Name);
            }
        }
    }

    [Fact]
    public async Task Another_programs_ci16_recording_plays_up_to_its_first_retune()
    {
        // Six samples at 7.1 MHz, then a second capture segment at 7.2 MHz: one tuning per stream.
        short[] values = [16384, -16384, 0, 32767, -32768, 0, 8192, 8192, 1, 2, 3, 4, 5, 6, 7, 8];
        var bytes = new byte[values.Length * 2];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        File.WriteAllBytes(Path.Combine(_dir, "other.sigmf-data"), bytes);
        File.WriteAllText(Path.Combine(_dir, "other.sigmf-meta"), """
            {
              "global": { "core:datatype": "ci16_le", "core:sample_rate": 12000, "core:version": "1.0.0", "core:author": "someone" },
              "captures": [
                { "core:sample_start": 6, "core:frequency": 7200000 },
                { "core:sample_start": 0, "core:frequency": 7100000, "core:datetime": "2026-01-02T03:04:05.5Z" }
              ],
              "annotations": [ { "core:sample_start": 0, "core:label": "RTTY", "other:thing": 1 } ]
            }
            """);

        var meta = IqRecording.Load(Path.Combine(_dir, "other.sigmf-meta"));
        Assert.Equal(7_100_000, meta.CenterFrequencyHz);
        Assert.Equal(6, meta.SampleCount);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, 500, TimeSpan.Zero), meta.StartedAt);

        var (played, source) = await PlayAsync(Path.Combine(_dir, "other.sigmf-data"));
        await using (source)
        {
            Assert.Equal(12, played.Count);
            Assert.Equal(0.5f, played[0]);
            Assert.Equal(-0.5f, played[1]);
            Assert.Equal(-1f, played[4]);
            Assert.Equal(0.25f, played[6]);
        }

        var annotation = Assert.Single(SigMfMeta.Load(Path.Combine(_dir, "other.sigmf-meta")).Annotations);
        Assert.Equal("RTTY", annotation.Label);
        Assert.True(annotation.Extra!.ContainsKey("other:thing"));
    }

    [Theory]
    [InlineData("cu8", new byte[] { 255, 0, 128, 127 }, new[] { 0.99609375f, -0.99609375f, 0.00390625f, -0.00390625f })]
    [InlineData("ci8", new byte[] { 64, 192, 127, 128 }, new[] { 0.5f, -0.5f, 0.9921875f, -1f })]
    public void Eight_bit_samples_are_scaled_to_about_one(string type, byte[] bytes, float[] expected) =>
        Assert.Equal(expected, IqSampleFormat.ToFloat(bytes, type));

    [Fact]
    public async Task A_format_that_cannot_be_played_is_refused_with_its_name()
    {
        File.WriteAllBytes(Path.Combine(_dir, "real.sigmf-data"), new byte[16]);
        File.WriteAllText(Path.Combine(_dir, "real.sigmf-meta"),
            """{ "global": { "core:datatype": "rf32_le", "core:sample_rate": 8000 }, "captures": [], "annotations": [] }""");

        var (_, source) = await PlayAsync(Path.Combine(_dir, "real.sigmf-meta"));
        await using (source)
        {
            Assert.Equal(SignalSourceState.Faulted, source.State);
            Assert.Contains("rf32_le", source.StatusMessage);
        }
    }

    [Fact]
    public void Annotations_and_their_extension_round_trip()
    {
        var meta = new SigMfMeta("cf32_le", 24_000, [new SigMfCapture(0, 14_100_000, DateTimeOffset.UnixEpoch)],
        [
            new SigMfAnnotation(0, 1000, 14_099_000, 14_101_000, "PACTOR-I", "confirmed",
                new Dictionary<string, JsonNode?> { ["flexdecoder:confidence"] = 0.97 }),
        ]);
        var path = Path.Combine(_dir, "labels.sigmf-data");
        meta.Save(path);

        var root = JsonNode.Parse(File.ReadAllText(SigMfMeta.MetaPath(path)))!;
        Assert.Equal("flexdecoder", (string?)root["global"]!["core:extensions"]![0]!["name"]);
        var back = Assert.Single(SigMfMeta.Load(path).Annotations);
        Assert.Equal((14_099_000.0, 14_101_000.0, 1000L), (back.FreqLowerEdgeHz!.Value, back.FreqUpperEdgeHz!.Value, back.SampleCount!.Value));
        Assert.Equal("PACTOR-I", back.Label);
        Assert.Equal(0.97, (double)back.Extra!["flexdecoder:confidence"]!);
    }
}
