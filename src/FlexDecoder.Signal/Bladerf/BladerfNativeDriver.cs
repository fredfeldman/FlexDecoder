using System.Runtime.InteropServices;

namespace FlexDecoder.Signal.Bladerf;

/// <summary>
/// <see cref="IBladerfDriver"/> over Nuand's libbladeRF, <c>bladeRF.dll</c> (LGPL,
/// github.com/Nuand/bladeRF), which needs <c>libusb-1.0.dll</c> and <c>pthreadVC2.dll</c> beside it.
/// None ships with FlexDecoder: the DLL is found on the normal search path, then in Nuand's
/// installer folder, then in PothosSDR's or radioconda's. The board's FPGA image must be installed
/// too (Nuand's installer does it; or set it to autoload with bladeRF-cli).
/// </summary>
public sealed unsafe partial class BladerfNativeDriver : IBladerfDriver
{
    public const string MissingLibraryMessage =
        "The bladeRF library was not found. Install Nuand's bladeRF package (or PothosSDR or radioconda), or put bladeRF.dll, " +
        "libusb-1.0.dll and pthreadVC2.dll next to FlexDecoder.exe or on the PATH.";

    private const string Lib = "bladeRF";

    private const int Rx1 = 0;                 // BLADERF_CHANNEL_RX(0)
    private const int LayoutRxX1 = 0;          // BLADERF_RX_X1
    private const int FormatSc16Q11 = 0;       // BLADERF_FORMAT_SC16_Q11
    private const int GainModeDefault = 0;     // BLADERF_GAIN_DEFAULT: the board's AGC
    private const int GainModeManual = 1;      // BLADERF_GAIN_MGC
    private const int ExpansionXb200 = 2;      // BLADERF_XB_200
    private const int Xb200FilterAuto1Db = 4;  // BLADERF_XB200_AUTO_1DB
    private const int ErrTimeout = -6;         // BLADERF_ERR_TIMEOUT
    private const int ErrNoDevice = -7;        // BLADERF_ERR_NODEV
    private const int ErrUnsupported = -8;     // BLADERF_ERR_UNSUPPORTED

    private const int SamplesPerRead = 8192;   // a multiple of 1024, as the sync interface wants

    static BladerfNativeDriver()
    {
        NativeLibraries.Register(Lib, "bladeRF.dll", CandidateFolders);
    }

    public static BladerfNativeDriver Instance { get; } = new();

    private static IEnumerable<string> CandidateFolders()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "bladeRF", "x64");
        foreach (var folder in NativeLibraries.SdrBundleFolders())
        {
            yield return folder;
        }
    }

    public IReadOnlyList<BladerfDeviceInfo> ListDevices() => Call(() =>
    {
        DevInfo* list = null;
        var count = Native.bladerf_get_device_list(&list);
        if (count == ErrNoDevice || count == 0)
        {
            return (IReadOnlyList<BladerfDeviceInfo>)[];
        }

        Check(count, "Looking for bladeRFs");
        try
        {
            var devices = new List<BladerfDeviceInfo>();
            for (var i = 0; i < count; i++)
            {
                var serial = Text(list[i].Serial, 33);
                if (serial.Length > 0)
                {
                    var product = Text(list[i].Product, 33);
                    devices.Add(new BladerfDeviceInfo(serial, product.Length > 0 ? product : "bladeRF"));
                }
            }

            return devices;
        }
        finally
        {
            Native.bladerf_free_device_list(list);
        }
    });

    public IBladerfDevice Open(string serial) => Call(() =>
    {
        Check(Native.bladerf_open(out var handle, $"*:serial={serial}"), $"Opening bladeRF {serial}");
        try
        {
            return (IBladerfDevice)new Device(handle, serial);
        }
        catch
        {
            Native.bladerf_close(handle);
            throw;
        }
    });

    /// <summary>Turns a missing library into a <see cref="BladerfException"/> with directions.</summary>
    private static T Call<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new BladerfException(MissingLibraryMessage, ex);
        }
    }

    private static void Check(int result, string what)
    {
        if (result < 0)
        {
            throw new BladerfException($"{what} failed ({ErrorText(result)}){Hint(result)}.");
        }
    }

    private static string ErrorText(int result) => Marshal.PtrToStringAnsi((nint)Native.bladerf_strerror(result)) ?? $"bladeRF error {result}";

    private static string Hint(int result) => result switch
    {
        ErrNoDevice => ": not plugged in, or another program has it open",
        ErrUnsupported => ": the board's FPGA or firmware is too old for this",
        _ => "",
    };

    private static string Text(byte* chars, int length) =>
        Marshal.PtrToStringAnsi((nint)chars, new ReadOnlySpan<byte>(chars, length).IndexOf((byte)0) is var n and >= 0 ? n : length).Trim();

    private sealed class Device : IBladerfDevice
    {
        private readonly Lock _lock = new();
        private nint _handle;
        private Thread? _reader;
        private volatile bool _stopReading;
        private volatile string? _stopReason;

        public Device(nint handle, string serial)
        {
            _handle = handle;
            Serial = serial;
            var name = Marshal.PtrToStringAnsi((nint)Native.bladerf_get_board_name(handle)) ?? "";
            IsBladerf1 = name == "bladerf1";
            Board = name switch
            {
                "bladerf1" => "bladeRF x40/x115",
                "bladerf2" => "bladeRF 2.0 micro",
                _ => "bladeRF",
            };
            Version version;
            Firmware = Native.bladerf_fw_version(handle, &version) == 0 ? $"{version.Major}.{version.Minor}.{version.Patch}" : "";
            FrequencyRange = ReadRange(handle, &Native.bladerf_get_frequency_range);
            GainRange = ReadRange(handle, &Native.bladerf_get_gain_range);
        }

        public string Serial { get; }

        public string Board { get; }

        public string Firmware { get; }

        public bool IsBladerf1 { get; }

        public BladerfRange FrequencyRange { get; }

        public BladerfRange GainRange { get; }

        public string? StopReason => _stopReason;

        public void AttachXb200()
        {
            Do(h => Native.bladerf_expansion_attach(h, ExpansionXb200), "Attaching the XB-200");
            Do(h => Native.bladerf_xb200_set_filterbank(h, Rx1, Xb200FilterAuto1Db), "Setting the XB-200 filters");
        }

        public int SetSampleRate(int sampleRate)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                uint actual = 0;
                Check(Native.bladerf_set_sample_rate(_handle, Rx1, (uint)sampleRate, &actual), $"Setting the sample rate to {sampleRate / 1e3:0.###} kHz");
                return (int)actual;
            }
        }

        public int SetBandwidth(int hz)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                uint actual = 0;
                Check(Native.bladerf_set_bandwidth(_handle, Rx1, (uint)Math.Max(hz, 0), &actual), "Setting the filter");
                return (int)actual;
            }
        }

        public void SetFrequency(double hz) => Do(h => Native.bladerf_set_frequency(h, Rx1, (ulong)Math.Round(hz)), $"Tuning to {hz / 1e3:0.###} kHz");

        public void SetAutomaticGain(bool on) =>
            Do(h => Native.bladerf_set_gain_mode(h, Rx1, on ? GainModeDefault : GainModeManual), on ? "Turning AGC on" : "Turning AGC off");

        public void SetGain(int db) => Do(h => Native.bladerf_set_gain(h, Rx1, db), $"Setting the gain to {db} dB");

        public void Start(IqSamplesHandler handler)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                Check(Native.bladerf_sync_config(_handle, LayoutRxX1, FormatSc16Q11, 16, SamplesPerRead, 8, 3500), "Setting up the stream");
                Check(Native.bladerf_enable_module(_handle, Rx1, 1), "Turning the receiver on");
                _stopReading = false;
                _stopReason = null;
                var handle = _handle;
                _reader = new Thread(() => ReadLoop(handle, handler)) { IsBackground = true, Name = $"bladeRF {Serial}" };
                _reader.Start();
            }
        }

        /// <summary>
        /// Reads SC16 Q11 (12-bit, ±2048 full scale) until stopped. libbladeRF lets control calls
        /// (retune, gain) run from other threads while this blocks in a read.
        /// </summary>
        private void ReadLoop(nint handle, IqSamplesHandler handler)
        {
            var raw = new short[2 * SamplesPerRead];
            var iq = new float[2 * SamplesPerRead];
            try
            {
                while (!_stopReading)
                {
                    int status;
                    fixed (short* p = raw)
                    {
                        status = Native.bladerf_sync_rx(handle, p, SamplesPerRead, null, 1000);
                    }

                    if (status == ErrTimeout)
                    {
                        // The source's watchdog decides when silence means the board is gone.
                        continue;
                    }

                    if (status < 0)
                    {
                        if (!_stopReading)
                        {
                            _stopReason = $"Reading from the bladeRF failed ({ErrorText(status)}): unplugged?";
                        }

                        return;
                    }

                    for (var i = 0; i < raw.Length; i++)
                    {
                        iq[i] = raw[i] * (1f / 2048f);
                    }

                    handler(iq, 0);
                }
            }
            catch (Exception ex)
            {
                // Anything thrown on this thread would end the app.
                _stopReason = $"Reading from the bladeRF failed: {ex.Message}";
            }
        }

        public void Stop()
        {
            Thread? reader;
            lock (_lock)
            {
                _stopReading = true;
                reader = _reader;
                _reader = null;
            }

            // A read returns within its 1 s timeout.
            if (reader is not null && reader != Thread.CurrentThread)
            {
                reader.Join(TimeSpan.FromSeconds(3));
            }

            lock (_lock)
            {
                if (_handle != 0)
                {
                    Native.bladerf_enable_module(_handle, Rx1, 0);
                }
            }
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

                Native.bladerf_close(_handle);
                _handle = 0;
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

        private static BladerfRange ReadRange(nint handle, delegate*<nint, int, Range**, int> get)
        {
            Range* range = null;
            if (get(handle, Rx1, &range) < 0 || range == null)
            {
                return default;
            }

            var scale = range->Scale == 0 ? 1.0 : range->Scale;
            return new BladerfRange(range->Min * scale, range->Max * scale);
        }
    }

    /// <summary>struct bladerf_devinfo (112 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DevInfo
    {
        public int Backend;
        public fixed byte Serial[33];
        public byte UsbBus;
        public byte UsbAddr;
        public uint Instance;
        public fixed byte Manufacturer[33];
        public fixed byte Product[33];
    }

    /// <summary>struct bladerf_version.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Version
    {
        public ushort Major;
        public ushort Minor;
        public ushort Patch;
        public byte* Describe;
    }

    /// <summary>struct bladerf_range.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Range
    {
        public long Min;
        public long Max;
        public long Step;
        public float Scale;
    }

    private static partial class Native
    {
        [LibraryImport(Lib)]
        public static partial int bladerf_get_device_list(DevInfo** devices);

        [LibraryImport(Lib)]
        public static partial void bladerf_free_device_list(DevInfo* devices);

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int bladerf_open(out nint device, string? deviceIdentifier);

        [LibraryImport(Lib)]
        public static partial void bladerf_close(nint device);

        [LibraryImport(Lib)]
        public static partial byte* bladerf_get_board_name(nint device);

        [LibraryImport(Lib)]
        public static partial int bladerf_fw_version(nint device, Version* version);

        [LibraryImport(Lib)]
        public static partial int bladerf_get_frequency_range(nint device, int channel, Range** range);

        [LibraryImport(Lib)]
        public static partial int bladerf_get_gain_range(nint device, int channel, Range** range);

        [LibraryImport(Lib)]
        public static partial int bladerf_expansion_attach(nint device, int expansion);

        [LibraryImport(Lib)]
        public static partial int bladerf_xb200_set_filterbank(nint device, int channel, int filter);

        [LibraryImport(Lib)]
        public static partial int bladerf_set_sample_rate(nint device, int channel, uint rate, uint* actual);

        [LibraryImport(Lib)]
        public static partial int bladerf_set_bandwidth(nint device, int channel, uint bandwidth, uint* actual);

        [LibraryImport(Lib)]
        public static partial int bladerf_set_frequency(nint device, int channel, ulong frequency);

        [LibraryImport(Lib)]
        public static partial int bladerf_set_gain_mode(nint device, int channel, int mode);

        [LibraryImport(Lib)]
        public static partial int bladerf_set_gain(nint device, int channel, int gain);

        [LibraryImport(Lib)]
        public static partial int bladerf_sync_config(nint device, int layout, int format, uint numBuffers, uint bufferSize, uint numTransfers, uint streamTimeout);

        [LibraryImport(Lib)]
        public static partial int bladerf_enable_module(nint device, int channel, byte enable);

        [LibraryImport(Lib)]
        public static partial int bladerf_sync_rx(nint device, void* samples, uint numSamples, void* metadata, uint timeoutMs);

        [LibraryImport(Lib)]
        public static partial byte* bladerf_strerror(int error);
    }
}
