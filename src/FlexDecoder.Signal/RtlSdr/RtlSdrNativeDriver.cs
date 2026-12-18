using System.Runtime.InteropServices;

namespace FlexDecoder.Signal.RtlSdr;

/// <summary>
/// <see cref="IRtlSdrDriver"/> over librtlsdr, <c>rtlsdr.dll</c> (GPL; osmocom's, or the
/// RTL-SDR Blog's fork, which adds the V4's HF and the bias-T), with <c>libusb-1.0.dll</c> beside
/// it. Neither ships with FlexDecoder: the DLL is found on the normal search path, then in
/// PothosSDR's or radioconda's folders. On Windows the dongle needs the WinUSB driver (Zadig).
/// </summary>
public sealed unsafe partial class RtlSdrNativeDriver : IRtlSdrDriver
{
    public const string MissingLibraryMessage =
        "The RTL-SDR library was not found. Put rtlsdr.dll and libusb-1.0.dll (from the RTL-SDR Blog or osmocom releases, " +
        "or the SDR# folder) next to FlexDecoder.exe or on the PATH, or install PothosSDR or radioconda.";

    private const string Lib = "rtlsdr";

    static RtlSdrNativeDriver()
    {
        NativeLibraries.Register(Lib, "rtlsdr.dll", NativeLibraries.SdrBundleFolders);
    }

    public static RtlSdrNativeDriver Instance { get; } = new();

    public IReadOnlyList<RtlSdrDeviceInfo> ListDevices() => Call(() =>
    {
        var count = (int)Native.rtlsdr_get_device_count();
        var devices = new List<RtlSdrDeviceInfo>();
        var manufacturer = stackalloc byte[256];
        var product = stackalloc byte[256];
        var serial = stackalloc byte[256];
        for (var i = 0; i < count; i++)
        {
            manufacturer[0] = product[0] = serial[0] = 0;
            var name = Native.rtlsdr_get_device_usb_strings((uint)i, manufacturer, product, serial) == 0
                ? $"{Text(manufacturer)} {Text(product)}".Trim()
                : "";
            if (name.Length == 0)
            {
                name = Marshal.PtrToStringAnsi((nint)Native.rtlsdr_get_device_name((uint)i)) ?? "RTL-SDR";
            }

            devices.Add(new RtlSdrDeviceInfo(i, Text(serial), name));
        }

        return (IReadOnlyList<RtlSdrDeviceInfo>)devices;
    });

    public IRtlSdrDevice Open(int index, string? serial) => Call(() =>
    {
        var at = index;
        if (!string.IsNullOrWhiteSpace(serial))
        {
            var bySerial = Native.rtlsdr_get_index_by_serial(serial);
            if (bySerial >= 0)
            {
                at = bySerial;
            }
        }

        var result = Native.rtlsdr_open(out var handle, (uint)Math.Max(at, 0));
        if (result < 0 || handle == 0)
        {
            throw new RtlSdrException(
                $"Opening RTL-SDR #{at} failed (librtlsdr error {result}): not plugged in, another program has it open, " +
                "or it lacks the WinUSB driver (install it with Zadig).");
        }

        return (IRtlSdrDevice)new Device(handle);
    });

    /// <summary>Turns a missing library into an <see cref="RtlSdrException"/> with directions.</summary>
    private static T Call<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new RtlSdrException(MissingLibraryMessage, ex);
        }
    }

    private static void Check(int result, string what)
    {
        if (result < 0)
        {
            throw new RtlSdrException($"{what} failed (librtlsdr error {result}).");
        }
    }

    private static string Text(byte* chars) => Marshal.PtrToStringAnsi((nint)chars)?.Trim() ?? "";

    private sealed class Device : IRtlSdrDevice
    {
        private readonly Lock _lock = new();
        private nint _handle;
        private GCHandle _self;
        private IqSamplesHandler? _handler;
        private Thread? _reader;
        private volatile bool _stopping;
        private volatile string? _stopReason;
        private float[] _floats = [];
        private int _bufferLength = 16 * 1024;

        public Device(nint handle)
        {
            _handle = handle;
            Tuner = Native.rtlsdr_get_tuner_type(handle) switch
            {
                1 => "E4000",
                2 => "FC0012",
                3 => "FC0013",
                4 => "FC2580",
                5 => "R820T",
                6 => "R828D",
                _ => "unknown",
            };
            TunerGainsDb = ReadGains(handle);
        }

        public string Tuner { get; }

        public IReadOnlyList<double> TunerGainsDb { get; }

        public string? StopReason => _stopReason;

        public void SetSampleRate(int sampleRate)
        {
            Do(h => Native.rtlsdr_set_sample_rate(h, (uint)sampleRate), $"Setting the sample rate to {sampleRate / 1e3:0.###} kHz");

            // About 16 ms per USB transfer, in the multiples of 512 bytes librtlsdr wants.
            _bufferLength = Math.Clamp((int)(sampleRate * 2 * 0.016) / 512 * 512, 8 * 512, 512 * 512);
        }

        public void SetFrequency(double hz) => Do(h => Native.rtlsdr_set_center_freq(h, (uint)Math.Round(hz)), $"Tuning to {hz / 1e3:0.###} kHz");

        public void SetFrequencyCorrection(int ppm) => Do(h =>
        {
            var r = Native.rtlsdr_set_freq_correction(h, ppm);
            return r == -2 ? 0 : r; // -2: already that correction
        }, $"Setting the correction to {ppm} ppm");

        public void SetDirectSampling(int mode) => Do(h => Native.rtlsdr_set_direct_sampling(h, mode), mode == 0 ? "Turning direct sampling off" : "Turning direct sampling on");

        public void SetTunerAgc(bool on) => Do(h => Native.rtlsdr_set_tuner_gain_mode(h, on ? 0 : 1), "Setting the tuner's gain mode");

        public void SetTunerGain(double db) => Do(h => Native.rtlsdr_set_tuner_gain(h, (int)Math.Round(db * 10)), $"Setting the gain to {db:0.#} dB");

        public void SetRtlAgc(bool on) => Do(h => Native.rtlsdr_set_agc_mode(h, on ? 1 : 0), "Setting the RTL2832 AGC");

        public void SetBiasTee(bool on)
        {
            try
            {
                Do(h => Native.rtlsdr_set_bias_tee(h, on ? 1 : 0), on ? "Turning the bias-T on" : "Turning the bias-T off");
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new RtlSdrException("This rtlsdr.dll has no bias-T control: use the RTL-SDR Blog's build of librtlsdr.", ex);
            }
        }

        public void Start(IqSamplesHandler handler)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                Check(Native.rtlsdr_reset_buffer(_handle), "Resetting the buffer");
                _handler = handler;
                _stopping = false;
                _stopReason = null;
                if (!_self.IsAllocated)
                {
                    _self = GCHandle.Alloc(this);
                }

                var handle = _handle;
                var context = GCHandle.ToIntPtr(_self);
                var length = (uint)_bufferLength;
                _reader = new Thread(() => ReadLoop(handle, context, length)) { IsBackground = true, Name = "RTL-SDR" };
                _reader.Start();
            }
        }

        /// <summary>rtlsdr_read_async blocks, calling back with each transfer, until cancelled or the dongle goes.</summary>
        private void ReadLoop(nint handle, nint context, uint length)
        {
            try
            {
                var result = Native.rtlsdr_read_async(handle, &OnData, context, 15, length);
                if (!_stopping)
                {
                    _stopReason = result < 0
                        ? $"The RTL-SDR stopped streaming (librtlsdr error {result}): unplugged?"
                        : "The RTL-SDR stopped streaming (unplugged?).";
                }
            }
            catch (Exception ex)
            {
                // Anything thrown on this thread would end the app.
                _stopReason = $"Reading from the RTL-SDR failed: {ex.Message}";
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        private static void OnData(byte* buffer, uint length, nint context)
        {
            try
            {
                if (GCHandle.FromIntPtr(context).Target is Device { _handler: { } handler } device && length > 1)
                {
                    // Interleaved unsigned 8-bit I, Q, centred on 127.5.
                    var bytes = new ReadOnlySpan<byte>(buffer, (int)length & ~1);
                    if (device._floats.Length < bytes.Length)
                    {
                        device._floats = new float[bytes.Length];
                    }

                    var floats = device._floats.AsSpan(0, bytes.Length);
                    for (var i = 0; i < bytes.Length; i++)
                    {
                        floats[i] = (bytes[i] - 127.5f) * (1f / 127.5f);
                    }

                    handler(floats, 0);
                }
            }
            catch
            {
                // Nothing may unwind into the native library.
            }
        }

        public void Stop()
        {
            Thread? reader;
            nint handle;
            lock (_lock)
            {
                _stopping = true;
                reader = _reader;
                _reader = null;
                handle = _handle;
            }

            if (reader is null || handle == 0)
            {
                return;
            }

            // Cancelling before the reader has entered read_async does nothing, so keep asking until it returns.
            var deadline = Environment.TickCount64 + 3000;
            while (reader.IsAlive && Environment.TickCount64 < deadline)
            {
                Native.rtlsdr_cancel_async(handle);
                reader.Join(100);
            }

            _handler = null;
        }

        public void Dispose()
        {
            Stop();
            lock (_lock)
            {
                if (_handle == 0)
                {
                    return;
                }

                Native.rtlsdr_close(_handle);
                _handle = 0;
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

        private static double[] ReadGains(nint handle)
        {
            var count = Native.rtlsdr_get_tuner_gains(handle, null);
            if (count <= 0 || count > 256)
            {
                return [];
            }

            var tenths = new int[count];
            fixed (int* p = tenths)
            {
                count = Native.rtlsdr_get_tuner_gains(handle, p);
            }

            return count <= 0 ? [] : [.. tenths.Take(count).Select(g => g / 10.0)];
        }
    }

    private static partial class Native
    {
        [LibraryImport(Lib)]
        public static partial uint rtlsdr_get_device_count();

        [LibraryImport(Lib)]
        public static partial byte* rtlsdr_get_device_name(uint index);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_get_device_usb_strings(uint index, byte* manufacturer, byte* product, byte* serial);

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int rtlsdr_get_index_by_serial(string serial);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_open(out nint device, uint index);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_close(nint device);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_get_tuner_type(nint device);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_get_tuner_gains(nint device, int* gains);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_tuner_gain_mode(nint device, int manual);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_tuner_gain(nint device, int gainTenthsDb);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_agc_mode(nint device, int on);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_sample_rate(nint device, uint rate);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_center_freq(nint device, uint frequency);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_freq_correction(nint device, int ppm);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_direct_sampling(nint device, int on);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_set_bias_tee(nint device, int on);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_reset_buffer(nint device);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_read_async(nint device, delegate* unmanaged[Cdecl]<byte*, uint, nint, void> callback, nint context, uint bufferCount, uint bufferLength);

        [LibraryImport(Lib)]
        public static partial int rtlsdr_cancel_async(nint device);
    }
}
