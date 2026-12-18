using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Hackrf;

/// <summary>Gain settings of a HackRF: there is no AGC.</summary>
/// <param name="LnaDb">IF gain, 0–40 dB in 8 dB steps (a HackRF Pro has 0, 16 and 32).</param>
/// <param name="VgaDb">Baseband gain, 0–62 dB in 2 dB steps.</param>
/// <param name="Amp">The RF amplifier (about +11 dB): leave off near strong signals.</param>
public sealed record HackrfGain(int LnaDb = 16, int VgaDb = 24, bool Amp = false)
{
    public static HackrfGain Default { get; } = new();

    /// <summary>The HackRF One's LNA (IF) steps, dB.</summary>
    public static IReadOnlyList<int> LnaSteps { get; } = [0, 8, 16, 24, 32, 40];

    /// <summary>
    /// The HackRF Pro's LNA steps, dB. Its MAX2831 has three LNA settings; the firmware takes 0/8 as the lowest,
    /// 16/24 as the middle and 32/40 as the highest (about 33 dB above the lowest).
    /// </summary>
    public static IReadOnlyList<int> ProLnaSteps { get; } = [0, 16, 32];

    public static IReadOnlyList<int> VgaSteps { get; } = [.. Enumerable.Range(0, 32).Select(i => 2 * i)];

    public static IReadOnlyList<int> LnaStepsFor(HackrfModel model) => model == HackrfModel.Pro ? ProLnaSteps : LnaSteps;

    /// <summary>The same gain on the steps the HackRF One has.</summary>
    public HackrfGain Normalised => NormalisedFor(HackrfModel.One);

    /// <summary>The same gain on the steps <paramref name="model"/> has.</summary>
    public HackrfGain NormalisedFor(HackrfModel model) => this with
    {
        LnaDb = model == HackrfModel.Pro
            // As the Pro's firmware takes a HackRF One value: down to the step at or below it.
            ? ProLnaSteps.Last(s => s <= Math.Clamp(LnaDb, 0, 40))
            : 8 * (int)Math.Round(Math.Clamp(LnaDb, 0, 40) / 8.0, MidpointRounding.AwayFromZero),
        VgaDb = 2 * (int)Math.Round(Math.Clamp(VgaDb, 0, 62) / 2.0, MidpointRounding.AwayFromZero),
    };
}

/// <summary>
/// I/Q from a HackRF One or HackRF Pro over USB, through libhackrf, as 8-bit samples. A HackRF One's carry
/// a strong DC spike at the centre, removed here as samples arrive; still, tune so no wanted signal sits on
/// the centre. A HackRF Pro has no DC spike (it tunes off-centre and shifts back in its FPGA), and sets its
/// baseband filter itself.
/// </summary>
public sealed class HackrfSource : UsbSdrSource
{
    /// <summary>
    /// Rates offered, samples per second, for both models. The HackRF One and Pro are both specified to 20 MS/s, and
    /// libhackrf's own tools take 2 MS/s as the lowest; every channel decoded costs CPU per sample.
    /// </summary>
    public static IReadOnlyList<int> CommonSampleRates { get; } = [2_000_000, 4_000_000, 8_000_000, 10_000_000];

    public const int DefaultSampleRate = 2_000_000;
    public const double DefaultCenterFrequencyHz = 10_000_000;
    public const int MinSampleRate = 2_000_000;
    public const int MaxSampleRate = 20_000_000;

    /// <summary>DC removal time constant: a notch a few hertz wide at the centre.</summary>
    private const double DcTimeConstantSeconds = 0.05;

    private readonly IHackrfDriver _driver;
    private readonly double _dcAlpha;
    private volatile bool _removeDc = true;
    private HackrfGain _gain;
    private IHackrfDevice? _device;
    private double _dcI;
    private double _dcQ;

    /// <param name="model">
    /// The model expected, from the device list, or null when the list could not say: the centre frequency is checked
    /// against its range (the widest, a HackRF Pro's, when null). Once open, the board the receiver reports decides,
    /// and a board that does not say keeps the model expected, or counts as a HackRF One when that was null too.
    /// </param>
    public HackrfSource(string serial, int sampleRate, double centerHz, HackrfGain? gain = null, IHackrfDriver? driver = null, ILoggerFactory? loggerFactory = null,
        HackrfModel? model = HackrfModel.One)
        : base(sampleRate, centerHz, (ILogger?)loggerFactory?.CreateLogger<HackrfSource>() ?? NullLogger.Instance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, MinSampleRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleRate, MaxSampleRate);
        Serial = serial;
        Model = model;
        if (!IsTunable(centerHz, RangeModel))
        {
            throw new ArgumentOutOfRangeException(nameof(centerHz), RangeMessage(centerHz, RangeModel));
        }

        _gain = (gain ?? HackrfGain.Default).NormalisedFor(GainModel);
        _driver = driver ?? HackrfNativeDriver.Instance;
        _dcAlpha = 1 - Math.Exp(-1 / (sampleRate * DcTimeConstantSeconds));
    }

    public string Serial { get; }

    public override string Name => $"HackRF {ShortSerial}";

    private string ShortSerial => Serial.Length > 8 ? Serial[^8..] : Serial;

    public HackrfGain Gain => _gain;

    /// <summary>The model: the one expected until started (null when unknown), then the one the board reports.</summary>
    public HackrfModel? Model { get; private set; }

    /// <summary>The model whose range applies: while unknown, the widest.</summary>
    private HackrfModel RangeModel => Model ?? HackrfModel.Pro;

    /// <summary>The model whose gain steps apply: while unknown, the HackRF One's, which the Pro also accepts.</summary>
    private HackrfModel GainModel => Model ?? HackrfModel.One;

    /// <summary>Board name, once started.</summary>
    public string? Board { get; private set; }

    /// <summary>Firmware version, once started.</summary>
    public string? Firmware { get; private set; }

    /// <summary>Baseband filter width in use, Hz, once started; 0 on a HackRF Pro, which chooses its own.</summary>
    public int BasebandFilterHz { get; private set; }

    /// <summary>The HackRF One tunes 1 MHz – 6 GHz as specified.</summary>
    public static bool IsTunable(double hz) => IsTunable(hz, HackrfModel.One);

    /// <summary>Whether <paramref name="model"/> tunes to <paramref name="hz"/>: 1 MHz – 6 GHz on a HackRF One, 100 kHz – 7.1 GHz on a HackRF Pro.</summary>
    public static bool IsTunable(double hz, HackrfModel model) => hz >= HackrfModels.MinFrequencyHz(model) && hz <= HackrfModels.MaxFrequencyHz(model);

    private static string RangeMessage(double hz, HackrfModel model) =>
        $"{hz / 1e3:0.###} kHz is outside the {HackrfModels.Name(model)}'s range ({HackrfModels.RangeText(model)}).";

    protected override string Label => $"{(string.IsNullOrEmpty(Board) ? "HackRF" : Board)} …{ShortSerial}";

    protected override string? CheckFrequency(double hz) => IsTunable(hz, RangeModel) ? null : RangeMessage(hz, RangeModel);

    protected override string RunningMessage =>
        $"Streaming at {SampleRate / 1e3:0.###} kHz{(string.IsNullOrEmpty(Firmware) ? "" : $", firmware {Firmware}")}.";

    protected override void OpenDevice()
    {
        var device = _driver.Open(Serial);
        _device = device;
        Board = device.Board;
        Firmware = device.Firmware;
        // The board decides; when it does not say, the model expected, else a HackRF One (the safer range).
        Model = HackrfModels.FromBoard(device.Board) ?? Model ?? HackrfModel.One;
        var model = Model.Value;
        if (!IsTunable(CenterHz, model))
        {
            // The device list said otherwise, or did not say.
            throw new HackrfException(RangeMessage(CenterHz, model));
        }

        _gain = _gain.NormalisedFor(model);
        device.SetSampleRate(RequestedSampleRate);
        if (model == HackrfModel.Pro)
        {
            // The Pro's firmware sets the baseband filter from the sample rate and ignores requests.
            BasebandFilterHz = 0;
        }
        else
        {
            // The narrowest filter that keeps the span: the MAX2837 rounds down from 3/4 of the rate.
            BasebandFilterHz = device.SetBasebandFilter((int)(0.75 * RequestedSampleRate));
        }

        device.SetFrequency(CenterHz);
        ApplyGain(device, _gain);
        _dcI = _dcQ = 0;
        _removeDc = model != HackrfModel.Pro;
    }

    protected override void StartDevice() => _device!.Start(OnSamples);

    protected override void SetDeviceFrequency(double hz) => _device!.SetFrequency(hz);

    protected override string? DeviceStopReason => _device is { IsStreaming: false } ? "The HackRF stopped streaming (unplugged?)." : null;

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

    protected override bool IsDeviceException(Exception ex) => ex is HackrfException;

    /// <summary>Subtracts a slow running mean from I and Q: the HackRF One's DC offset. A HackRF Pro has none, so its samples pass as they are.</summary>
    protected override void Condition(Span<float> iq)
    {
        if (!_removeDc)
        {
            return;
        }

        var a = _dcAlpha;
        var dcI = _dcI;
        var dcQ = _dcQ;
        for (var k = 0; k + 1 < iq.Length; k += 2)
        {
            dcI += a * (iq[k] - dcI);
            dcQ += a * (iq[k + 1] - dcQ);
            iq[k] = (float)(iq[k] - dcI);
            iq[k + 1] = (float)(iq[k + 1] - dcQ);
        }

        _dcI = dcI;
        _dcQ = dcQ;
    }

    private static void ApplyGain(IHackrfDevice device, HackrfGain gain)
    {
        device.SetLnaGain(gain.LnaDb);
        device.SetVgaGain(gain.VgaDb);
        device.SetAmp(gain.Amp);
    }

    /// <summary>Changes the gain; applied at once when running, else at the next start. Returns null on success.</summary>
    public Task<string?> SetGainAsync(HackrfGain gain, CancellationToken ct = default)
    {
        gain = gain.NormalisedFor(GainModel);
        return ChangeAsync(() => _gain = gain, () =>
        {
            ApplyGain(_device!, gain);
            Logger.LogInformation("HackRF gain: {Gain}", gain);
        }, ct);
    }
}
