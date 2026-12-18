using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Bladerf;

/// <summary>Gain settings of a bladeRF.</summary>
/// <param name="Automatic">The board's own AGC (on a bladeRF 1 it needs FPGA 0.7 or later).</param>
/// <param name="GainDb">Overall gain with AGC off, dB (clamped to the board's range).</param>
public sealed record BladerfGain(bool Automatic = true, int GainDb = 30)
{
    public static BladerfGain Default { get; } = new();
}

/// <summary>What a bladeRF stream opens and how it sets the board up.</summary>
/// <param name="Serial">The board's serial number.</param>
/// <param name="SampleRate">Samples per second.</param>
/// <param name="CenterHz">Centre frequency.</param>
/// <param name="Gain">Gain settings, or null for the default.</param>
/// <param name="Xb200">The XB-200 transverter is fitted (bladeRF 1): tunes HF and VHF from 60 kHz.</param>
public sealed record BladerfOptions(string Serial, int SampleRate, double CenterHz, BladerfGain? Gain = null, bool Xb200 = false);

/// <summary>
/// I/Q from a Nuand bladeRF (2.0 micro, or x40/x115) over USB, through libbladeRF. A bladeRF 2.0
/// tunes from 47 MHz and a bladeRF 1 from 300 MHz; a bladeRF 1 with the XB-200 transverter tunes HF.
/// </summary>
public sealed class BladerfSource : UsbSdrSource
{
    /// <summary>Rates offered, samples per second (a bladeRF 2.0 goes no lower than 521 kHz).</summary>
    public static IReadOnlyList<int> CommonSampleRates { get; } = [768_000, 1_000_000, 2_000_000, 4_000_000, 8_000_000];

    public const int DefaultSampleRate = 1_000_000;

    /// <summary>The 2 m APRS frequency in North America: a bladeRF without the XB-200 cannot reach HF.</summary>
    public const double DefaultCenterFrequencyHz = 144_390_000;

    /// <summary>The XB-200's lower limit.</summary>
    public const double Xb200MinimumHz = 60e3;

    /// <summary>Where the bladeRF 1 tunes on its own; the XB-200 handles everything below.</summary>
    private const double Bladerf1MinimumHz = 300e6;

    private readonly IBladerfDriver _driver;
    private readonly BladerfOptions _options;
    private BladerfGain _gain;
    private IBladerfDevice? _device;

    public BladerfSource(BladerfOptions options, IBladerfDriver? driver = null, ILoggerFactory? loggerFactory = null)
        : base(options.SampleRate, options.CenterHz, (ILogger?)loggerFactory?.CreateLogger<BladerfSource>() ?? NullLogger.Instance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Serial);
        if (!IsTunable(options.CenterHz))
        {
            throw new ArgumentOutOfRangeException(nameof(options), OuterRangeMessage(options.CenterHz));
        }

        _options = options;
        _gain = options.Gain ?? BladerfGain.Default;
        _driver = driver ?? BladerfNativeDriver.Instance;
    }

    public string Serial => _options.Serial;

    public bool Xb200 => _options.Xb200;

    public override string Name => $"bladeRF {ShortSerial}";

    private string ShortSerial => Serial.Length > 8 ? Serial[^8..] : Serial;

    public BladerfGain Gain => _gain;

    /// <summary>The gain set with AGC off, dB, once started (clamped to the board's range).</summary>
    public int GainDb { get; private set; }

    /// <summary>Board name, once started.</summary>
    public string? Board { get; private set; }

    /// <summary>Firmware version, once started.</summary>
    public string? Firmware { get; private set; }

    /// <summary>The analogue filter width in use, Hz, once started.</summary>
    public int BandwidthHz { get; private set; }

    /// <summary>What a bladeRF of some kind can tune: 60 kHz (bladeRF 1 with XB-200) – 6 GHz (bladeRF 2.0). The board has the last word.</summary>
    public static bool IsTunable(double hz) => hz is >= Xb200MinimumHz and <= 6e9;

    private static string OuterRangeMessage(double hz) => $"{hz / 1e3:0.###} kHz is outside what any bladeRF tunes (60 kHz – 6 GHz).";

    protected override string Label => $"{(string.IsNullOrEmpty(Board) ? "bladeRF" : Board)} …{ShortSerial}";

    protected override string RunningMessage =>
        $"Streaming at {SampleRate / 1e3:0.###} kHz{(_options.Xb200 ? " through the XB-200" : "")}{(string.IsNullOrEmpty(Firmware) ? "" : $", firmware {Firmware}")}.";

    protected override string? CheckFrequency(double hz)
    {
        if (!IsTunable(hz))
        {
            return OuterRangeMessage(hz);
        }

        if (_device is not { } device)
        {
            return null;
        }

        var range = device.FrequencyRange;
        if (_options.Xb200 && device.IsBladerf1)
        {
            range = range with { Minimum = Xb200MinimumHz };
        }

        if (range.Maximum > range.Minimum && !range.Contains(hz))
        {
            var below = !_options.Xb200 && device.IsBladerf1 && hz < Bladerf1MinimumHz ? " Below 300 MHz a bladeRF 1 needs the XB-200 transverter." : "";
            return $"{hz / 1e3:0.###} kHz is outside the {device.Board}'s range ({range.Minimum / 1e6:0.###} – {range.Maximum / 1e6:0.###} MHz).{below}";
        }

        return null;
    }

    protected override void OpenDevice()
    {
        var device = _driver.Open(Serial);
        _device = device;
        Board = device.Board;
        Firmware = device.Firmware;
        if (_options.Xb200)
        {
            if (!device.IsBladerf1)
            {
                throw new BladerfException($"The XB-200 transverter fits only a bladeRF 1 (x40/x115); this is a {device.Board}.");
            }

            device.AttachXb200();
        }

        if (CheckFrequency(CenterHz) is { } bad)
        {
            throw new BladerfException(bad);
        }

        var actual = device.SetSampleRate(RequestedSampleRate);
        if (Math.Abs(actual - RequestedSampleRate) > 1)
        {
            throw new BladerfException($"The {device.Board} cannot run at {RequestedSampleRate / 1e3:0.###} kHz (it offered {actual / 1e3:0.###} kHz).");
        }

        // A filter about 80% of the rate: the board rounds to the widths it has.
        BandwidthHz = device.SetBandwidth((int)(0.8 * RequestedSampleRate));
        device.SetFrequency(CenterHz);
        ApplyGain(device, _gain);
    }

    protected override void StartDevice() => _device!.Start(OnSamples);

    protected override void SetDeviceFrequency(double hz) => _device!.SetFrequency(hz);

    protected override string? DeviceStopReason => _device?.StopReason;

    protected override void CloseDevice()
    {
        var device = Interlocked.Exchange(ref _device, null);
        if (device is null)
        {
            return;
        }

        try
        {
            device.Stop();
        }
        finally
        {
            device.Dispose();
        }
    }

    protected override bool IsDeviceException(Exception ex) => ex is BladerfException;

    private void ApplyGain(IBladerfDevice device, BladerfGain gain)
    {
        device.SetAutomaticGain(gain.Automatic);
        if (gain.Automatic)
        {
            return;
        }

        var range = device.GainRange;
        GainDb = range.Maximum > range.Minimum
            ? (int)Math.Clamp(gain.GainDb, Math.Ceiling(range.Minimum), Math.Floor(range.Maximum))
            : gain.GainDb;
        device.SetGain(GainDb);
    }

    /// <summary>Changes the gain; applied at once when running, else at the next start. Returns null on success.</summary>
    public Task<string?> SetGainAsync(BladerfGain gain, CancellationToken ct = default) =>
        ChangeAsync(() => _gain = gain, () =>
        {
            ApplyGain(_device!, gain);
            Logger.LogInformation("bladeRF gain: {Gain}", gain);
        }, ct);
}
