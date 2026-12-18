using FlexDecoder.Signal;
using FlexDecoder.Signal.SoundCard;

namespace FlexDecoder.Signal.Tests;

public sealed class SoundCardSourceTests
{
    private static readonly SoundCardFormat Float48kStereo = new(48_000, 2, 32, true);

    private static SoundCardOptions Options(SoundCardMode mode = SoundCardMode.Left, double hz = 14_070_000) =>
        new("{0.0.1.00000000}.{abc}", "Line In (USB Audio CODEC)", mode, hz);

    private static byte[] FloatFrames(params float[] samples)
    {
        var bytes = new byte[samples.Length * 4];
        for (var i = 0; i < samples.Length; i++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), samples[i]);
        }

        return bytes;
    }

    [Theory]
    [InlineData(SoundCardMode.Left, new[] { 0.25f, -0.5f })]
    [InlineData(SoundCardMode.Right, new[] { 0.75f, 0.5f })]
    [InlineData(SoundCardMode.Mix, new[] { 0.5f, 0f })]
    [InlineData(SoundCardMode.IQ, new[] { 0.25f, 0.75f, -0.5f, 0.5f })]
    [InlineData(SoundCardMode.IQSwapped, new[] { 0.75f, 0.25f, 0.5f, -0.5f })]
    public void Channels_become_audio_or_iq(SoundCardMode mode, float[] expected)
    {
        var output = new float[8];

        var n = SoundCardSamples.Convert(FloatFrames(0.25f, 0.75f, -0.5f, 0.5f), Float48kStereo, mode, output);

        Assert.Equal(expected, output[..n]);
    }

    [Fact]
    public void Pcm_formats_are_scaled_to_one()
    {
        var output = new float[4];
        byte[] pcm16 = [0x00, 0x40, 0x00, 0x80]; // 16384, -32768
        Assert.Equal(2, SoundCardSamples.Convert(pcm16, new SoundCardFormat(48_000, 2, 16, false), SoundCardMode.IQ, output));
        Assert.Equal([0.5f, -1f], output[..2]);

        byte[] pcm24 = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0]; // 0x400000, -0x400000
        Assert.Equal(2, SoundCardSamples.Convert(pcm24, new SoundCardFormat(96_000, 2, 24, false), SoundCardMode.IQ, output));
        Assert.Equal([0.5f, -0.5f], output[..2]);

        byte[] mono16 = [0x00, 0xC0];
        Assert.Equal(1, SoundCardSamples.Convert(mono16, new SoundCardFormat(48_000, 1, 16, false), SoundCardMode.Right, output));
        Assert.Equal(-0.5f, output[0]);
    }

    [Fact]
    public void A_partial_frame_is_ignored()
    {
        var output = new float[4];

        Assert.Equal(1, SoundCardSamples.Convert(FloatFrames(0.1f, 0.2f, 0.3f), Float48kStereo, SoundCardMode.Left, output));
    }

    [Fact]
    public async Task Audio_streams_are_real_at_the_dial_frequency()
    {
        var driver = new FakeDriver();
        await using var source = new SoundCardSource(Options(), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.Equal(SampleKind.Real, source.Kind);
        Assert.Equal(48_000, source.SampleRate);
        Assert.Equal(14_070_000, source.CenterFrequencyHz);
        Assert.Equal("{0.0.1.00000000}.{abc}", driver.OpenedWith);
        Assert.True(driver.Capture!.Started);
        Assert.Equal("Sound card Line In (USB Audio CODEC)", source.Name);
    }

    [Fact]
    public async Task Audio_is_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new SoundCardSource(Options(SoundCardMode.Right), driver);
        await source.StartAsync();

        // 48 kHz → 480 samples per block; 3 × 200 frames give one block and a part.
        for (var k = 0; k < 3; k++)
        {
            driver.Capture!.Deliver(FloatFrames([.. Enumerable.Range(0, 400).Select(i => i % 2 == 0 ? 0f : k * 200 + i / 2)]));
        }

        var block = await source.Samples.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(480, block.SampleCount);
        Assert.Equal(0f, block.Samples[0]);
        Assert.Equal(479f, block.Samples[479]);
    }

    [Fact]
    public async Task Iq_streams_are_complex_pairs()
    {
        var driver = new FakeDriver { Format = new SoundCardFormat(96_000, 2, 32, true) };
        await using var source = new SoundCardSource(Options(SoundCardMode.IQ, 7_000_000), driver);
        await source.StartAsync();

        driver.Capture!.Deliver(FloatFrames([.. Enumerable.Range(0, 2 * 960).Select(i => (float)i)]));

        var block = await source.Samples.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SampleKind.Complex, source.Kind);
        Assert.Equal(960, block.SampleCount);
        Assert.Equal(7_000_000, block.CenterFrequencyHz);
    }

    [Fact]
    public async Task Iq_from_a_mono_input_faults()
    {
        var driver = new FakeDriver { Format = new SoundCardFormat(48_000, 1, 16, false) };
        await using var source = new SoundCardSource(Options(SoundCardMode.IQ), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("I/Q needs a stereo input", source.StatusMessage);
        Assert.True(driver.Capture!.Disposed);
    }

    [Fact]
    public async Task An_open_error_faults_the_source()
    {
        var driver = new FakeDriver { OpenError = new SoundCardException("There is no default recording device.") };
        await using var source = new SoundCardSource(Options(), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal("There is no default recording device.", source.StatusMessage);
    }

    [Fact]
    public async Task Losing_the_device_faults_the_stream()
    {
        var driver = new FakeDriver();
        await using var source = new SoundCardSource(Options(), driver);
        await source.StartAsync();

        driver.Capture!.Fail(new InvalidOperationException("Device invalidated"));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (source.State == SignalSourceState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("stopped recording: Device invalidated", source.StatusMessage);
        Assert.True(driver.Capture.Disposed);
    }

    [Fact]
    public async Task A_manual_retune_relabels_the_stream()
    {
        var driver = new FakeDriver();
        await using var source = new SoundCardSource(Options(), driver);
        await source.StartAsync();

        Assert.Null(await source.SetFrequencyAsync(10_136_000));

        Assert.Equal(10_136_000, source.CenterFrequencyHz);
        Assert.Contains("outside", await source.SetFrequencyAsync(-1));
        Assert.False(source.CanRetune);
        Assert.Contains("No CAT control", await source.RetuneAsync(7_074_000));
    }

    [Fact]
    public async Task Stop_stops_and_releases_the_capture()
    {
        var driver = new FakeDriver();
        var source = new SoundCardSource(Options(), driver);
        await source.StartAsync();

        await source.StopAsync();

        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.False(driver.Capture!.Started);
        Assert.True(driver.Capture.Disposed);
        Assert.False(driver.Capture.HasListeners);
    }

    private sealed class FakeDriver : ISoundCardDriver
    {
        public SoundCardFormat Format { get; init; } = Float48kStereo;

        public Exception? OpenError { get; init; }

        public FakeCapture? Capture { get; private set; }

        public string? OpenedWith { get; private set; }

        public IReadOnlyList<SoundCardDeviceInfo> ListDevices() => [new("{abc}", "Line In (USB Audio CODEC)")];

        public ISoundCardCapture Open(string? id)
        {
            if (OpenError is not null)
            {
                throw OpenError;
            }

            OpenedWith = id;
            return Capture = new FakeCapture(Format);
        }
    }

    private sealed class FakeCapture(SoundCardFormat format) : ISoundCardCapture
    {
        public string Name => "Line In (USB Audio CODEC)";

        public SoundCardFormat Format => format;

        public bool Started { get; private set; }

        public bool Disposed { get; private set; }

        public bool HasListeners => DataAvailable is not null || Stopped is not null;

        public event Action<ReadOnlyMemory<byte>>? DataAvailable;

        public event Action<Exception?>? Stopped;

        public void Deliver(byte[] bytes) => DataAvailable?.Invoke(bytes);

        public void Fail(Exception error) => Stopped?.Invoke(error);

        public void Start() => Started = true;

        public void Stop() => Started = false;

        public void Dispose() => Disposed = true;
    }
}
