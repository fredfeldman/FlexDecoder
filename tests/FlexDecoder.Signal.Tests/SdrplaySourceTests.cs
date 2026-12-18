using FlexDecoder.Signal;
using FlexDecoder.Signal.Sdrplay;

namespace FlexDecoder.Signal.Tests;

public sealed class SdrplaySourceTests
{
    private const string Serial = "1909022C7E";

    [Fact]
    public async Task Start_passes_every_setting_and_streams()
    {
        var driver = new FakeDriver();
        var gain = new SdrplayGain(Agc: false, GainReductionDb: 35, LnaState: 3);
        await using var source = new SdrplaySource(Serial, 500_000, 8_942_000, gain, SdrplayAntenna.HiZ, driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.Equal((Serial, SdrplayAntenna.HiZ), driver.Opened);
        Assert.Equal(new SdrplaySettings(500_000, 8_942_000, gain, SdrplayAntenna.HiZ), driver.Device!.Settings);
        Assert.Equal(500_000, source.SampleRate);
        Assert.Equal(8_942_000, source.CenterFrequencyHz);
        Assert.Equal("RSPdx", source.Model);
        Assert.Contains("RSPdx", source.StatusMessage);
    }

    [Fact]
    public async Task Packets_are_interleaved_scaled_and_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();

        // 250 kHz → 2500 pairs per block. Send 2.4 blocks in packets of 1008, as the API does.
        var i = Enumerable.Range(0, 6000).Select(k => (short)(k % 30000)).ToArray();
        var q = i.Select(v => (short)-v).ToArray();
        for (var at = 0; at < i.Length; at += 1008)
        {
            var n = Math.Min(1008, i.Length - at);
            driver.Device!.Push(i.AsSpan(at, n), q.AsSpan(at, n));
        }

        var blocks = new List<SampleBlock>();
        while (source.Samples.TryRead(out var block))
        {
            blocks.Add(block);
        }

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b => Assert.Equal(2500, b.SampleCount));
        var samples = blocks.SelectMany(b => b.Samples).ToArray();
        Assert.Equal(1 / 32768f, samples[2]);
        Assert.Equal(-1 / 32768f, samples[3]);
        Assert.Equal(4999 / 32768f, samples[^2]);
        Assert.Equal(-4999 / 32768f, samples[^1]);
    }

    [Fact]
    public async Task The_first_packet_after_a_retune_drops_the_part_filled_block()
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();

        driver.Device!.Push(new short[2000], new short[2000]);
        Assert.Null(await source.RetuneAsync(13_270_000));
        driver.Device.Push(Filled(1000, 7), Filled(1000, 7));
        driver.Device.Push(Filled(1500, 7), Filled(1500, 7), rfChanged: true);
        driver.Device.Push(Filled(1000, 9), Filled(1000, 9));

        Assert.Equal(13_270_000, driver.Device.Frequency);
        Assert.True(source.Samples.TryRead(out var block));
        Assert.Equal(13_270_000, block.CenterFrequencyHz);
        Assert.Equal(7 / 32768f, block.Samples[0]);
        Assert.Equal(9 / 32768f, block.Samples[^1]);
    }

    private static short[] Filled(int n, short value) => Enumerable.Repeat(value, n).ToArray();

    [Theory]
    [InlineData(500)]
    [InlineData(2.1e9)]
    public async Task Retune_outside_the_range_is_refused(double hz)
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();

        Assert.Contains("outside", await source.RetuneAsync(hz));
        Assert.Equal(10_000_000, driver.Device!.Frequency);
    }

    [Fact]
    public async Task An_api_error_on_retune_is_reported()
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();
        driver.Device!.FailNext = new SdrplayException("Tuning to 1.5 kHz failed: sdrplay_api_RfUpdateError.");

        Assert.Equal("Tuning to 1.5 kHz failed: sdrplay_api_RfUpdateError.", await source.RetuneAsync(1_500));
        Assert.Equal(10_000_000, source.CenterFrequencyHz);
    }

    [Fact]
    public async Task Gain_changes_apply_while_running()
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();

        var gain = new SdrplayGain(Agc: false, GainReductionDb: 50, LnaState: 5);
        Assert.Null(await source.SetGainAsync(gain));

        Assert.Equal(gain, driver.Device!.Gain);
        Assert.Equal(gain, source.Gain);
    }

    [Fact]
    public async Task Overload_shows_in_the_status_until_corrected()
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();
        var running = source.StatusMessage;

        driver.Device!.Raise(SdrplayEventKind.OverloadDetected);
        Assert.True(source.Overloaded);
        Assert.Contains("Overload", source.StatusMessage);

        driver.Device.Raise(SdrplayEventKind.OverloadCorrected);
        Assert.False(source.Overloaded);
        Assert.Equal(running, source.StatusMessage);
    }

    [Fact]
    public async Task Removal_faults_the_source_and_closes_the_device()
    {
        var driver = new FakeDriver();
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();

        driver.Device!.Raise(SdrplayEventKind.DeviceRemoved);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (source.State == SignalSourceState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("unplugged", source.StatusMessage);
        Assert.True(driver.Device.Disposed);
    }

    [Fact]
    public async Task An_open_error_faults_the_source()
    {
        var driver = new FakeDriver { OpenError = new SdrplayException(SdrplayNativeDriver.MissingApiMessage) };
        await using var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal(SdrplayNativeDriver.MissingApiMessage, source.StatusMessage);
    }

    [Fact]
    public async Task Stop_closes_the_device()
    {
        var driver = new FakeDriver();
        var source = new SdrplaySource(Serial, 250_000, 10_000_000, driver: driver);
        await source.StartAsync();

        await source.StopAsync();

        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.True(driver.Device!.Stopped);
        Assert.True(driver.Device.Disposed);
    }

    [Fact]
    public void Rsp_duo_tuner_2_is_its_own_stream()
    {
        var one = new SdrplaySource(Serial, 250_000, 10_000_000, antenna: SdrplayAntenna.A, driver: new FakeDriver());
        var two = new SdrplaySource(Serial, 250_000, 10_000_000, antenna: SdrplayAntenna.B, driver: new FakeDriver());

        Assert.NotEqual(one.Name, two.Name);
    }

    [Theory]
    [InlineData(2_000_000, 1, 1536)]
    [InlineData(1_000_000, 2, 600)]
    [InlineData(500_000, 4, 300)]
    [InlineData(250_000, 8, 200)]
    public void Rate_plan_decimates_from_2_MHz_with_a_filter_inside_the_output(int rate, int decimation, int bandwidthKhz)
    {
        var plan = SdrplayModels.RatePlan(rate);

        Assert.Equal((2_000_000d, decimation, bandwidthKhz), plan);
        Assert.True(bandwidthKhz * 1000 <= rate);
    }

    [Fact]
    public void An_unoffered_rate_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SdrplaySource(Serial, 768_000, 10_000_000, driver: new FakeDriver()));

    [Fact]
    public void Structures_match_the_x64_layout_of_the_v3_headers()
    {
        // Worked out by hand from sdrplay_api_*.h with x64 C alignment (MSVC).
        var expected = new Dictionary<string, int>
        {
            ["DeviceT"] = 96,
            ["DeviceT.Dev"] = 88,
            ["Gain"] = 24,
            ["TunerParams"] = 72,
            ["TunerParams.RfFreq"] = 40,
            ["ControlParams"] = 32,
            ["ControlParams.Agc"] = 8,
            ["RxChannelParams"] = 144,
            ["RxChannelParams.Rsp2TunerParams"] = 108,
            ["RxChannelParams.RspDuoTunerParams"] = 124,
            ["DevParams"] = 64,
            ["DevParams.FsFreq"] = 8,
            ["DevParams.RspDxParams"] = 52,
            ["StreamCbParams.RfChanged"] = 8,
        };

        Assert.Equal(expected, SdrplayNativeDriver.Layout());
    }

    [Fact]
    public void A_missing_api_is_explained()
    {
        // The API is not shipped; where it is installed (with its service), listing just works.
        try
        {
            _ = SdrplayNativeDriver.Instance.ListDevices();
        }
        catch (SdrplayException ex)
        {
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
    }

    private sealed class FakeDriver : ISdrplayDriver
    {
        public Exception? OpenError { get; init; }

        public FakeDevice? Device { get; private set; }

        public (string, SdrplayAntenna)? Opened { get; private set; }

        public IReadOnlyList<SdrplayDeviceInfo> ListDevices() => [new(Serial, SdrplayModels.RspDx)];

        public ISdrplayDevice Open(string serial, SdrplayAntenna antenna)
        {
            if (OpenError is not null)
            {
                throw OpenError;
            }

            Opened = (serial, antenna);
            return Device = new FakeDevice(new SdrplayDeviceInfo(serial, SdrplayModels.RspDx));
        }
    }

    private sealed class FakeDevice(SdrplayDeviceInfo info) : ISdrplayDevice
    {
        private SdrplaySamplesHandler? _onSamples;
        private Action<SdrplayEventKind>? _onEvent;

        public SdrplayDeviceInfo Info { get; } = info;

        public SdrplaySettings? Settings { get; private set; }

        public double Frequency { get; private set; }

        public SdrplayGain? Gain { get; private set; }

        public bool Stopped { get; private set; }

        public bool Disposed { get; private set; }

        public SdrplayException? FailNext { get; set; }

        public void Start(SdrplaySettings settings, SdrplaySamplesHandler onSamples, Action<SdrplayEventKind> onEvent)
        {
            Settings = settings;
            Frequency = settings.CenterHz;
            Gain = settings.Gain;
            _onSamples = onSamples;
            _onEvent = onEvent;
        }

        public void SetFrequency(double hz)
        {
            if (FailNext is { } error)
            {
                FailNext = null;
                throw error;
            }

            Frequency = hz;
        }

        public void SetGain(SdrplayGain gain) => Gain = gain;

        public void Stop()
        {
            Stopped = true;
            _onSamples = null;
            _onEvent = null;
        }

        public void Push(ReadOnlySpan<short> i, ReadOnlySpan<short> q, bool rfChanged = false) => _onSamples?.Invoke(i, q, rfChanged);

        public void Raise(SdrplayEventKind kind) => _onEvent?.Invoke(kind);

        public void Dispose()
        {
            Stop();
            Disposed = true;
        }
    }
}
