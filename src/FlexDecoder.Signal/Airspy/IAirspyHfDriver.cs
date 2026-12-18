namespace FlexDecoder.Signal.Airspy;

/// <summary>A failure reported by the Airspy HF+ library, or the library missing.</summary>
public sealed class AirspyHfException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Receives one transfer of samples: interleaved I, Q floats (±1.0 full scale) and the samples the library dropped before it.</summary>
public delegate void AirspyHfSamplesHandler(ReadOnlySpan<float> interleavedIq, long droppedSamples);

/// <summary>
/// The Airspy HF+ library (<c>airspyhf.dll</c>): lists and opens receivers. An interface so the
/// source can be tested without the hardware or the library.
/// </summary>
public interface IAirspyHfDriver
{
    /// <summary>Serial numbers of the receivers plugged in. Throws <see cref="AirspyHfException"/> when the library cannot be loaded.</summary>
    IReadOnlyList<ulong> ListDevices();

    /// <summary>Opens a receiver by serial number.</summary>
    IAirspyHfDevice Open(ulong serial);
}

/// <summary>One open Airspy HF+ receiver. Methods throw <see cref="AirspyHfException"/> on failure.</summary>
public interface IAirspyHfDevice : IDisposable
{
    ulong Serial { get; }

    /// <summary>Firmware version string, or empty when the receiver does not say.</summary>
    string Firmware { get; }

    /// <summary>Sample rates this receiver and firmware offer, samples per second.</summary>
    IReadOnlyList<int> SampleRates { get; }

    /// <summary>Whether the library is still streaming (false after an unplug).</summary>
    bool IsStreaming { get; }

    void SetSampleRate(int sampleRate);

    void SetFrequency(double hz);

    /// <summary>HF AGC on or off; when on, <paramref name="highThreshold"/> picks the higher AGC threshold.</summary>
    void SetAgc(bool on, bool highThreshold);

    /// <summary>Attenuator in 6 dB steps, 0–8 (0–48 dB). Takes effect only with AGC off.</summary>
    void SetAttenuatorSteps(int steps);

    void SetLna(bool on);

    /// <summary>Starts streaming; <paramref name="handler"/> runs on the library's thread and must not block.</summary>
    void Start(AirspyHfSamplesHandler handler);

    void Stop();
}
