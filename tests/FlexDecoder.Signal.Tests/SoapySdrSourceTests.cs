using System.Collections.Concurrent;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Soapy;

namespace FlexDecoder.Signal.Tests;

public sealed class SoapySdrSourceTests
{
    private const string Args = "driver=rtlsdr,serial=00000001";

    private static SoapyOptions Options(int rate = 1_024_000, double centre = 10_000_000, string? antenna = null, string? settings = null,
        bool auto = true, double gain = 30) => new(Args, "Generic RTL2832U", rate, centre, antenna, settings, auto, gain);

    [Fact]
    public async Task Start_writes_settings_then_configures_and_streams()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(settings: "direct_samp=2, offset_tune=false", antenna: "rx", auto: false, gain: 99), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        var device = driver.Device!;
        Assert.Equal(Args, driver.OpenedWith);
        Assert.Equal(["direct_samp=2", "offset_tune=false"], device.Settings);
        Assert.Equal(1_024_000, device.SampleRate);
        Assert.Equal(10_000_000, device.Frequency);
        Assert.Equal("RX", device.Antenna);
        Assert.False(device.AutomaticGain);
        Assert.Equal(49.6, device.Gain);
        Assert.True(device.Streaming);
        Assert.Equal("rtlsdr (R820T)", source.Hardware);
        Assert.Equal("SoapySDR Generic RTL2832U", source.Name);
    }

    [Fact]
    public async Task Automatic_gain_is_used_where_the_driver_has_it()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(auto: true), driver);

        await source.StartAsync();

        Assert.True(driver.Device!.AutomaticGain);
        Assert.True(source.AutomaticGainOn);
    }

    [Fact]
    public async Task Without_automatic_gain_the_fixed_gain_is_set()
    {
        var driver = new FakeDriver { HasAgc = false };
        await using var source = new SoapySdrSource(Options(auto: true, gain: 20), driver);

        await source.StartAsync();

        Assert.False(source.AutomaticGainOn);
        Assert.Equal(20, driver.Device!.Gain);
    }

    [Fact]
    public async Task A_rate_the_device_lacks_faults_with_its_ranges()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(rate: 2_000_000), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("does not offer 2000 kHz", source.StatusMessage);
        Assert.Contains("1.024 MHz", source.StatusMessage);
        Assert.True(driver.Device!.Disposed);
    }

    [Fact]
    public async Task An_unknown_antenna_faults_with_the_ones_there_are()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(antenna: "LNAW"), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("has no antenna \"LNAW\". It has RX", source.StatusMessage);
    }

    [Fact]
    public async Task An_open_error_faults_the_source()
    {
        var driver = new FakeDriver { OpenError = new SoapyException(SoapyNativeDriver.MissingLibraryMessage) };
        await using var source = new SoapySdrSource(Options(), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal(SoapyNativeDriver.MissingLibraryMessage, source.StatusMessage);
    }

    [Fact]
    public async Task Reads_are_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(rate: 250_000), driver);
        await source.StartAsync();

        // 250 kHz → 2500 pairs per block; 6 reads of 1000 pairs give 2 blocks.
        for (var k = 0; k < 6; k++)
        {
            driver.Device!.Queue(Enumerable.Range(0, 2000).Select(i => (float)(k * 2000 + i)).ToArray());
        }

        var first = await source.Samples.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var second = await source.Samples.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2500, first.SampleCount);
        Assert.Equal(0f, first.Samples[0]);
        Assert.Equal(5000f, second.Samples[0]);
        Assert.Equal(250_000, second.SampleRate);
    }

    [Fact]
    public async Task Overflows_are_counted_and_the_stream_goes_on()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(rate: 250_000), driver);
        await source.StartAsync();

        driver.Device!.QueueResult(SoapyErrors.Overflow);
        for (var k = 0; k < 3; k++)
        {
            driver.Device.Queue(new float[2 * 1000]);
        }

        await source.Samples.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, source.Stats.LostPackets);
        Assert.Equal(SignalSourceState.Running, source.State);
    }

    [Fact]
    public async Task Repeated_stream_errors_fault_the_source()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(), driver);
        await source.StartAsync();

        for (var k = 0; k < 25; k++)
        {
            driver.Device!.QueueResult(SoapyErrors.StreamError);
        }

        await WaitAsync(() => source.State != SignalSourceState.Running);
        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("stopped streaming (stream error)", source.StatusMessage);
        Assert.True(driver.Device!.Disposed);
    }

    [Fact]
    public async Task Retune_moves_the_device()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(), driver);
        await source.StartAsync();

        Assert.Null(await source.RetuneAsync(13_270_000));

        Assert.Equal(13_270_000, driver.Device!.Frequency);
        Assert.Equal(13_270_000, source.CenterFrequencyHz);
        Assert.Contains("outside", await source.RetuneAsync(7e9));
    }

    [Fact]
    public async Task Gain_changes_apply_while_running()
    {
        var driver = new FakeDriver();
        await using var source = new SoapySdrSource(Options(auto: true), driver);
        await source.StartAsync();

        Assert.Null(await source.SetGainAsync(false, 12));

        Assert.False(driver.Device!.AutomaticGain);
        Assert.Equal(12, driver.Device.Gain);
    }

    [Fact]
    public async Task Stop_stops_reading_before_closing_the_stream()
    {
        var driver = new FakeDriver();
        var source = new SoapySdrSource(Options(), driver);
        await source.StartAsync();

        await source.StopAsync();

        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.False(driver.Device!.ReadAfterStop);
        Assert.True(driver.Device.Disposed);
    }

    [Theory]
    [InlineData(1_024_000, true)]
    [InlineData(2_048_000, true)]
    [InlineData(250_000, true)]
    [InlineData(500_000, false)]
    [InlineData(3_300_000, false)]
    public void Ranges_contain_their_rates(double rate, bool contained) =>
        Assert.Equal(contained, FakeDevice.RtlRates.Any(r => r.Contains(rate)));

    [Fact]
    public void Stepped_ranges_contain_only_their_steps()
    {
        var range = new SoapyRange(1e6, 2e6, 0.5e6);

        Assert.True(range.Contains(1.5e6));
        Assert.False(range.Contains(1.2e6));
    }

    [Fact]
    public void Args_parse_and_format()
    {
        Assert.Equal([new("direct_samp", "2"), new KeyValuePair<string, string>("biastee", "true")], SoapyArgs.Parse(" direct_samp=2 , biastee = true, junk"));
        Assert.Empty(SoapyArgs.Parse(null));
        var info = new SoapyDeviceInfo(new Dictionary<string, string> { ["driver"] = "hackrf", ["serial"] = "1234" });
        Assert.Equal("driver=hackrf,serial=1234", info.ArgsString);
        Assert.Equal("hackrf 1234", info.Label);
    }

    [Fact]
    public void A_missing_library_is_explained()
    {
        // SoapySDR is not shipped; where it is installed, enumerating just works.
        try
        {
            _ = SoapyNativeDriver.Instance.Enumerate();
        }
        catch (SoapyException ex)
        {
            Assert.Equal(SoapyNativeDriver.MissingLibraryMessage, ex.Message);
        }
    }

    [Fact]
    public void Both_native_drivers_load_in_one_process()
    {
        // .NET allows one DLL import resolver per assembly: the SDRplay and SoapySDR drivers share it.
        var sdrplay = Record.Exception(() => Sdrplay.SdrplayNativeDriver.Instance.ListDevices());
        var soapy = Record.Exception(() => SoapyNativeDriver.Instance.Enumerate());

        Assert.True(sdrplay is null or Sdrplay.SdrplayException, sdrplay?.ToString());
        Assert.True(soapy is null or SoapyException, soapy?.ToString());
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private sealed class FakeDriver : ISoapyDriver
    {
        public Exception? OpenError { get; init; }

        public bool HasAgc { get; init; } = true;

        public FakeDevice? Device { get; private set; }

        public string? OpenedWith { get; private set; }

        public IReadOnlyList<SoapyDeviceInfo> Enumerate() =>
            [new(new Dictionary<string, string> { ["driver"] = "rtlsdr", ["serial"] = "00000001", ["label"] = "Generic RTL2832U" })];

        public ISoapyDevice Open(string args)
        {
            if (OpenError is not null)
            {
                throw OpenError;
            }

            OpenedWith = args;
            return Device = new FakeDevice(HasAgc);
        }
    }

    private sealed class FakeDevice(bool hasAgc) : ISoapyDevice
    {
        /// <summary>The ranges SoapyRTLSDR reports.</summary>
        public static readonly SoapyRange[] RtlRates = [new(225_001, 300_000, 0), new(900_001, 3_200_000, 0)];

        private readonly ConcurrentQueue<(int Result, float[]? Data)> _reads = new();
        private volatile bool _streaming;

        public string DriverKey => "rtlsdr";

        public string HardwareKey => "R820T";

        public IReadOnlyList<SoapyRange> SampleRateRanges => [new(250_000, 250_000, 0), new(1_024_000, 1_024_000, 0), new(2_048_000, 2_048_000, 0)];

        public IReadOnlyList<SoapyRange> FrequencyRanges => [new(24e6, 1766e6, 0)];

        public IReadOnlyList<string> Antennas => ["RX"];

        public bool HasAutomaticGain => hasAgc;

        public SoapyRange GainRange => new(0, 49.6, 0);

        public List<string> Settings { get; } = [];

        public double SampleRate { get; private set; }

        public double Frequency { get; private set; }

        public string? Antenna { get; private set; }

        public bool AutomaticGain { get; private set; }

        public double Gain { get; private set; } = double.NaN;

        public bool Streaming => _streaming;

        public bool Disposed { get; private set; }

        public bool ReadAfterStop { get; private set; }

        public void WriteSetting(string key, string value) => Settings.Add($"{key}={value}");

        public void SetSampleRate(double rate) => SampleRate = rate;

        public void SetFrequency(double hz) => Frequency = hz;

        public void SetAntenna(string name) => Antenna = name;

        public void SetAutomaticGain(bool on) => AutomaticGain = on;

        public void SetGain(double db) => Gain = db;

        public int StartStream()
        {
            _streaming = true;
            return 1000;
        }

        public void Queue(float[] iq) => _reads.Enqueue((iq.Length / 2, iq));

        public void QueueResult(int result) => _reads.Enqueue((result, null));

        public int Read(Span<float> iq, int timeoutUs)
        {
            if (!_streaming)
            {
                ReadAfterStop = true;
                return SoapyErrors.StreamError;
            }

            if (!_reads.TryDequeue(out var read))
            {
                Thread.Sleep(5);
                return SoapyErrors.Timeout;
            }

            read.Data?.CopyTo(iq);
            return read.Result;
        }

        public void StopStream() => _streaming = false;

        public void Dispose()
        {
            StopStream();
            Disposed = true;
        }
    }
}
