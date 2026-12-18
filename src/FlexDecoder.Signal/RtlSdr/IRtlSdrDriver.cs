namespace FlexDecoder.Signal.RtlSdr;

/// <summary>A failure reported by librtlsdr, or the library missing.</summary>
public sealed class RtlSdrException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>An RTL-SDR dongle plugged in: its place in librtlsdr's list, serial number (often "00000001" on every dongle) and name.</summary>
public sealed record RtlSdrDeviceInfo(int Index, string Serial, string Name);

/// <summary>
/// librtlsdr (<c>rtlsdr.dll</c>): lists and opens dongles. An interface so the source can be
/// tested without the hardware or the library.
/// </summary>
public interface IRtlSdrDriver
{
    /// <summary>The dongles plugged in. Throws <see cref="RtlSdrException"/> when the library cannot be loaded.</summary>
    IReadOnlyList<RtlSdrDeviceInfo> ListDevices();

    /// <summary>Opens the dongle with <paramref name="serial"/> when one has it, else the one at <paramref name="index"/>.</summary>
    IRtlSdrDevice Open(int index, string? serial);
}

/// <summary>One open RTL-SDR. Methods throw <see cref="RtlSdrException"/> on failure.</summary>
public interface IRtlSdrDevice : IDisposable
{
    /// <summary>The tuner chip ("R820T", "R828D", "E4000" …), or "unknown".</summary>
    string Tuner { get; }

    /// <summary>The tuner's gain steps, dB.</summary>
    IReadOnlyList<double> TunerGainsDb { get; }

    /// <summary>Why reading stopped by itself (unplugged …), or null while it reads.</summary>
    string? StopReason { get; }

    void SetSampleRate(int sampleRate);

    void SetFrequency(double hz);

    /// <summary>Frequency correction of the dongle's crystal, parts per million.</summary>
    void SetFrequencyCorrection(int ppm);

    /// <summary>0 off (through the tuner), 1 the I branch, 2 the Q branch (HF on an RTL-SDR Blog V3).</summary>
    void SetDirectSampling(int mode);

    /// <summary>The tuner's own gain control (true) or a fixed gain (false).</summary>
    void SetTunerAgc(bool on);

    /// <summary>A fixed tuner gain, dB: one of <see cref="TunerGainsDb"/>.</summary>
    void SetTunerGain(double db);

    /// <summary>The RTL2832's digital AGC (the only gain control in direct sampling).</summary>
    void SetRtlAgc(bool on);

    /// <summary>Power on the antenna input (RTL-SDR Blog V3 and V4); throws when the library has no bias-T call.</summary>
    void SetBiasTee(bool on);

    /// <summary>Starts reading; <paramref name="handler"/> runs on a reader thread and must not block.</summary>
    void Start(IqSamplesHandler handler);

    void Stop();
}
