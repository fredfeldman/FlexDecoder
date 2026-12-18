using FlexDecoder.Signal.Recording;

namespace FlexDecoder.Signal.Tests;

public sealed class RecordingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static SampleBlock Block(float[] samples, double rate = 48_000, double center = 8_900_000) =>
        new(samples, SampleKind.Complex, rate, center, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Recording_plays_back_identically()
    {
        var path = Path.Combine(_dir, "test.cf32");
        var a = VitaTestPackets.Tone(5000, 0.01);
        var b = VitaTestPackets.Tone(3000, 0.02);

        using (var recorder = new IqRecorder(path, "unit test"))
        {
            Assert.True(recorder.Write(Block(a)));
            Assert.True(recorder.Write(Block(b)));
            Assert.Equal(8000, recorder.SamplesWritten);
        }

        var meta = IqRecording.Load(path);
        Assert.Equal(48_000, meta.SampleRate);
        Assert.Equal(8_900_000, meta.CenterFrequencyHz);
        Assert.Equal(8000 * 8, new FileInfo(path).Length);

        await using var source = new IqFileSource(path, realTime: false);
        await source.StartAsync();
        var played = new List<float>();
        await foreach (var block in source.Samples.ReadAllAsync())
        {
            Assert.Equal(48_000, block.SampleRate);
            played.AddRange(block.Samples);
        }

        Assert.Equal([.. a, .. b], played);
        Assert.Equal(SignalSourceState.Stopped, source.State);
    }

    [Fact]
    public async Task A_recording_still_being_written_can_be_read()
    {
        // FdScan, playback and the identifier must open a file the app is still recording.
        // The block is larger than the recorder's 1 MiB buffer, so it reaches the disk at once.
        var path = Path.Combine(_dir, "live.cf32");
        var samples = new float[150_000 * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = i % 7;
        }

        using var recorder = new IqRecorder(path, "unit test");
        Assert.True(recorder.Write(Block(samples)));

        using (var file = IqRecording.OpenSamples(path))
        {
            Assert.Equal(samples.Length * 4, file.Length);
        }

        await using var source = new IqFileSource(path, realTime: false);
        await source.StartAsync();
        var played = new List<float>();
        await foreach (var block in source.Samples.ReadAllAsync())
        {
            played.AddRange(block.Samples);
        }

        Assert.Equal(samples, played);
        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.True(recorder.Write(Block(samples))); // the reader did not disturb the recording
    }

    [Fact]
    public async Task Real_time_playback_stamps_each_block_when_its_last_sample_is_due()
    {
        // 8 kHz, so the player's 4096-pair blocks are 0.512 s: three of them.
        const double rate = 8_000;
        var path = Path.Combine(_dir, "paced.cf32");
        using (var recorder = new IqRecorder(path, "unit test"))
        {
            Assert.True(recorder.Write(Block(new float[3 * 4096 * 2], rate)));
        }

        await using var source = new IqFileSource(path, realTime: true);
        var started = DateTimeOffset.UtcNow;
        await source.StartAsync();
        var starts = new List<double>();
        await foreach (var block in source.Samples.ReadAllAsync())
        {
            // Clock time of the block's first sample, as a consumer works it out.
            var firstSample = block.ReceivedAt - TimeSpan.FromSeconds(block.SampleCount / block.SampleRate);
            starts.Add((firstSample - started).TotalSeconds);
        }

        // Early stamps are the bug this test guards against, so that bound stays tight
        // everywhere: a player that ignores the clock stamps blocks early and fails it. Late
        // ones only mean a busy machine. On CI (GitHub Actions sets CI=true) the test projects
        // run side by side and the slow ones have stalled a block by over 2 s, so the late
        // bound is checked only on a developer machine.
        var lateChecked = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));
        Assert.Equal(3, starts.Count);
        for (var k = 0; k < starts.Count; k++)
        {
            Assert.True(starts[k] >= (k * 0.512) - 0.03, $"block {k} stamped early: {starts[k]:F3} s");
            if (lateChecked)
            {
                Assert.True(starts[k] <= (k * 0.512) + 0.4, $"block {k} stamped late: {starts[k]:F3} s");
            }
        }
    }

    [Fact]
    public void Recorder_waits_for_a_known_rate_and_stops_on_retune()
    {
        var path = Path.Combine(_dir, "retune.cf32");
        using var recorder = new IqRecorder(path, "unit test");

        Assert.True(recorder.Write(Block(new float[8], rate: 0)));   // rate unknown: skipped
        Assert.Equal(0, recorder.SamplesWritten);
        Assert.True(recorder.Write(Block(new float[8])));
        Assert.False(recorder.Write(Block(new float[8], center: 10_000_000)));
        Assert.False(recorder.IsOpen);
        Assert.NotNull(recorder.StopReason);
        Assert.Equal(4, recorder.SamplesWritten);
    }

    [Fact]
    public void Empty_recording_leaves_no_file()
    {
        var path = Path.Combine(_dir, "empty.cf32");
        new IqRecorder(path, "unit test").Dispose();

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_failing_subscriber_does_not_stop_the_others()
    {
        var path = Path.Combine(_dir, "fanout.cf32");
        using (var recorder = new IqRecorder(path, "unit test"))
        {
            recorder.Write(Block(new float[3 * 4096 * 2]));
        }

        await using var source = new IqFileSource(path, realTime: false);
        await source.StartAsync();
        var fan = new SampleFanOut();
        var seen = 0;
        var failures = 0;
        fan.SubscriberFailed += _ => failures++;
        fan.Subscribe(_ => seen++);
        fan.Subscribe(_ => throw new IOException("disk full"));

        await fan.RunAsync(source, CancellationToken.None);

        Assert.Equal(3, seen);
        Assert.Equal(3, failures);
    }
}
