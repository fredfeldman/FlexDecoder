namespace FlexDecoder.Signal.Soapy;

/// <summary>A failure reported by SoapySDR or its driver module, or SoapySDR missing.</summary>
public sealed class SoapyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A device as SoapySDR enumerates it.</summary>
/// <param name="Args">Its key=value arguments (driver, serial, label …), which open it again.</param>
public sealed record SoapyDeviceInfo(IReadOnlyDictionary<string, string> Args)
{
    public string Driver => Args.TryGetValue("driver", out var d) ? d : "?";

    public string Label => Args.TryGetValue("label", out var l) && !string.IsNullOrWhiteSpace(l) ? l
        : Args.TryGetValue("serial", out var s) ? $"{Driver} {s}" : Driver;

    /// <summary>The arguments as one string ("driver=rtlsdr,serial=00000001"), the form SoapySDRDevice_makeStrArgs takes.</summary>
    public string ArgsString => SoapyArgs.Format(Args);
}

/// <summary>A frequency or rate range; <see cref="Step"/> 0 means continuous.</summary>
public readonly record struct SoapyRange(double Minimum, double Maximum, double Step)
{
    public bool Contains(double value) =>
        value >= Minimum - 1e-6 && value <= Maximum + 1e-6
        && (Step <= 0 || Math.Abs(Math.IEEERemainder(value - Minimum, Step)) < 1e-6);

    public override string ToString() => Minimum == Maximum ? Fmt(Minimum) : $"{Fmt(Minimum)}–{Fmt(Maximum)}";

    private static string Fmt(double hz) => hz >= 1e6 ? $"{hz / 1e6:0.###} MHz" : $"{hz / 1e3:0.###} kHz";
}

/// <summary>Results of <see cref="ISoapyDevice.Read"/> below zero (SoapySDR's error codes).</summary>
public static class SoapyErrors
{
    public const int Timeout = -1;
    public const int StreamError = -2;
    public const int Corruption = -3;
    public const int Overflow = -4;
    public const int NotSupported = -5;
    public const int TimeError = -6;
    public const int Underflow = -7;

    public static string Name(int code) => code switch
    {
        Timeout => "timeout",
        StreamError => "stream error",
        Corruption => "corruption",
        Overflow => "overflow",
        NotSupported => "not supported",
        TimeError => "time error",
        Underflow => "underflow",
        _ => $"error {code}",
    };
}

/// <summary>
/// SoapySDR (<c>SoapySDR.dll</c> with its driver modules): enumerates and opens devices. An
/// interface so the source can be tested without SoapySDR or a radio.
/// </summary>
public interface ISoapyDriver
{
    /// <summary>Devices the installed modules find. Throws <see cref="SoapyException"/> when SoapySDR is missing.</summary>
    IReadOnlyList<SoapyDeviceInfo> Enumerate();

    /// <summary>Opens a device from its argument string.</summary>
    ISoapyDevice Open(string args);
}

/// <summary>One open device, receive channel 0. Methods throw <see cref="SoapyException"/> on failure.</summary>
public interface ISoapyDevice : IDisposable
{
    string DriverKey { get; }

    string HardwareKey { get; }

    IReadOnlyList<SoapyRange> SampleRateRanges { get; }

    IReadOnlyList<SoapyRange> FrequencyRanges { get; }

    IReadOnlyList<string> Antennas { get; }

    bool HasAutomaticGain { get; }

    SoapyRange GainRange { get; }

    void WriteSetting(string key, string value);

    void SetSampleRate(double rate);

    void SetFrequency(double hz);

    void SetAntenna(string name);

    void SetAutomaticGain(bool on);

    void SetGain(double db);

    /// <summary>Sets up and activates a CF32 receive stream; returns its MTU (samples per read).</summary>
    int StartStream();

    /// <summary>Reads up to <c>iq.Length / 2</c> samples into interleaved I, Q; returns how many, or a <see cref="SoapyErrors"/> code.</summary>
    int Read(Span<float> iq, int timeoutUs);

    void StopStream();
}

/// <summary>SoapySDR's "key=value,key=value" argument strings.</summary>
public static class SoapyArgs
{
    public static string Format(IReadOnlyDictionary<string, string> args) =>
        string.Join(",", args.Select(kv => $"{kv.Key}={kv.Value}"));

    /// <summary>Parses "key=value, key=value"; entries without "=" are left out.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Parse(string? text) =>
        [.. (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(kv => kv.Length == 2 && kv[0].Length > 0)
            .Select(kv => new KeyValuePair<string, string>(kv[0], kv[1]))];
}
