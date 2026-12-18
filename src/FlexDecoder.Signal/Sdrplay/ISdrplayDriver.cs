namespace FlexDecoder.Signal.Sdrplay;

/// <summary>A failure reported by the SDRplay API, or the API missing.</summary>
public sealed class SdrplayException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>An RSP as the API lists it.</summary>
/// <param name="Serial">Serial number, as printed.</param>
/// <param name="HardwareId">The API's hardware version (SDRPLAY_RSP1A_ID …).</param>
public sealed record SdrplayDeviceInfo(string Serial, int HardwareId)
{
    public string Model => SdrplayModels.Name(HardwareId);

    public string DisplayName => $"{Model} {Serial}";
}

/// <summary>Antenna input. Which ones exist depends on the model; <see cref="Default"/> leaves the API's choice.</summary>
public enum SdrplayAntenna
{
    Default,
    A,
    B,
    C,
    HiZ,
}

/// <summary>Gain settings: AGC, or a fixed gain reduction and LNA state.</summary>
/// <param name="Agc">IF AGC on (the API's 50 Hz loop).</param>
/// <param name="GainReductionDb">IF gain reduction, 20–59 dB; with AGC on, where the AGC starts.</param>
/// <param name="LnaState">LNA state: 0 is the most gain; the highest valid state depends on the model and band.</param>
public sealed record SdrplayGain(bool Agc = true, int GainReductionDb = 40, int LnaState = 0)
{
    public static SdrplayGain Default { get; } = new();
}

/// <summary>Everything the device needs to start streaming.</summary>
public sealed record SdrplaySettings(int SampleRate, double CenterHz, SdrplayGain Gain, SdrplayAntenna Antenna);

/// <summary>Things the API reports while streaming.</summary>
public enum SdrplayEventKind
{
    OverloadDetected,
    OverloadCorrected,
    DeviceRemoved,
}

/// <summary>Receives one packet: I and Q as int16 (full scale ±32768); <paramref name="rfChanged"/> marks the first packet after a retune took effect.</summary>
public delegate void SdrplaySamplesHandler(ReadOnlySpan<short> i, ReadOnlySpan<short> q, bool rfChanged);

/// <summary>
/// The SDRplay API (<c>sdrplay_api.dll</c>, installed by SDRplay's API package with its
/// service): lists and opens RSPs. An interface so the source can be tested without either.
/// </summary>
public interface ISdrplayDriver
{
    /// <summary>RSPs not in use by another program. Throws <see cref="SdrplayException"/> when the API is missing or its service is not running.</summary>
    IReadOnlyList<SdrplayDeviceInfo> ListDevices();

    /// <summary>
    /// Opens an RSP by serial number. For an RSPduo, <paramref name="antenna"/> also picks
    /// the tuner (<see cref="SdrplayAntenna.B"/> is tuner 2), so it is needed here.
    /// </summary>
    ISdrplayDevice Open(string serial, SdrplayAntenna antenna);
}

/// <summary>One open RSP. Methods throw <see cref="SdrplayException"/> on failure.</summary>
public interface ISdrplayDevice : IDisposable
{
    SdrplayDeviceInfo Info { get; }

    /// <summary>Applies every setting and starts streaming. Handlers run on the API's threads and must not block.</summary>
    void Start(SdrplaySettings settings, SdrplaySamplesHandler onSamples, Action<SdrplayEventKind> onEvent);

    void SetFrequency(double hz);

    void SetGain(SdrplayGain gain);

    void Stop();
}

/// <summary>Model names and the rate plan, shared by the native driver and the UI.</summary>
public static class SdrplayModels
{
    public const int Rsp1 = 1;
    public const int Rsp2 = 2;
    public const int RspDuo = 3;
    public const int RspDx = 4;
    public const int Rsp1A = 255;
    public const int Rsp1B = 6;
    public const int RspDxR2 = 7;

    public static string Name(int hardwareId) => hardwareId switch
    {
        Rsp1 => "RSP1",
        Rsp2 => "RSP2",
        RspDuo => "RSPduo",
        RspDx => "RSPdx",
        Rsp1A => "RSP1A",
        Rsp1B => "RSP1B",
        RspDxR2 => "RSPdx-R2",
        _ => $"RSP (hardware {hardwareId})",
    };

    /// <summary>Output rates offered, samples per second: 2 MS/s, then decimated by 2, 4 and 8.</summary>
    public static IReadOnlyList<int> SampleRates { get; } = [2_000_000, 1_000_000, 500_000, 250_000];

    public const int DefaultSampleRate = 1_000_000;

    /// <summary>The ADC runs at 2 MHz with zero IF; lower rates are the API's decimation.</summary>
    public const double AdcRateHz = 2_000_000;

    /// <summary>ADC rate, decimation factor and IF filter (the API's Bw_MHzT value, kHz) for an output rate.</summary>
    public static (double FsHz, int Decimation, int BandwidthKhz) RatePlan(int sampleRate) => sampleRate switch
    {
        2_000_000 => (AdcRateHz, 1, 1536),
        1_000_000 => (AdcRateHz, 2, 600),
        500_000 => (AdcRateHz, 4, 300),
        250_000 => (AdcRateHz, 8, 200),
        _ => throw new ArgumentOutOfRangeException(nameof(sampleRate), $"{sampleRate} S/s is not an offered RSP rate (2000, 1000, 500 or 250 kHz)."),
    };

    /// <summary>RSP tuning range, 1 kHz – 2 GHz.</summary>
    public static bool IsTunable(double hz) => hz is >= 1e3 and <= 2e9;
}
