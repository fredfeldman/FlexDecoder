namespace FlexDecoder.Signal.Bladerf;

/// <summary>A failure reported by libbladeRF, or the library missing.</summary>
public sealed class BladerfException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A bladeRF plugged in: its serial number (32 hex digits) and product name.</summary>
public sealed record BladerfDeviceInfo(string Serial, string Product)
{
    /// <summary>The serial's last 8 digits, enough to tell boards apart.</summary>
    public string ShortSerial => Serial.Length > 8 ? Serial[^8..] : Serial;
}

/// <summary>A range libbladeRF reports (frequency, Hz; gain, dB).</summary>
public readonly record struct BladerfRange(double Minimum, double Maximum)
{
    public bool Contains(double value) => value >= Minimum && value <= Maximum;
}

/// <summary>
/// libbladeRF (<c>bladeRF.dll</c>): lists and opens boards. An interface so the source can be
/// tested without the hardware or the library.
/// </summary>
public interface IBladerfDriver
{
    /// <summary>The bladeRFs plugged in. Throws <see cref="BladerfException"/> when the library cannot be loaded.</summary>
    IReadOnlyList<BladerfDeviceInfo> ListDevices();

    /// <summary>Opens a bladeRF by serial number.</summary>
    IBladerfDevice Open(string serial);
}

/// <summary>One open bladeRF, receiving on RX1. Methods throw <see cref="BladerfException"/> on failure.</summary>
public interface IBladerfDevice : IDisposable
{
    string Serial { get; }

    /// <summary>"bladeRF 2.0 micro" or "bladeRF x40/x115".</summary>
    string Board { get; }

    /// <summary>Firmware version, or empty when it does not say.</summary>
    string Firmware { get; }

    /// <summary>Whether the board is a bladeRF 1 (x40/x115), the one the XB-200 fits.</summary>
    bool IsBladerf1 { get; }

    /// <summary>What RX1 tunes without a transverter, Hz.</summary>
    BladerfRange FrequencyRange { get; }

    /// <summary>RX1's overall gain range, dB.</summary>
    BladerfRange GainRange { get; }

    /// <summary>Why reading stopped by itself (unplugged …), or null while it reads.</summary>
    string? StopReason { get; }

    /// <summary>Attaches the XB-200 transverter (bladeRF 1 only): HF and VHF down to 60 kHz, its filters chosen by frequency.</summary>
    void AttachXb200();

    /// <summary>Sets the sample rate; returns the rate the board actually runs at.</summary>
    int SetSampleRate(int sampleRate);

    /// <summary>Sets the analogue filter; returns the width the board actually uses.</summary>
    int SetBandwidth(int hz);

    void SetFrequency(double hz);

    /// <summary>The board's automatic gain on (true) or manual gain (false).</summary>
    void SetAutomaticGain(bool on);

    /// <summary>Overall gain with automatic gain off, dB.</summary>
    void SetGain(int db);

    /// <summary>Starts receiving; <paramref name="handler"/> runs on a reader thread and must not block.</summary>
    void Start(IqSamplesHandler handler);

    void Stop();
}
