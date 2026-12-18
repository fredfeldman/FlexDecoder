using System.Runtime.InteropServices;

namespace FlexDecoder.Signal.Soapy;

/// <summary>
/// <see cref="ISoapyDriver"/> over SoapySDR's C API (<c>SoapySDR.dll</c>, SoapySDR/Device.h),
/// version 0.7 or 0.8. SoapySDR and its driver modules (rtlsdr, hackrf, lime, airspy …) do not
/// ship with FlexDecoder: install them, for example with PothosSDR or radioconda. The DLL is found
/// on the normal search path, then under SOAPY_SDR_ROOT, then in Program Files\PothosSDR\bin.
/// </summary>
public sealed unsafe partial class SoapyNativeDriver : ISoapyDriver
{
    public const string MissingLibraryMessage =
        "SoapySDR was not found. Install it with the driver module for your radio (for example PothosSDR, or radioconda), " +
        "and make sure SoapySDR.dll is on the PATH or SOAPY_SDR_ROOT points at the install.";

    private const string Lib = "SoapySDR";
    private const int Rx = 1;

    static SoapyNativeDriver()
    {
        NativeLibraries.Register(Lib, "SoapySDR.dll", CandidateFolders);
    }

    public static SoapyNativeDriver Instance { get; } = new();

    /// <summary>SoapySDR's API version ("0.8.1"), once loaded.</summary>
    public static string? ApiVersion { get; private set; }

    private static IEnumerable<string> CandidateFolders()
    {
        if (Environment.GetEnvironmentVariable("SOAPY_SDR_ROOT") is { Length: > 0 } root)
        {
            yield return Path.Combine(root, "bin");
            yield return Path.Combine(root, "Library", "bin");
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PothosSDR", "bin");
    }

    public IReadOnlyList<SoapyDeviceInfo> Enumerate() => Call(() =>
    {
        nuint length = 0;
        var list = Native.SoapySDRDevice_enumerateStrArgs("", &length);
        if (list is null)
        {
            return [];
        }

        try
        {
            var devices = new List<SoapyDeviceInfo>();
            for (nuint i = 0; i < length; i++)
            {
                devices.Add(new SoapyDeviceInfo(ReadKwargs(list[i])));
            }

            return devices;
        }
        finally
        {
            Native.SoapySDRKwargsList_clear(list, length);
        }
    });

    public ISoapyDevice Open(string args) => Call(() =>
    {
        var version = LoadVersion();
        var device = Native.SoapySDRDevice_makeStrArgs(args);
        if (device == 0)
        {
            throw new SoapyException($"Opening \"{args}\" failed: {LastError()}.");
        }

        try
        {
            return (ISoapyDevice)new Device(device, oldSetupStream: version.StartsWith("0.7", StringComparison.Ordinal) || version.StartsWith("0.6", StringComparison.Ordinal));
        }
        catch
        {
            Native.SoapySDRDevice_unmake(device);
            throw;
        }
    });

    private static string LoadVersion()
    {
        if (ApiVersion is null)
        {
            var p = Native.SoapySDR_getAPIVersion();
            ApiVersion = p == 0 ? "" : Marshal.PtrToStringUTF8(p) ?? "";
        }

        return ApiVersion;
    }

    private static T Call<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new SoapyException(MissingLibraryMessage, ex);
        }
    }

    private static Dictionary<string, string> ReadKwargs(Kwargs kwargs)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        for (nuint i = 0; i < kwargs.Size; i++)
        {
            var key = Marshal.PtrToStringUTF8((nint)kwargs.Keys[i]) ?? "";
            if (key.Length > 0)
            {
                args[key] = Marshal.PtrToStringUTF8((nint)kwargs.Vals[i]) ?? "";
            }
        }

        return args;
    }

    private static string LastError()
    {
        var p = Native.SoapySDRDevice_lastError();
        var text = p == 0 ? null : Marshal.PtrToStringUTF8(p);
        return string.IsNullOrWhiteSpace(text) ? "no reason given" : text.Trim();
    }

    private static void Check(int result, string what)
    {
        if (result != 0)
        {
            throw new SoapyException($"{what} failed: {LastError()}.");
        }
    }

    /// <summary>Frees memory SoapySDR allocated; 0.7 has no SoapySDR_free, so the small range lists leak there.</summary>
    private static void Free(void* p)
    {
        if (p is null)
        {
            return;
        }

        try
        {
            Native.SoapySDR_free(p);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private sealed class Device : ISoapyDevice
    {
        private readonly Lock _lock = new();
        private readonly bool _oldSetupStream;
        private nint _device;
        private nint _stream;

        public Device(nint device, bool oldSetupStream)
        {
            _device = device;
            _oldSetupStream = oldSetupStream;
            DriverKey = Str(Native.SoapySDRDevice_getDriverKey(device));
            HardwareKey = Str(Native.SoapySDRDevice_getHardwareKey(device));
            SampleRateRanges = Ranges(&Native.SoapySDRDevice_getSampleRateRange);
            FrequencyRanges = Ranges(&Native.SoapySDRDevice_getFrequencyRange);
            Antennas = ReadAntennas(device);
            HasAutomaticGain = Native.SoapySDRDevice_hasGainMode(device, Rx, 0) != 0;
            GainRange = Native.SoapySDRDevice_getGainRange(device, Rx, 0);
        }

        public string DriverKey { get; }

        public string HardwareKey { get; }

        public IReadOnlyList<SoapyRange> SampleRateRanges { get; }

        public IReadOnlyList<SoapyRange> FrequencyRanges { get; }

        public IReadOnlyList<string> Antennas { get; }

        public bool HasAutomaticGain { get; }

        public SoapyRange GainRange { get; }

        private static string Str(nint p) => p == 0 ? "" : Marshal.PtrToStringUTF8(p) ?? "";

        private SoapyRange[] Ranges(delegate*<nint, int, nuint, nuint*, SoapyRange*> get)
        {
            nuint length = 0;
            var p = get(_device, Rx, 0, &length);
            try
            {
                return p is null ? [] : new ReadOnlySpan<SoapyRange>(p, (int)length).ToArray();
            }
            finally
            {
                Free(p);
            }
        }

        private static string[] ReadAntennas(nint device)
        {
            nuint length = 0;
            var p = Native.SoapySDRDevice_listAntennas(device, Rx, 0, &length);
            if (p is null)
            {
                return [];
            }

            var names = new string[(int)length];
            for (var i = 0; i < names.Length; i++)
            {
                names[i] = Marshal.PtrToStringUTF8((nint)p[i]) ?? "";
            }

            Native.SoapySDRStrings_clear(&p, length);
            return names;
        }

        public void WriteSetting(string key, string value) => Do(d => Native.SoapySDRDevice_writeSetting(d, key, value), $"Setting {key}={value}");

        public void SetSampleRate(double rate) => Do(d => Native.SoapySDRDevice_setSampleRate(d, Rx, 0, rate), $"Setting the sample rate to {rate / 1e3:0.###} kHz");

        public void SetFrequency(double hz) => Do(d => Native.SoapySDRDevice_setFrequency(d, Rx, 0, hz, null), $"Tuning to {hz / 1e3:0.###} kHz");

        public void SetAntenna(string name) => Do(d => Native.SoapySDRDevice_setAntenna(d, Rx, 0, name), $"Selecting antenna {name}");

        public void SetAutomaticGain(bool on) => Do(d => Native.SoapySDRDevice_setGainMode(d, Rx, 0, on ? (byte)1 : (byte)0), "Setting automatic gain");

        public void SetGain(double db) => Do(d => Native.SoapySDRDevice_setGain(d, Rx, 0, db), $"Setting the gain to {db:0.#} dB");

        public int StartStream()
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_device == 0, this);
                nuint channel = 0;
                nint stream;
                if (_oldSetupStream)
                {
                    nint s = 0;
                    Check(Native.SoapySDRDevice_setupStream07(_device, &s, Rx, "CF32", &channel, 1, null), "Setting up the stream");
                    stream = s;
                }
                else
                {
                    stream = Native.SoapySDRDevice_setupStream(_device, Rx, "CF32", &channel, 1, null);
                    if (stream == 0)
                    {
                        throw new SoapyException($"Setting up the stream failed: {LastError()}.");
                    }
                }

                var result = Native.SoapySDRDevice_activateStream(_device, stream, 0, 0, 0);
                if (result != 0)
                {
                    Native.SoapySDRDevice_closeStream(_device, stream);
                    throw new SoapyException($"Starting the stream failed: {SoapyErrors.Name(result)} ({LastError()}).");
                }

                _stream = stream;
                var mtu = (int)Native.SoapySDRDevice_getStreamMTU(_device, stream);
                return mtu > 0 ? mtu : 16384;
            }
        }

        /// <summary>Called only from the source's read thread; never under the control lock, so retuning does not wait for a read.</summary>
        public int Read(Span<float> iq, int timeoutUs)
        {
            var device = _device;
            var stream = _stream;
            if (device == 0 || stream == 0)
            {
                return SoapyErrors.StreamError;
            }

            fixed (float* p = iq)
            {
                var buffs = stackalloc void*[1];
                buffs[0] = p;
                int flags = 0;
                long timeNs = 0;
                return Native.SoapySDRDevice_readStream(device, stream, buffs, (nuint)(iq.Length / 2), &flags, &timeNs, timeoutUs);
            }
        }

        public void StopStream()
        {
            lock (_lock)
            {
                if (_device != 0 && _stream != 0)
                {
                    var stream = _stream;
                    _stream = 0;
                    Native.SoapySDRDevice_deactivateStream(_device, stream, 0, 0);
                    Native.SoapySDRDevice_closeStream(_device, stream);
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_device == 0)
                {
                    return;
                }

                StopStream();
                Native.SoapySDRDevice_unmake(_device);
                _device = 0;
            }
        }

        private void Do(Func<nint, int> call, string what)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_device == 0, this);
                Check(call(_device), what);
            }
        }
    }

    /// <summary>SoapySDRKwargs.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Kwargs
    {
        public nuint Size;
        public byte** Keys;
        public byte** Vals;
    }

    private static partial class Native
    {
        [LibraryImport(Lib)]
        public static partial nint SoapySDR_getAPIVersion();

        [LibraryImport(Lib)]
        public static partial void SoapySDR_free(void* ptr);

        [LibraryImport(Lib)]
        public static partial nint SoapySDRDevice_lastError();

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial Kwargs* SoapySDRDevice_enumerateStrArgs(string args, nuint* length);

        [LibraryImport(Lib)]
        public static partial void SoapySDRKwargsList_clear(Kwargs* args, nuint length);

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint SoapySDRDevice_makeStrArgs(string args);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_unmake(nint device);

        [LibraryImport(Lib)]
        public static partial nint SoapySDRDevice_getDriverKey(nint device);

        [LibraryImport(Lib)]
        public static partial nint SoapySDRDevice_getHardwareKey(nint device);

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int SoapySDRDevice_writeSetting(nint device, string key, string value);

        [LibraryImport(Lib)]
        public static partial SoapyRange* SoapySDRDevice_getSampleRateRange(nint device, int direction, nuint channel, nuint* length);

        [LibraryImport(Lib)]
        public static partial SoapyRange* SoapySDRDevice_getFrequencyRange(nint device, int direction, nuint channel, nuint* length);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_setSampleRate(nint device, int direction, nuint channel, double rate);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_setFrequency(nint device, int direction, nuint channel, double frequency, Kwargs* args);

        [LibraryImport(Lib)]
        public static partial byte** SoapySDRDevice_listAntennas(nint device, int direction, nuint channel, nuint* length);

        [LibraryImport(Lib)]
        public static partial void SoapySDRStrings_clear(byte*** elems, nuint length);

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int SoapySDRDevice_setAntenna(nint device, int direction, nuint channel, string name);

        [LibraryImport(Lib)]
        public static partial byte SoapySDRDevice_hasGainMode(nint device, int direction, nuint channel);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_setGainMode(nint device, int direction, nuint channel, byte automatic);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_setGain(nint device, int direction, nuint channel, double value);

        [LibraryImport(Lib)]
        public static partial SoapyRange SoapySDRDevice_getGainRange(nint device, int direction, nuint channel);

        /// <summary>0.8: returns the stream.</summary>
        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint SoapySDRDevice_setupStream(nint device, int direction, string format, nuint* channels, nuint numChans, Kwargs* args);

        /// <summary>0.7: returns a status and the stream through an out pointer.</summary>
        [LibraryImport(Lib, EntryPoint = "SoapySDRDevice_setupStream", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int SoapySDRDevice_setupStream07(nint device, nint* stream, int direction, string format, nuint* channels, nuint numChans, Kwargs* args);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_closeStream(nint device, nint stream);

        [LibraryImport(Lib)]
        public static partial nuint SoapySDRDevice_getStreamMTU(nint device, nint stream);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_activateStream(nint device, nint stream, int flags, long timeNs, nuint numElems);

        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_deactivateStream(nint device, nint stream, int flags, long timeNs);

        /// <summary>timeoutUs is a C long: 32 bits on Windows.</summary>
        [LibraryImport(Lib)]
        public static partial int SoapySDRDevice_readStream(nint device, nint stream, void** buffs, nuint numElems, int* flags, long* timeNs, int timeoutUs);
    }
}
