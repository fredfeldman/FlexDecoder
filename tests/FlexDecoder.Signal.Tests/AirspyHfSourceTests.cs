using FlexDecoder.Signal;
using FlexDecoder.Signal.Airspy;

namespace FlexDecoder.Signal.Tests;

public sealed class AirspyHfSourceTests
{
    private const ulong Serial = 0x3B52AB5DAA4F0C4D;

    [Fact]
    public async Task Start_configures_the_receiver_and_streams()
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 768_000, 8_942_000, new AirspyHfGain(Agc: false, AttenuationDb: 12, Lna: true), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        var device = driver.Device!;
        Assert.Equal(Serial, device.Serial);
        Assert.Equal(768_000, device.SampleRate);
        Assert.Equal(8_942_000, device.Frequency);
        Assert.False(device.Agc);
        Assert.Equal(2, device.AttenuatorSteps);
        Assert.True(device.Lna);
        Assert.True(device.IsStreaming);
        Assert.Equal(768_000, source.SampleRate);
        Assert.Equal(8_942_000, source.CenterFrequencyHz);
        Assert.Equal("R3.0.7", source.Firmware);
        Assert.Equal($"Airspy HF+ {Serial:X16}", source.Name);
    }

    [Fact]
    public async Task Transfers_are_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();

        // 192 kHz → 1920 I/Q pairs per block. Send 2.5 blocks in odd-sized transfers.
        var sent = Enumerable.Range(0, 2 * 4800).Select(i => (float)i).ToArray();
        for (var at = 0; at < sent.Length; at += 2 * 700)
        {
            driver.Device!.Push(sent.AsSpan(at, Math.Min(2 * 700, sent.Length - at)));
        }

        var blocks = new List<SampleBlock>();
        while (source.Samples.TryRead(out var block))
        {
            blocks.Add(block);
        }

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b =>
        {
            Assert.Equal(SampleKind.Complex, b.Kind);
            Assert.Equal(1920, b.SampleCount);
            Assert.Equal(192_000, b.SampleRate);
            Assert.Equal(10_000_000, b.CenterFrequencyHz);
        });
        Assert.Equal(sent.Take(2 * 3840), blocks.SelectMany(b => b.Samples));
    }

    [Fact]
    public async Task Dropped_samples_are_counted()
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();

        driver.Device!.Push(new float[200], dropped: 1000);
        driver.Device.Push(new float[200]);

        Assert.Equal(1, source.Stats.LostPackets);
    }

    [Fact]
    public async Task A_rate_the_receiver_lacks_faults_with_the_rates_it_has()
    {
        var driver = new FakeDriver { Rates = [768_000, 384_000, 192_000] };
        await using var source = new AirspyHfSource(Serial, 912_000, 10_000_000, driver: driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("912 kHz", source.StatusMessage);
        Assert.Contains("768, 384, 192 kHz", source.StatusMessage);
        Assert.True(driver.Device!.Disposed);
    }

    [Fact]
    public async Task A_library_error_faults_the_source()
    {
        var driver = new FakeDriver { OpenError = new AirspyHfException(AirspyHfNativeDriver.MissingLibraryMessage) };
        await using var source = new AirspyHfSource(Serial, 768_000, 10_000_000, driver: driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal(AirspyHfNativeDriver.MissingLibraryMessage, source.StatusMessage);
    }

    [Fact]
    public async Task Retune_moves_the_receiver_and_drops_the_part_filled_block()
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();
        driver.Device!.Push(new float[2 * 1000]);

        Assert.Null(await source.RetuneAsync(13_270_000));

        Assert.Equal(13_270_000, driver.Device.Frequency);
        Assert.Equal(13_270_000, source.CenterFrequencyHz);
        driver.Device.Push(new float[2 * 1920]);
        Assert.True(source.Samples.TryRead(out var block));
        Assert.Equal(13_270_000, block.CenterFrequencyHz);
        Assert.False(source.Samples.TryRead(out _));
    }

    [Theory]
    [InlineData(40e6)]
    [InlineData(300e6)]
    [InlineData(-1)]
    public async Task Retune_outside_the_bands_is_refused(double hz)
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();

        Assert.Contains("outside", await source.RetuneAsync(hz));
        Assert.Equal(10_000_000, driver.Device!.Frequency);
    }

    [Fact]
    public async Task Retune_when_stopped_says_so()
    {
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: new FakeDriver());

        Assert.Equal("The stream is not running.", await source.RetuneAsync(9_000_000));
    }

    [Fact]
    public async Task Gain_changes_apply_while_running()
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();
        Assert.True(driver.Device!.Agc);

        Assert.Null(await source.SetGainAsync(new AirspyHfGain(Agc: false, AttenuationDb: 48)));

        Assert.False(driver.Device.Agc);
        Assert.Equal(8, driver.Device.AttenuatorSteps);
    }

    [Fact]
    public async Task Stop_closes_the_receiver()
    {
        var driver = new FakeDriver();
        var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();

        await source.StopAsync();

        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.True(driver.Device!.Disposed);
        Assert.False(driver.Device.IsStreaming);
    }

    [Fact]
    public async Task An_unplugged_receiver_faults_the_source()
    {
        var driver = new FakeDriver();
        await using var source = new AirspyHfSource(Serial, 192_000, 10_000_000, driver: driver);
        await source.StartAsync();

        driver.Device!.IsStreaming = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (source.State == SignalSourceState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("unplugged", source.StatusMessage);
        Assert.True(driver.Device.Disposed);
    }

    [Theory]
    [InlineData(9_000, true)]
    [InlineData(31e6, true)]
    [InlineData(31.1e6, false)]
    [InlineData(59.9e6, false)]
    [InlineData(60e6, true)]
    [InlineData(144e6, true)]
    [InlineData(162.4e6, true)]
    [InlineData(260e6, true)]
    [InlineData(260.1e6, false)]
    [InlineData(466e6, false)]
    [InlineData(0, false)]
    public void Tuning_ranges(double hz, bool tunable) => Assert.Equal(tunable, AirspyHfSource.IsTunable(hz));

    [Fact]
    public void A_missing_library_is_explained()
    {
        // airspyhf.dll is not shipped, so this machine normally lacks it; where it is installed, listing just works.
        try
        {
            _ = AirspyHfNativeDriver.Instance.ListDevices();
        }
        catch (AirspyHfException ex)
        {
            Assert.Equal(AirspyHfNativeDriver.MissingLibraryMessage, ex.Message);
        }
    }

    private sealed class FakeDriver : IAirspyHfDriver
    {
        public IReadOnlyList<int> Rates { get; init; } = [912_000, 768_000, 456_000, 384_000, 256_000, 192_000];

        public Exception? OpenError { get; init; }

        public FakeDevice? Device { get; private set; }

        public IReadOnlyList<ulong> ListDevices() => [Serial];

        public IAirspyHfDevice Open(ulong serial)
        {
            if (OpenError is not null)
            {
                throw OpenError;
            }

            return Device = new FakeDevice(serial, Rates);
        }
    }

    private sealed class FakeDevice(ulong serial, IReadOnlyList<int> rates) : IAirspyHfDevice
    {
        private AirspyHfSamplesHandler? _handler;

        public ulong Serial { get; } = serial;

        public string Firmware => "R3.0.7";

        public IReadOnlyList<int> SampleRates { get; } = rates;

        public bool IsStreaming { get; set; }

        public int SampleRate { get; private set; }

        public double Frequency { get; private set; }

        public bool Agc { get; private set; }

        public int AttenuatorSteps { get; private set; }

        public bool Lna { get; private set; }

        public bool Disposed { get; private set; }

        public void SetSampleRate(int sampleRate) => SampleRate = sampleRate;

        public void SetFrequency(double hz) => Frequency = hz;

        public void SetAgc(bool on, bool highThreshold) => Agc = on;

        public void SetAttenuatorSteps(int steps) => AttenuatorSteps = steps;

        public void SetLna(bool on) => Lna = on;

        public void Start(AirspyHfSamplesHandler handler)
        {
            _handler = handler;
            IsStreaming = true;
        }

        public void Stop()
        {
            _handler = null;
            IsStreaming = false;
        }

        public void Push(ReadOnlySpan<float> iq, long dropped = 0) => _handler?.Invoke(iq, dropped);

        public void Dispose()
        {
            Stop();
            Disposed = true;
        }
    }
}
