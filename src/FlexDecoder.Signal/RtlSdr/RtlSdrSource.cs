using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.RtlSdr;

/// <summary>How an RTL-SDR reaches HF.</summary>
public enum RtlSdrHfMode
{
    /// <summary>Direct sampling on the Q branch below 24 MHz, except on an R828D tuner (an RTL-SDR Blog V4 converts HF itself).</summary>
    Auto,

    /// <summary>Always through the tuner (VHF/UHF, or a V4 with the RTL-SDR Blog library).</summary>
    Off,

    /// <summary>Always direct sampling on the Q branch (RTL-SDR Blog V3 and most HF-modded dongles).</summary>
    DirectQ,

    /// <summary>Always direct sampling on the I branch (some modded dongles).</summary>
    DirectI,
}

/// <summary>Gain of an RTL-SDR.</summary>
/// <param name="Agc">The tuner's AGC and the RTL2832's digital AGC.</param>
/// <param name="GainDb">With AGC off: tuner gain, dB, set to the nearest step the tuner has.</param>
public sealed record RtlSdrGain(bool Agc = true, double GainDb = 30)
{
    public static RtlSdrGain Default { get; } = new();
}

/// <summary>What an RTL-SDR stream opens and how it sets the dongle up.</summary>
/// <param name="Index">Place in librtlsdr's list, used when the serial number does not pick one.</param>
/// <param name="Serial">Serial number, or null.</param>
/// <param name="SampleRate">Samples per second (225–300 kHz or 0.9–3.2 MHz).</param>
/// <param name="CenterHz">Centre frequency.</param>
/// <param name="Hf">How HF is reached.</param>
/// <param name="Ppm">Crystal correction, parts per million.</param>
/// <param name="BiasTee">Power on the antenna input for an active antenna or LNA.</param>
/// <param name="Gain">Gain settings, or null for the default.</param>
public sealed record RtlSdrOptions(int Index, string? Serial, int SampleRate, double CenterHz, RtlSdrHfMode Hf = RtlSdrHfMode.Auto, int Ppm = 0,
    bool BiasTee = false, RtlSdrGain? Gain = null);

/// <summary>
/// I/Q from an RTL-SDR dongle over USB, through librtlsdr (osmocom's or the RTL-SDR Blog's).
/// HF comes through direct sampling on a V3, or the V4's own upconverter with the RTL-SDR Blog
/// library; the app owns the tuning and switches direct sampling as a retune crosses 24 MHz.
/// </summary>
public sealed class RtlSdrSource : UsbSdrSource
{
    /// <summary>Rates offered, samples per second: within the RTL2832's ranges, and the usual ones.</summary>
    public static IReadOnlyList<int> CommonSampleRates { get; } = [250_000, 1_024_000, 1_200_000, 1_440_000, 1_800_000, 2_048_000, 2_400_000];

    public const int DefaultSampleRate = 1_024_000;
    public const double DefaultCenterFrequencyHz = 10_000_000;

    /// <summary>Below this, Auto uses direct sampling.</summary>
    public const double DirectSamplingBelowHz = 24e6;

    /// <summary>Direct sampling covers up to half the RTL2832's 28.8 MHz clock.</summary>
    public const double DirectSamplingMaxHz = 28.8e6;

    private readonly IRtlSdrDriver _driver;
    private readonly RtlSdrOptions _options;
    private RtlSdrGain _gain;
    private IRtlSdrDevice? _device;
    private int _directSampling = -1;

    public RtlSdrSource(RtlSdrOptions options, IRtlSdrDriver? driver = null, ILoggerFactory? loggerFactory = null)
        : base(options.SampleRate, options.CenterHz, (ILogger?)loggerFactory?.CreateLogger<RtlSdrSource>() ?? NullLogger.Instance)
    {
        if (!IsValidSampleRate(options.SampleRate))
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"An RTL-SDR runs at 225–300 kHz or 0.9–3.2 MHz, not {options.SampleRate / 1e3:0.###} kHz.");
        }

        if (!IsTunable(options.CenterHz))
        {
            throw new ArgumentOutOfRangeException(nameof(options), OuterRangeMessage(options.CenterHz));
        }

        _options = options;
        _gain = options.Gain ?? RtlSdrGain.Default;
        _driver = driver ?? RtlSdrNativeDriver.Instance;
    }

    public RtlSdrOptions Options => _options;

    public override string Name => $"RTL-SDR {(string.IsNullOrEmpty(_options.Serial) ? $"#{_options.Index}" : _options.Serial)}";

    public RtlSdrGain Gain => _gain;

    /// <summary>The tuner chip, once started.</summary>
    public string? Tuner { get; private set; }

    /// <summary>Whether direct sampling is in use, once started.</summary>
    public bool DirectSampling => _directSampling > 0;

    /// <summary>The fixed tuner gain in use with AGC off, dB, once started.</summary>
    public double TunerGainDb { get; private set; }

    /// <summary>Whether the bias-T is on, once started.</summary>
    public bool BiasTeeOn { get; private set; }

    public static bool IsValidSampleRate(int rate) => rate is > 225_000 and <= 300_000 or > 900_000 and <= 3_200_000;

    /// <summary>Direct sampling from 500 kHz to the R820T's top at 1766 MHz; the tuner and mode have the last word.</summary>
    public static bool IsTunable(double hz) => hz is >= 500e3 and <= 1766e6;

    private static string OuterRangeMessage(double hz) => $"{hz / 1e3:0.###} kHz is outside what an RTL-SDR tunes (500 kHz – 1766 MHz).";

    /// <summary>The direct-sampling mode for <paramref name="hz"/>: 0 off, 1 I branch, 2 Q branch.</summary>
    public static int DirectSamplingFor(RtlSdrHfMode mode, double hz, string? tuner) => mode switch
    {
        RtlSdrHfMode.Off => 0,
        RtlSdrHfMode.DirectQ => 2,
        RtlSdrHfMode.DirectI => 1,
        _ => hz < DirectSamplingBelowHz && tuner != "R828D" ? 2 : 0,
    };

    protected override string Label => $"RTL-SDR{(string.IsNullOrEmpty(Tuner) ? "" : $" ({Tuner})")}";

    protected override string RunningMessage =>
        $"Streaming at {SampleRate / 1e3:0.###} kHz{(DirectSampling ? ", direct sampling" : "")}{(BiasTeeOn ? ", bias-T on" : "")}.";

    protected override string? CheckFrequency(double hz)
    {
        if (!IsTunable(hz))
        {
            return OuterRangeMessage(hz);
        }

        if (DirectSamplingFor(_options.Hf, hz, Tuner) > 0 && hz > DirectSamplingMaxHz)
        {
            return $"{hz / 1e3:0.###} kHz is above direct sampling's 28.8 MHz: set HF to Auto or Off for VHF.";
        }

        return null;
    }

    protected override void OpenDevice()
    {
        var device = _driver.Open(_options.Index, _options.Serial);
        _device = device;
        Tuner = device.Tuner;
        if (CheckFrequency(CenterHz) is { } bad)
        {
            throw new RtlSdrException(bad);
        }

        device.SetSampleRate(RequestedSampleRate);
        if (_options.Ppm != 0)
        {
            device.SetFrequencyCorrection(_options.Ppm);
        }

        _directSampling = -1;
        Tune(device, CenterHz);
        ApplyGain(device, _gain);
        if (_options.BiasTee)
        {
            device.SetBiasTee(true);
            BiasTeeOn = true;
        }
    }

    /// <summary>Switches direct sampling as the frequency needs, then tunes.</summary>
    private void Tune(IRtlSdrDevice device, double hz)
    {
        var mode = DirectSamplingFor(_options.Hf, hz, Tuner);
        if (mode != _directSampling)
        {
            device.SetDirectSampling(mode);
            _directSampling = mode;
            Logger.LogInformation("RTL-SDR direct sampling {Mode}", mode switch { 1 => "I", 2 => "Q", _ => "off" });
        }

        device.SetFrequency(hz);
    }

    protected override void StartDevice() => _device!.Start(OnSamples);

    protected override void SetDeviceFrequency(double hz) => Tune(_device!, hz);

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
            if (BiasTeeOn)
            {
                // Leave the antenna input unpowered for the next program.
                device.SetBiasTee(false);
                BiasTeeOn = false;
            }
        }
        finally
        {
            device.Dispose();
        }
    }

    protected override bool IsDeviceException(Exception ex) => ex is RtlSdrException;

    private void ApplyGain(IRtlSdrDevice device, RtlSdrGain gain)
    {
        device.SetRtlAgc(gain.Agc);
        device.SetTunerAgc(gain.Agc);
        if (gain.Agc)
        {
            return;
        }

        var steps = device.TunerGainsDb;
        TunerGainDb = steps.Count == 0 ? gain.GainDb : steps.MinBy(g => Math.Abs(g - gain.GainDb));
        device.SetTunerGain(TunerGainDb);
    }

    /// <summary>Changes the gain; applied at once when running, else at the next start. Returns null on success.</summary>
    public Task<string?> SetGainAsync(RtlSdrGain gain, CancellationToken ct = default) =>
        ChangeAsync(() => _gain = gain, () =>
        {
            ApplyGain(_device!, gain);
            Logger.LogInformation("RTL-SDR gain: {Gain}", gain);
        }, ct);
}
