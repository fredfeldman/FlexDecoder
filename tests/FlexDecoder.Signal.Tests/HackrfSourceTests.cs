using FlexDecoder.Signal.Hackrf;

namespace FlexDecoder.Signal.Tests;

public sealed class HackrfSourceTests
{
    private const string Serial = "0000000000000000457863c8234c5f4f";

    [Fact]
    public async Task Start_configures_the_receiver_and_streams()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 4_000_000, 14_100_000, new HackrfGain(LnaDb: 24, VgaDb: 30, Amp: true), driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        var device = driver.Device!;
        Assert.Equal(Serial, device.Serial);
        Assert.Equal(4_000_000, device.SampleRate);
        Assert.Equal(3_000_000, device.FilterAsked);
        Assert.Equal(14_100_000, device.Frequency);
        Assert.Equal(24, device.Lna);
        Assert.Equal(30, device.Vga);
        Assert.True(device.Amp);
        Assert.True(device.IsStreaming);
        Assert.Equal(4_000_000, source.SampleRate);
        Assert.Equal(14_100_000, source.CenterFrequencyHz);
        Assert.Equal("HackRF One", source.Board);
        Assert.Equal("2024.02.1", source.Firmware);
        Assert.Equal("HackRF 234c5f4f", source.Name);
        Assert.Equal(SampleKind.Complex, source.Kind);
    }

    [Fact]
    public void Gain_is_put_on_the_steps_the_HackRF_has()
    {
        var gain = new HackrfGain(LnaDb: 21, VgaDb: 63, Amp: false).Normalised;

        Assert.Equal(24, gain.LnaDb);
        Assert.Equal(62, gain.VgaDb);
        Assert.Equal(0, new HackrfGain(LnaDb: -5, VgaDb: 3).Normalised.LnaDb);
    }

    [Fact]
    public void Rates_and_frequencies_outside_the_HackRF_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HackrfSource(Serial, 1_000_000, 10e6, driver: new FakeDriver()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HackrfSource(Serial, 2_000_000, 500e3, driver: new FakeDriver()));
        Assert.False(HackrfSource.IsTunable(7e9));
        Assert.True(HackrfSource.IsTunable(1e6));
    }

    [Fact]
    public async Task Transfers_are_gathered_into_10_ms_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);
        await source.StartAsync();

        // 2 MS/s → 20 000 pairs per block. Send 2.5 blocks in odd-sized transfers.
        var sent = new float[2 * 50_000];
        for (var at = 0; at < sent.Length; at += 2 * 7_000)
        {
            driver.Device!.Push(sent.AsSpan(at, Math.Min(2 * 7_000, sent.Length - at)));
        }

        var blocks = Drain(source);
        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b =>
        {
            Assert.Equal(20_000, b.SampleCount);
            Assert.Equal(2_000_000, b.SampleRate);
            Assert.Equal(10_000_000, b.CenterFrequencyHz);
        });
    }

    [Fact]
    public async Task The_DC_offset_is_removed()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);
        await source.StartAsync();

        // A tone at 100 kHz riding on a large DC offset, for 0.5 s (ten time constants).
        var n = 1_000_000;
        var iq = new float[2 * n];
        for (var k = 0; k < n; k++)
        {
            var phase = 2 * Math.PI * 100e3 * k / 2e6;
            iq[2 * k] = (float)(0.3 + 0.2 * Math.Cos(phase));
            iq[(2 * k) + 1] = (float)(-0.2 + 0.2 * Math.Sin(phase));
        }

        driver.Device!.Push(iq);
        var last = Drain(source)[^1].Samples.ToArray();

        double meanI = 0, meanQ = 0, power = 0;
        for (var k = 0; k < last.Length; k += 2)
        {
            meanI += last[k];
            meanQ += last[k + 1];
            power += (last[k] * last[k]) + (last[k + 1] * last[k + 1]);
        }

        var pairs = last.Length / 2;
        Assert.InRange(Math.Abs(meanI / pairs), 0, 0.005);
        Assert.InRange(Math.Abs(meanQ / pairs), 0, 0.005);
        // The tone itself (power 0.04) is untouched.
        Assert.InRange(power / pairs, 0.039, 0.041);
    }

    [Fact]
    public async Task Retune_moves_the_receiver_and_the_blocks()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);
        await source.StartAsync();

        Assert.True(((ITunableSource)source).CanRetune);
        Assert.Null(await source.RetuneAsync(144_390_000));
        Assert.Equal(144_390_000, driver.Device!.Frequency);
        Assert.Equal(144_390_000, source.CenterFrequencyHz);
        Assert.Contains("outside", await source.RetuneAsync(100e3));
    }

    [Fact]
    public async Task Gain_changes_apply_to_a_running_receiver()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);
        await source.StartAsync();

        Assert.Null(await source.SetGainAsync(new HackrfGain(LnaDb: 40, VgaDb: 13, Amp: true)));

        Assert.Equal(40, driver.Device!.Lna);
        Assert.Equal(14, driver.Device.Vga);
        Assert.True(driver.Device.Amp);
        Assert.Equal(14, source.Gain.VgaDb);
    }

    [Fact]
    public async Task A_failed_open_faults_with_the_reason()
    {
        var driver = new FakeDriver { OpenError = new HackrfException(HackrfNativeDriver.MissingLibraryMessage) };
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal(HackrfNativeDriver.MissingLibraryMessage, source.StatusMessage);
    }

    [Fact]
    public async Task An_unplugged_receiver_faults_the_stream()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);
        await source.StartAsync();

        driver.Device!.IsStreaming = false;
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
    public async Task Stop_closes_the_receiver()
    {
        var driver = new FakeDriver();
        var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver);
        await source.StartAsync();

        await source.StopAsync();

        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.True(driver.Device!.Disposed);
        Assert.Contains("not running", await source.RetuneAsync(11e6));
    }

    [Fact]
    public void A_missing_library_is_explained()
    {
        // libhackrf is not shipped; where it is installed, listing just works.
        try
        {
            _ = HackrfNativeDriver.Instance.ListDevices();
        }
        catch (HackrfException ex)
        {
            Assert.Equal(HackrfNativeDriver.MissingLibraryMessage, ex.Message);
        }
    }

    [Fact]
    public async Task A_HackRF_Pro_is_named_and_configured_for_its_radio()
    {
        var driver = new FakeDriver(HackrfModels.ProName);
        await using var source = new HackrfSource(Serial, 8_000_000, 433_920_000, new HackrfGain(LnaDb: 24, VgaDb: 30, Amp: true), driver, model: HackrfModel.Pro);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        var device = driver.Device!;
        Assert.Equal("HackRF Pro", source.Board);
        Assert.Equal(HackrfModel.Pro, source.Model);
        Assert.Equal(8_000_000, device.SampleRate);
        Assert.Equal(433_920_000, device.Frequency);
        // The Pro chooses its own baseband filter: none is asked for.
        Assert.Equal(-1, device.FilterAsked);
        Assert.Equal(0, source.BasebandFilterHz);
        // Its LNA has 0, 16 and 32 dB; 24 goes down to 16, as its firmware would take it.
        Assert.Equal(16, device.Lna);
        Assert.Equal(30, device.Vga);
        Assert.True(device.Amp);
        Assert.Equal(16, source.Gain.LnaDb);
    }

    [Fact]
    public void The_HackRF_Pro_tunes_wider_than_the_One()
    {
        Assert.True(HackrfSource.IsTunable(100e3, HackrfModel.Pro));
        Assert.True(HackrfSource.IsTunable(7.1e9, HackrfModel.Pro));
        Assert.False(HackrfSource.IsTunable(99e3, HackrfModel.Pro));
        Assert.False(HackrfSource.IsTunable(7.2e9, HackrfModel.Pro));
        Assert.False(HackrfSource.IsTunable(500e3, HackrfModel.One));
        Assert.False(HackrfSource.IsTunable(6.5e9, HackrfModel.One));
        Assert.True(HackrfSource.IsTunable(6.5e9, HackrfModel.Pro));

        // A Pro takes 500 kHz and 6.5 GHz; a One (the default) refuses them.
        _ = new HackrfSource(Serial, 2_000_000, 500e3, driver: new FakeDriver(HackrfModels.ProName), model: HackrfModel.Pro);
        _ = new HackrfSource(Serial, 2_000_000, 6.5e9, driver: new FakeDriver(HackrfModels.ProName), model: HackrfModel.Pro);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HackrfSource(Serial, 2_000_000, 6.5e9, driver: new FakeDriver()));
    }

    [Fact]
    public async Task A_HackRF_Pro_retunes_across_its_range()
    {
        var driver = new FakeDriver(HackrfModels.ProName);
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver, model: HackrfModel.Pro);
        await source.StartAsync();

        Assert.Null(await source.RetuneAsync(150e3));
        Assert.Equal(150e3, driver.Device!.Frequency);
        Assert.Null(await source.RetuneAsync(7e9));
        Assert.Equal(7e9, driver.Device.Frequency);
        Assert.Contains("HackRF Pro's range (100 kHz – 7.1 GHz)", await source.RetuneAsync(50e3));
    }

    [Fact]
    public async Task A_HackRF_Pros_samples_keep_their_centre()
    {
        // The Pro has no DC spike, so nothing at the centre is taken away.
        var driver = new FakeDriver(HackrfModels.ProName);
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver, model: HackrfModel.Pro);
        await source.StartAsync();

        var iq = new float[2 * 40_000];
        for (var k = 0; k < iq.Length; k += 2)
        {
            iq[k] = 0.25f;
            iq[k + 1] = -0.125f;
        }

        driver.Device!.Push(iq);
        var blocks = Drain(source);

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks.SelectMany(b => b.Samples.ToArray().Chunk(2)), pair =>
        {
            Assert.Equal(0.25f, pair[0]);
            Assert.Equal(-0.125f, pair[1]);
        });
    }

    [Fact]
    public async Task The_board_decides_when_the_list_could_not_say()
    {
        // Unknown before opening: any frequency either model tunes is accepted, and the board then decides.
        var pro = new FakeDriver(HackrfModels.ProName);
        await using (var source = new HackrfSource(Serial, 2_000_000, 500e3, driver: pro, model: null))
        {
            Assert.Null(source.Model);
            await source.StartAsync();
            Assert.Equal(SignalSourceState.Running, source.State);
            Assert.Equal(HackrfModel.Pro, source.Model);
        }

        // A One at 500 kHz is refused once its board is read, and closed again.
        var one = new FakeDriver();
        await using var tooLow = new HackrfSource(Serial, 2_000_000, 500e3, driver: one, model: null);
        await tooLow.StartAsync();
        Assert.Equal(SignalSourceState.Faulted, tooLow.State);
        Assert.Contains("HackRF One's range (1 MHz – 6 GHz)", tooLow.StatusMessage);
        Assert.True(one.Device!.Disposed);
    }

    [Fact]
    public async Task A_HackRF_listed_as_a_Pro_but_reporting_a_One_is_held_to_the_Ones_range()
    {
        var driver = new FakeDriver();
        await using var source = new HackrfSource(Serial, 2_000_000, 6.5e9, driver: driver, model: HackrfModel.Pro);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal(HackrfModel.One, source.Model);
        Assert.Contains("outside the HackRF One's range", source.StatusMessage);
    }

    [Fact]
    public async Task Gain_changes_on_a_running_Pro_use_its_LNA_steps()
    {
        var driver = new FakeDriver(HackrfModels.ProName);
        await using var source = new HackrfSource(Serial, 2_000_000, 10_000_000, driver: driver, model: HackrfModel.Pro);
        await source.StartAsync();

        Assert.Null(await source.SetGainAsync(new HackrfGain(LnaDb: 40, VgaDb: 20)));
        Assert.Equal(32, driver.Device!.Lna);
        Assert.Null(await source.SetGainAsync(new HackrfGain(LnaDb: 8, VgaDb: 20)));
        Assert.Equal(0, driver.Device.Lna);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(8, 0)]
    [InlineData(15, 0)]
    [InlineData(16, 16)]
    [InlineData(24, 16)]
    [InlineData(32, 32)]
    [InlineData(40, 32)]
    [InlineData(99, 32)]
    [InlineData(-3, 0)]
    public void Pro_LNA_gain_goes_down_to_its_step(int asked, int expected)
    {
        Assert.Equal(expected, new HackrfGain(LnaDb: asked).NormalisedFor(HackrfModel.Pro).LnaDb);
        Assert.Contains(expected, HackrfGain.LnaStepsFor(HackrfModel.Pro));
    }

    [Fact]
    public void One_gain_is_unchanged_by_the_Pro()
    {
        foreach (var lna in Enumerable.Range(-5, 50))
        {
            var gain = new HackrfGain(LnaDb: lna, VgaDb: lna);
            Assert.Equal(gain.Normalised, gain.NormalisedFor(HackrfModel.One));
        }

        Assert.Equal(HackrfGain.LnaSteps, HackrfGain.LnaStepsFor(HackrfModel.One));
    }

    [Theory]
    [InlineData("HackRF One", HackrfModel.One)]
    [InlineData("HackRF Pro", HackrfModel.Pro)]
    [InlineData("Praline", HackrfModel.Pro)]
    [InlineData("HackRF Jawbreaker", HackrfModel.One)]
    [InlineData("rad1o", HackrfModel.One)]
    [InlineData("HackRF", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Board_names_tell_the_model(string? board, HackrfModel? expected)
    {
        Assert.Equal(expected, HackrfModels.FromBoard(board));
    }

    [Theory]
    [InlineData(2, "HackRF One")]
    [InlineData(4, "HackRF One")]
    [InlineData(5, "HackRF Pro")]
    [InlineData(0xFE, "")]
    [InlineData(0xFF, "")]
    [InlineData(1, "Jawbreaker")]
    [InlineData(3, "rad1o")]
    public void Board_IDs_are_named_without_relying_on_a_new_libhackrf(int id, string expected)
    {
        // An older libhackrf does not know ID 5; the library's name is used only for the boards not named here.
        static string? Library(byte i) => i switch { 1 => "Jawbreaker", 3 => "rad1o", 5 => "unrecognized", _ => "library" };

        Assert.Equal(expected, HackrfNativeDriver.BoardIdName((byte)id, Library));
    }

    private static List<SampleBlock> Drain(SignalSourceBase source)
    {
        var blocks = new List<SampleBlock>();
        while (source.Samples.TryRead(out var block))
        {
            blocks.Add(block);
        }

        return blocks;
    }

    private sealed class FakeDriver(string board = "HackRF One") : IHackrfDriver
    {
        public FakeDevice? Device { get; private set; }

        public Exception? OpenError { get; init; }

        public IReadOnlyList<HackrfDeviceInfo> ListDevices() => [new(Serial, board)];

        public IHackrfDevice Open(string serial)
        {
            if (OpenError is not null)
            {
                throw OpenError;
            }

            return Device = new FakeDevice(serial, board);
        }
    }

    private sealed class FakeDevice(string serial, string board) : IHackrfDevice
    {
        private IqSamplesHandler? _handler;

        public string Serial { get; } = serial;

        public string Board { get; } = board;

        public string Firmware => "2024.02.1";

        public bool IsStreaming { get; set; }

        public bool Disposed { get; private set; }

        public int SampleRate { get; private set; }

        /// <summary>The filter width last asked for; -1 when never asked.</summary>
        public int FilterAsked { get; private set; } = -1;

        public double Frequency { get; private set; }

        public int Lna { get; private set; }

        public int Vga { get; private set; }

        public bool Amp { get; private set; }

        public void SetSampleRate(int sampleRate) => SampleRate = sampleRate;

        public int SetBasebandFilter(int hz)
        {
            FilterAsked = hz;
            return 2_750_000;
        }

        public void SetFrequency(double hz) => Frequency = hz;

        public void SetLnaGain(int db) => Lna = db;

        public void SetVgaGain(int db) => Vga = db;

        public void SetAmp(bool on) => Amp = on;

        public void Start(IqSamplesHandler handler)
        {
            _handler = handler;
            IsStreaming = true;
        }

        public void Stop()
        {
            _handler = null;
            IsStreaming = false;
        }

        public void Push(ReadOnlySpan<float> iq) => _handler?.Invoke(iq, 0);

        public void Dispose() => Disposed = true;
    }
}
