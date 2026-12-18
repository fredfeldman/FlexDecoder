using System.Runtime.InteropServices;
using System.Text;

namespace FlexDecoder.Signal.Airspy;

/// <summary>
/// <see cref="IAirspyHfDriver"/> over Airspy's own library, <c>airspyhf.dll</c> (BSD licence,
/// github.com/airspy/airspyhf), which needs <c>libusb-1.0.dll</c> beside it. Neither ships with
/// FlexDecoder: put both next to FlexDecoder.exe or on the PATH.
/// </summary>
public sealed partial class AirspyHfNativeDriver : IAirspyHfDriver
{
    public const string MissingLibraryMessage =
        "The Airspy HF+ library was not found. Put airspyhf.dll and libusb-1.0.dll (from github.com/airspy/airspyhf releases, " +
        "or the SDR# folder) next to FlexDecoder.exe or on the PATH.";

    public static AirspyHfNativeDriver Instance { get; } = new();

    public IReadOnlyList<ulong> ListDevices() => Call(() =>
    {
        int count;
        unsafe
        {
            count = Native.airspyhf_list_devices(null, 0);
        }

        if (count <= 0)
        {
            return [];
        }

        var serials = new ulong[count];
        unsafe
        {
            fixed (ulong* p = serials)
            {
                count = Native.airspyhf_list_devices(p, serials.Length);
            }
        }

        return count <= 0 ? [] : serials.Take(Math.Min(count, serials.Length)).ToArray();
    });

    public IAirspyHfDevice Open(ulong serial) => Call(() =>
    {
        Check(Native.airspyhf_open_sn(out var handle, serial), $"Opening Airspy HF+ {serial:X16}");
        return (IAirspyHfDevice)new Device(handle, serial);
    });

    /// <summary>Turns a missing library into an <see cref="AirspyHfException"/> with directions.</summary>
    private static T Call<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new AirspyHfException(MissingLibraryMessage, ex);
        }
    }

    private static void Check(int result, string what)
    {
        if (result < 0)
        {
            throw new AirspyHfException($"{what} failed (airspyhf error {result}).");
        }
    }

    private sealed unsafe class Device : IAirspyHfDevice
    {
        private readonly Lock _lock = new();
        private nint _handle;
        private GCHandle _self;
        private AirspyHfSamplesHandler? _handler;

        public Device(nint handle, ulong serial)
        {
            _handle = handle;
            Serial = serial;
            Firmware = ReadFirmware(handle);
            SampleRates = ReadSampleRates(handle);
        }

        public ulong Serial { get; }

        public string Firmware { get; }

        public IReadOnlyList<int> SampleRates { get; }

        public bool IsStreaming
        {
            get
            {
                lock (_lock)
                {
                    return _handle != 0 && Native.airspyhf_is_streaming(_handle) != 0;
                }
            }
        }

        public void SetSampleRate(int sampleRate) => Do(h => Native.airspyhf_set_samplerate(h, (uint)sampleRate), $"Setting the sample rate to {sampleRate}");

        public void SetFrequency(double hz) => Do(h => Native.airspyhf_set_freq(h, (uint)Math.Round(hz)), $"Tuning to {hz / 1e3:0.###} kHz");

        public void SetAgc(bool on, bool highThreshold)
        {
            Do(h => Native.airspyhf_set_hf_agc(h, on ? (byte)1 : (byte)0), "Setting AGC");
            if (on)
            {
                Do(h => Native.airspyhf_set_hf_agc_threshold(h, highThreshold ? (byte)1 : (byte)0), "Setting the AGC threshold");
            }
        }

        public void SetAttenuatorSteps(int steps) => Do(h => Native.airspyhf_set_hf_att(h, (byte)Math.Clamp(steps, 0, 8)), "Setting the attenuator");

        public void SetLna(bool on) => Do(h => Native.airspyhf_set_hf_lna(h, on ? (byte)1 : (byte)0), "Setting the LNA");

        public void Start(AirspyHfSamplesHandler handler)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                _handler = handler;
                if (!_self.IsAllocated)
                {
                    _self = GCHandle.Alloc(this);
                }

                Check(Native.airspyhf_start(_handle, &OnTransfer, GCHandle.ToIntPtr(_self)), "Starting the stream");
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_handle != 0)
                {
                    // Waits for the library's threads, so the callback has finished when this returns.
                    Native.airspyhf_stop(_handle);
                }

                _handler = null;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_handle == 0)
                {
                    return;
                }

                Native.airspyhf_stop(_handle);
                Native.airspyhf_close(_handle);
                _handle = 0;
                _handler = null;
                if (_self.IsAllocated)
                {
                    _self.Free();
                }
            }
        }

        private void Do(Func<nint, int> call, string what)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                Check(call(_handle), what);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        private static int OnTransfer(Transfer* transfer)
        {
            try
            {
                if (GCHandle.FromIntPtr(transfer->Ctx).Target is Device { _handler: { } handler } && transfer->SampleCount > 0)
                {
                    // airspyhf_complex_float_t is { float re, im }: already interleaved I, Q.
                    handler(new ReadOnlySpan<float>(transfer->Samples, transfer->SampleCount * 2), (long)transfer->DroppedSamples);
                }
            }
            catch
            {
                // Nothing may unwind into the native library.
            }

            return 0;
        }

        private static string ReadFirmware(nint handle)
        {
            var buffer = stackalloc byte[128];
            if (Native.airspyhf_version_string_read(handle, buffer, 127) < 0)
            {
                return "";
            }

            buffer[127] = 0;
            return Encoding.ASCII.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(buffer)).Trim();
        }

        private static int[] ReadSampleRates(nint handle)
        {
            uint count = 0;
            if (Native.airspyhf_get_samplerates(handle, &count, 0) < 0 || count == 0 || count > 64)
            {
                return [];
            }

            var rates = new uint[count];
            fixed (uint* p = rates)
            {
                if (Native.airspyhf_get_samplerates(handle, p, count) < 0)
                {
                    return [];
                }
            }

            return [.. rates.Select(r => (int)r).OrderDescending()];
        }
    }

    /// <summary>airspyhf_transfer_t.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Transfer
    {
        public nint Device;
        public nint Ctx;
        public float* Samples;
        public int SampleCount;
        public ulong DroppedSamples;
    }

    private static unsafe partial class Native
    {
        private const string Lib = "airspyhf";

        [LibraryImport(Lib)]
        public static partial int airspyhf_list_devices(ulong* serials, int count);

        [LibraryImport(Lib)]
        public static partial int airspyhf_open_sn(out nint device, ulong serial);

        [LibraryImport(Lib)]
        public static partial int airspyhf_close(nint device);

        [LibraryImport(Lib)]
        public static partial int airspyhf_start(nint device, delegate* unmanaged[Cdecl]<Transfer*, int> callback, nint ctx);

        [LibraryImport(Lib)]
        public static partial int airspyhf_stop(nint device);

        [LibraryImport(Lib)]
        public static partial int airspyhf_is_streaming(nint device);

        [LibraryImport(Lib)]
        public static partial int airspyhf_set_freq(nint device, uint freqHz);

        [LibraryImport(Lib)]
        public static partial int airspyhf_get_samplerates(nint device, uint* buffer, uint len);

        [LibraryImport(Lib)]
        public static partial int airspyhf_set_samplerate(nint device, uint sampleRate);

        [LibraryImport(Lib)]
        public static partial int airspyhf_set_hf_agc(nint device, byte flag);

        [LibraryImport(Lib)]
        public static partial int airspyhf_set_hf_agc_threshold(nint device, byte flag);

        [LibraryImport(Lib)]
        public static partial int airspyhf_set_hf_att(nint device, byte value);

        [LibraryImport(Lib)]
        public static partial int airspyhf_set_hf_lna(nint device, byte flag);

        [LibraryImport(Lib)]
        public static partial int airspyhf_version_string_read(nint device, byte* version, byte length);
    }
}
