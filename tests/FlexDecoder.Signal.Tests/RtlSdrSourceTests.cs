using FlexDecoder.Signal.RtlSdr;

namespace FlexDecoder.Signal.Tests;

public sealed class RtlSdrSourceTests
{
    private static RtlSdrOptions Options(double centerHz = 10_000_000, int rate = 1_024_000, RtlSdrHfMode hf = RtlSdrHfMode.Auto,
        int ppm = 0, bool biasTee = false, RtlSdrGain? gain = null) =>
        new(0, "00000102", rate, centerHz, hf, ppm, biasTee, gain);

    [Fact]
    public async Task HF_on_a_V3_starts_in_direct_sampling()
    {
        var driver = new FakeDriver();
        await using var source = new RtlSdrSource(Options(ppm: -3, gain: new RtlSdrGain(Agc: false, GainDb: 31)), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        var device = driver.Device!;
        Assert.Equal("00000102", driver.OpenedSerial);
        Assert.Equal(1_024_000, device.SampleRate);
        Assert.Equal(-3, device.Ppm);
        Assert.Equal(2, device.DirectSampling);
        Assert.Equal(10_000_000, device.Frequency);
        Assert.False(device.TunerAgc);
        Assert.False(device.RtlAgc);
        Assert.Equal(29.7, device.TunerGain);
        Assert.Equal(29.7, source.TunerGainDb);
        Assert.True(source.DirectSampling);
        Assert.Equal("R820T", source.Tuner);
        Assert.Equal("RTL-SDR 00000102", source.Name);
        Assert.Contains("direct sampling", source.StatusMessage);
    }

    [Fact]
    public void Auto_picks_direct_sampling_by_frequency_and_tuner()
    {
        Assert.Equal(2, RtlSdrSource.DirectSamplingFor(RtlSdrHfMode.Auto, 7e6, "R820T"));
        Assert.Equal(0, RtlSdrSource.DirectSamplingFor(RtlSdrHfMode.Auto, 144.39e6, "R820T"));
        // A V4 (R828D) converts HF itself.
        Assert.Equal(0, RtlSdrSource.DirectSamplingFor(RtlSdrHfMode.Auto, 7e6, "R828D"));
        Assert.Equal(1, RtlSdrSource.DirectSamplingFor(RtlSdrHfMode.DirectI, 7e6, "R820T"));
        Assert.Equal(0, RtlSdrSource.DirectSamplingFor(RtlSdrHfMode.Off, 7e6, "R820T"));
    }

    [Fact]
    public async Task A_retune_across_24_MHz_switches_direct_sampling()
    {
        var driver = new FakeDriver();
        await using var source = new RtlSdrSource(Options(centerHz: 14_100_000), driver);
        await source.StartAsync();
        Assert.Equal(2, driver.Device!.DirectSampling);

        Assert.Null(await source.RetuneAsync(144_390_000));
        Assert.Equal(0, driver.Device.DirectSampling);
        Assert.Equal(144_390_000, driver.Device.Frequency);

        Assert.Null(await source.RetuneAsync(7_074_000));
        Assert.Equal(2, driver.Device.DirectSampling);
        Assert.Equal(3, driver.Device.DirectSamplingCalls);
    }

    [Fact]
    public async Task Forced_direct_sampling_refuses_VHF()
    {
        var driver = new FakeDriver();
        await using var source = new RtlSdrSource(Options(centerHz: 7_000_000, hf: RtlSdrHfMode.DirectQ), driver);
        await source.StartAsync();

        Assert.Contains("28.8 MHz", await source.RetuneAsync(144_390_000));
        Assert.Equal(7_000_000, driver.Device!.Frequency);
    }

    [Fact]
    public async Task A_V4_tunes_HF_without_direct_sampling()
    {
        var driver = new FakeDriver { Tuner = "R828D" };
        await using var source = new RtlSdrSource(Options(centerHz: 7_074_000), driver);

        await source.StartAsync();

        Assert.Equal(0, driver.Device!.DirectSampling);
        Assert.False(source.DirectSampling);
    }

    [Fact]
    public async Task The_bias_T_is_switched_on_and_off_again_at_stop()
    {
        var driver = new FakeDriver();
        var source = new RtlSdrSource(Options(biasTee: true), driver);
        await source.StartAsync();
        Assert.True(driver.Device!.BiasTee);
        Assert.True(source.BiasTeeOn);

        await source.StopAsync();

        Assert.False(driver.Device.BiasTee);
        Assert.True(driver.Device.Disposed);
    }

    [Fact]
    public async Task A_library_without_bias_T_faults_with_the_reason()
    {
        var driver = new FakeDriver { NoBiasTee = true };
        await using var source = new RtlSdrSource(Options(biasTee: true), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("RTL-SDR Blog", source.StatusMessage);
    }

    [Fact]
    public async Task Samples_are_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new RtlSdrSource(Options(rate: 1_024_000), driver);
        await source.StartAsync();

        // 1.024 MS/s → 10 240 pairs per block; five transfers of 8192 pairs give four blocks.
        for (var k = 0; k < 5; k++)
        {
            driver.Device!.Push(new float[2 * 8192]);
        }

        var blocks = 0;
        while (source.Samples.TryRead(out var block))
        {
            Assert.Equal(10_240, block.SampleCount);
            blocks++;
        }

        Assert.Equal(4, blocks);
    }

    [Fact]
    public async Task Gain_changes_apply_to_a_running_dongle()
    {
        var driver = new FakeDriver();
        await using var source = new RtlSdrSource(Options(), driver);
        await source.StartAsync();
        Assert.True(driver.Device!.TunerAgc);

        Assert.Null(await source.SetGainAsync(new RtlSdrGain(Agc: false, GainDb: 44)));

        Assert.False(driver.Device.TunerAgc);
        Assert.Equal(43.9, driver.Device.TunerGain);
    }

    [Fact]
    public async Task A_dongle_that_stops_reading_faults_the_stream()
    {
        var driver = new FakeDriver();
        await using var source = new RtlSdrSource(Options(), driver);
        await source.StartAsync();

        driver.Device!.StopReason = "The RTL-SDR stopped streaming (librtlsdr error -5): unplugged?";
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (source.State == SignalSourceState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("unplugged", source.StatusMessage);
    }

    [Fact]
    public void Rates_outside_the_RTL2832s_ranges_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtlSdrSource(Options(rate: 500_000), new FakeDriver()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtlSdrSource(Options(centerHz: 100e3), new FakeDriver()));
        Assert.True(RtlSdrSource.IsValidSampleRate(250_000));
        Assert.True(RtlSdrSource.IsValidSampleRate(2_400_000));
        Assert.False(RtlSdrSource.IsValidSampleRate(3_300_000));
    }

    [Fact]
    public void A_missing_library_is_explained()
    {
        // librtlsdr is not shipped; where it is installed, listing just works.
        try
        {
            _ = RtlSdrNativeDriver.Instance.ListDevices();
        }
        catch (RtlSdrException ex)
        {
            Assert.Equal(RtlSdrNativeDriver.MissingLibraryMessage, ex.Message);
        }
    }

    private sealed class FakeDriver : IRtlSdrDriver
    {
        public FakeDevice? Device { get; private set; }

        public string Tuner { get; init; } = "R820T";

        public bool NoBiasTee { get; init; }

        public string? OpenedSerial { get; private set; }

        public IReadOnlyList<RtlSdrDeviceInfo> ListDevices() => [new(0, "00000102", "RTLSDRBlog Blog V3")];

        public IRtlSdrDevice Open(int index, string? serial)
        {
            OpenedSerial = serial;
            return Device = new FakeDevice(Tuner, NoBiasTee);
        }
    }

    private sealed class FakeDevice(string tuner, bool noBiasTee) : IRtlSdrDevice
    {
        private IqSamplesHandler? _handler;

        public string Tuner { get; } = tuner;

        /// <summary>The R820T's steps.</summary>
        public IReadOnlyList<double> TunerGainsDb { get; } =
            [0.0, 0.9, 1.4, 2.7, 3.7, 7.7, 8.7, 12.5, 14.4, 15.7, 16.6, 19.7, 20.7, 22.9, 25.4, 28.0, 29.7, 32.8, 33.8, 36.4, 37.2, 38.6, 40.2, 42.1, 43.4, 43.9, 44.5, 48.0, 49.6];

        public string? StopReason { get; set; }

        public bool Disposed { get; private set; }

        public int SampleRate { get; private set; }

        public double Frequency { get; private set; }

        public int Ppm { get; private set; }

        public int DirectSampling { get; private set; } = -1;

        public int DirectSamplingCalls { get; private set; }

        public bool TunerAgc { get; private set; }

        public bool RtlAgc { get; private set; }

        public double TunerGain { get; private set; }

        public bool BiasTee { get; private set; }

        public void SetSampleRate(int sampleRate) => SampleRate = sampleRate;

        public void SetFrequency(double hz) => Frequency = hz;

        public void SetFrequencyCorrection(int ppm) => Ppm = ppm;

        public void SetDirectSampling(int mode)
        {
            DirectSampling = mode;
            DirectSamplingCalls++;
        }

        public void SetTunerAgc(bool on) => TunerAgc = on;

        public void SetTunerGain(double db) => TunerGain = db;

        public void SetRtlAgc(bool on) => RtlAgc = on;

        public void SetBiasTee(bool on)
        {
            if (noBiasTee)
            {
                throw new RtlSdrException("This rtlsdr.dll has no bias-T control: use the RTL-SDR Blog's build of librtlsdr.");
            }

            BiasTee = on;
        }

        public void Start(IqSamplesHandler handler) => _handler = handler;

        public void Stop() => _handler = null;

        public void Push(ReadOnlySpan<float> iq) => _handler?.Invoke(iq, 0);

        public void Dispose() => Disposed = true;
    }
}
