namespace FlexDecoder.Signal.Hackrf;

/// <summary>A failure reported by libhackrf, or the library missing.</summary>
public sealed class HackrfException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The HackRF models FlexDecoder tells apart. Jawbreaker and rad1o boards have the HackRF One's radio,
/// so they count as <see cref="One"/>.
/// </summary>
public enum HackrfModel
{
    /// <summary>HackRF One (MAX2837 transceiver, CPLD): 1 MHz – 6 GHz, DC spike at the centre.</summary>
    One,

    /// <summary>HackRF Pro (board ID 5, "Praline"; MAX2831 transceiver, FPGA): 100 kHz – 6 GHz, tunes to 7.1 GHz, no DC spike.</summary>
    Pro,
}

/// <summary>Board names and what each model can do.</summary>
public static class HackrfModels
{
    public const string OneName = "HackRF One";
    public const string ProName = "HackRF Pro";

    /// <summary>The model a board name (as libhackrf or <see cref="IHackrfDevice.Board"/> gives it) belongs to; null when it does not say.</summary>
    public static HackrfModel? FromBoard(string? board) =>
        string.IsNullOrWhiteSpace(board) || board.Trim().Equals("HackRF", StringComparison.OrdinalIgnoreCase) ? null
        : board.Contains("Pro", StringComparison.OrdinalIgnoreCase) || board.Contains("Praline", StringComparison.OrdinalIgnoreCase) ? HackrfModel.Pro
        : HackrfModel.One;

    /// <summary>Lowest centre frequency, Hz: the HackRF One is specified from 1 MHz, the Pro from 100 kHz.</summary>
    public static double MinFrequencyHz(HackrfModel model) => model == HackrfModel.Pro ? 100e3 : 1e6;

    /// <summary>
    /// Highest centre frequency, Hz: the HackRF One is specified to 6 GHz; the Pro is specified to 6 GHz and,
    /// as Great Scott Gadgets document, tunes to 7.1 GHz.
    /// </summary>
    public static double MaxFrequencyHz(HackrfModel model) => model == HackrfModel.Pro ? 7.1e9 : 6e9;

    /// <summary>The range as people read it, e.g. "100 kHz – 7.1 GHz".</summary>
    public static string RangeText(HackrfModel model) => model == HackrfModel.Pro ? "100 kHz – 7.1 GHz" : "1 MHz – 6 GHz";

    public static string Name(HackrfModel model) => model == HackrfModel.Pro ? ProName : OneName;
}

/// <summary>A HackRF plugged in: its serial number (32 hex digits) and board ("HackRF One", "HackRF Pro", or "HackRF" when unknown).</summary>
public sealed record HackrfDeviceInfo(string Serial, string Board)
{
    /// <summary>The serial's last 8 digits, enough to tell receivers apart.</summary>
    public string ShortSerial => Serial.Length > 8 ? Serial[^8..] : Serial;

    /// <summary>The model, when the board name says.</summary>
    public HackrfModel? Model => HackrfModels.FromBoard(Board);
}

/// <summary>
/// libhackrf (<c>hackrf.dll</c>): lists and opens receivers. An interface so the source can be
/// tested without the hardware or the library.
/// </summary>
public interface IHackrfDriver
{
    /// <summary>The HackRFs plugged in, each with its board name. Throws <see cref="HackrfException"/> when the library cannot be loaded.</summary>
    IReadOnlyList<HackrfDeviceInfo> ListDevices();

    /// <summary>Opens a HackRF by serial number.</summary>
    IHackrfDevice Open(string serial);
}

/// <summary>One open HackRF. Methods throw <see cref="HackrfException"/> on failure.</summary>
public interface IHackrfDevice : IDisposable
{
    string Serial { get; }

    /// <summary>Board name ("HackRF One", "HackRF Pro"), or empty when it does not say.</summary>
    string Board { get; }

    /// <summary>Firmware version string, or empty when it does not say.</summary>
    string Firmware { get; }

    /// <summary>Whether libhackrf is still streaming (false after an unplug).</summary>
    bool IsStreaming { get; }

    void SetSampleRate(int sampleRate);

    /// <summary>
    /// Sets the baseband filter to the nearest width the MAX2837 has at or below <paramref name="hz"/>; returns that width.
    /// A HackRF Pro sets its filter itself, so this is not called for one.
    /// </summary>
    int SetBasebandFilter(int hz);

    void SetFrequency(double hz);

    /// <summary>IF (LNA) gain, 0–40 dB in 8 dB steps (a HackRF Pro has three steps: 0, 16 and 32).</summary>
    void SetLnaGain(int db);

    /// <summary>Baseband (VGA) gain, 0–62 dB in 2 dB steps.</summary>
    void SetVgaGain(int db);

    /// <summary>The RF amplifier (about +11 dB).</summary>
    void SetAmp(bool on);

    /// <summary>Starts receiving; <paramref name="handler"/> runs on libhackrf's thread and must not block.</summary>
    void Start(IqSamplesHandler handler);

    void Stop();
}
