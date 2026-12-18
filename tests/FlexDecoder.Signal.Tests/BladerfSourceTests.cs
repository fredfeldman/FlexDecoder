using FlexDecoder.Signal.Bladerf;

namespace FlexDecoder.Signal.Tests;

public sealed class BladerfSourceTests
{
    private const string Serial = "7b8f2c1e9d0a4b6f8e3c5a7d9b1f2e4c";

    private static BladerfOptions Options(double centerHz = 144_390_000, int rate = 1_000_000, BladerfGain? gain = null, bool xb200 = false) =>
        new(Serial, rate, centerHz, gain, xb200);

    [Fact]
    public async Task Start_configures_the_board_and_streams()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(gain: new BladerfGain(Automatic: false, GainDb: 40)), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        var device = driver.Device!;
        Assert.Equal(1_000_000, device.SampleRate);
        Assert.Equal(800_000, device.BandwidthAsked);
        Assert.Equal(144_390_000, device.Frequency);
        Assert.False(device.Agc);
        Assert.Equal(40, device.Gain);
        Assert.False(device.Xb200);
        Assert.True(device.Streaming);
        Assert.Equal("bladeRF 2.0 micro", source.Board);
        Assert.Equal(40, source.GainDb);
        Assert.Equal(1_000_000, source.SampleRate);
        Assert.Equal("bladeRF 9b1f2e4c", source.Name);
    }

    [Fact]
    public async Task Manual_gain_is_clamped_to_the_board()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(gain: new BladerfGain(Automatic: false, GainDb: 90)), driver);

        await source.StartAsync();

        Assert.Equal(60, driver.Device!.Gain);
        Assert.Equal(60, source.GainDb);
    }

    [Fact]
    public async Task A_frequency_below_the_board_is_refused_with_its_range()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(centerHz: 10_000_000), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("47 – 6000 MHz", source.StatusMessage);
        Assert.True(driver.Device!.Disposed);
    }

    [Fact]
    public async Task A_bladeRF_1_below_300_MHz_is_told_about_the_XB200()
    {
        var driver = new FakeDriver { Bladerf1 = true };
        await using var source = new BladerfSource(Options(centerHz: 50_000_000), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("XB-200", source.StatusMessage);
    }

    [Fact]
    public async Task With_the_XB200_a_bladeRF_1_tunes_HF()
    {
        var driver = new FakeDriver { Bladerf1 = true };
        await using var source = new BladerfSource(Options(centerHz: 7_100_000, xb200: true), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.True(driver.Device!.Xb200);
        Assert.Equal(7_100_000, driver.Device.Frequency);
        Assert.Null(await source.RetuneAsync(3_500_000));
        Assert.Contains("XB-200", source.StatusMessage);
    }

    [Fact]
    public async Task The_XB200_is_refused_on_a_bladeRF_2()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(xb200: true), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("only a bladeRF 1", source.StatusMessage);
    }

    [Fact]
    public async Task A_rate_the_board_cannot_run_faults()
    {
        var driver = new FakeDriver { RateOffset = 1000 };
        await using var source = new BladerfSource(Options(), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("cannot run at 1000 kHz", source.StatusMessage);
    }

    [Fact]
    public async Task Reads_are_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(), driver);
        await source.StartAsync();

        // 1 MS/s → 10 000 pairs per block; three reads of 8192 pairs give two blocks.
        var sent = Enumerable.Range(0, 2 * 3 * 8192).Select(i => (float)i).ToArray();
        for (var k = 0; k < 3; k++)
        {
            driver.Device!.Push(sent.AsSpan(k * 2 * 8192, 2 * 8192));
        }

        var blocks = new List<SampleBlock>();
        while (source.Samples.TryRead(out var block))
        {
            blocks.Add(block);
        }

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b => Assert.Equal(10_000, b.SampleCount));
        Assert.Equal(sent.Take(2 * 20_000), blocks.SelectMany(b => b.Samples.ToArray()));
    }

    [Fact]
    public async Task Retune_checks_the_boards_range()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(), driver);
        await source.StartAsync();

        Assert.Null(await source.RetuneAsync(433_920_000));
        Assert.Equal(433_920_000, driver.Device!.Frequency);
        Assert.Equal(433_920_000, source.CenterFrequencyHz);
        Assert.Contains("outside", await source.RetuneAsync(14_000_000));
        Assert.Equal(433_920_000, driver.Device.Frequency);
    }

    [Fact]
    public async Task Gain_changes_apply_to_a_running_board()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(), driver);
        await source.StartAsync();
        Assert.True(driver.Device!.Agc);

        Assert.Null(await source.SetGainAsync(new BladerfGain(Automatic: false, GainDb: 25)));

        Assert.False(driver.Device.Agc);
        Assert.Equal(25, driver.Device.Gain);
    }

    [Fact]
    public async Task A_read_failure_faults_the_stream()
    {
        var driver = new FakeDriver();
        await using var source = new BladerfSource(Options(), driver);
        await source.StartAsync();

        driver.Device!.StopReason = "Reading from the bladeRF failed (No device(s) available): unplugged?";
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (source.State == SignalSourceState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("unplugged", source.StatusMessage);
        Assert.True(driver.Device.Disposed);
    }

    [Fact]
    public void A_missing_library_is_explained()
    {
        // libbladeRF is not shipped; where it is installed, listing just works.
        try
        {
            _ = BladerfNativeDriver.Instance.ListDevices();
        }
        catch (BladerfException ex)
        {
            Assert.Equal(BladerfNativeDriver.MissingLibraryMessage, ex.Message);
        }
    }

    [Fact]
    public void All_the_native_drivers_load_in_one_process()
    {
        // .NET allows one DLL import resolver per assembly: every SDR driver shares it.
        var hackrf = Record.Exception(() => Hackrf.HackrfNativeDriver.Instance.ListDevices());
        var blade = Record.Exception(() => BladerfNativeDriver.Instance.ListDevices());
        var soapy = Record.Exception(() => Soapy.SoapyNativeDriver.Instance.Enumerate());

        Assert.True(hackrf is null or Hackrf.HackrfException, hackrf?.ToString());
        Assert.True(blade is null or BladerfException, blade?.ToString());
        Assert.True(soapy is null or Soapy.SoapyException, soapy?.ToString());
    }

    private sealed class FakeDriver : IBladerfDriver
    {
        public FakeDevice? Device { get; private set; }

        public bool Bladerf1 { get; init; }

        public int RateOffset { get; init; }

        public IReadOnlyList<BladerfDeviceInfo> ListDevices() => [new(Serial, "bladeRF 2.0")];

        public IBladerfDevice Open(string serial) => Device = new FakeDevice(serial, Bladerf1, RateOffset);
    }

    private sealed class FakeDevice(string serial, bool bladerf1, int rateOffset) : IBladerfDevice
    {
        private IqSamplesHandler? _handler;

        public string Serial { get; } = serial;

        public string Board => IsBladerf1 ? "bladeRF x40/x115" : "bladeRF 2.0 micro";

        public string Firmware => "2.4.0";

        public bool IsBladerf1 { get; } = bladerf1;

        public BladerfRange FrequencyRange => IsBladerf1 ? new(300e6, 3.8e9) : new(47e6, 6e9);

        public BladerfRange GainRange => new(-15, 60);

        public string? StopReason { get; set; }

        public bool Disposed { get; private set; }

        public bool Streaming { get; private set; }

        public bool Xb200 { get; private set; }

        public int SampleRate { get; private set; }

        public int BandwidthAsked { get; private set; }

        public double Frequency { get; private set; }

        public bool Agc { get; private set; }

        public int Gain { get; private set; }

        public void AttachXb200() => Xb200 = true;

        public int SetSampleRate(int sampleRate)
        {
            SampleRate = sampleRate + rateOffset;
            return SampleRate;
        }

        public int SetBandwidth(int hz)
        {
            BandwidthAsked = hz;
            return 1_500_000;
        }

        public void SetFrequency(double hz) => Frequency = hz;

        public void SetAutomaticGain(bool on) => Agc = on;

        public void SetGain(int db) => Gain = db;

        public void Start(IqSamplesHandler handler)
        {
            _handler = handler;
            Streaming = true;
        }

        public void Stop()
        {
            _handler = null;
            Streaming = false;
        }

        public void Push(ReadOnlySpan<float> iq) => _handler?.Invoke(iq, 0);

        public void Dispose() => Disposed = true;
    }
}
