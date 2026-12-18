using System.Runtime.InteropServices;
using System.Text;

namespace FlexDecoder.Signal.Hackrf;

/// <summary>
/// <see cref="IHackrfDriver"/> over Great Scott Gadgets' libhackrf, <c>hackrf.dll</c> (GPL,
/// github.com/greatscottgadgets/hackrf), which needs <c>libusb-1.0.dll</c> (and, in some builds,
/// <c>pthreadVC2.dll</c>) beside it. None ships with FlexDecoder: the DLL is found on the normal
/// search path, then in PothosSDR's or radioconda's folders. A HackRF Pro needs libhackrf and
/// firmware v2026.01.1 or later. It streams in its "legacy" mode: the same 8-bit I/Q and calls as a HackRF One.
/// </summary>
public sealed unsafe partial class HackrfNativeDriver : IHackrfDriver
{
    public const string MissingLibraryMessage =
        "The HackRF library was not found. Install it (PothosSDR or radioconda include it), or put hackrf.dll and " +
        "libusb-1.0.dll next to FlexDecoder.exe or on the PATH.";

    private const string Lib = "hackrf";
    private const int True = 1;

    /// <summary>USB product ID shared by the HackRF One and the HackRF Pro: only the board ID, read once open, tells them apart.</summary>
    private const int HackrfOneUsbId = 0x6089;

    private static readonly Lock InitLock = new();
    private static bool _initialised;

    /// <summary>Board names by serial, from every open: a receiver in use cannot be opened again to ask.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Boards = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Serials this process has open: never opened a second time just to read the board.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> OpenSerials = new(StringComparer.OrdinalIgnoreCase);

    static HackrfNativeDriver()
    {
        NativeLibraries.Register(Lib, "hackrf.dll", NativeLibraries.SdrBundleFolders);
    }

    public static HackrfNativeDriver Instance { get; } = new();

    public IReadOnlyList<HackrfDeviceInfo> ListDevices() => Call(() =>
    {
        EnsureInitialised();
        var list = Native.hackrf_device_list();
        if (list == null)
        {
            return (IReadOnlyList<HackrfDeviceInfo>)[];
        }

        try
        {
            var devices = new List<HackrfDeviceInfo>();
            for (var i = 0; i < list->DeviceCount; i++)
            {
                var serial = list->SerialNumbers[i] == null ? "" : Marshal.PtrToStringAnsi((nint)list->SerialNumbers[i])?.Trim() ?? "";
                if (serial.Length > 0)
                {
                    var usbId = list->UsbBoardIds[i];
                    var board = usbId == HackrfOneUsbId ? ProbeBoard(list, i, serial) : UsbBoardName(usbId);
                    devices.Add(new HackrfDeviceInfo(serial, board));
                }
            }

            return devices;
        }
        finally
        {
            Native.hackrf_device_list_free(list);
        }
    });

    public IHackrfDevice Open(string serial) => Call(() =>
    {
        EnsureInitialised();
        Check(Native.hackrf_open_by_serial(serial, out var handle), $"Opening HackRF {serial}");
        return (IHackrfDevice)new Device(handle, serial);
    });

    /// <summary>USB product IDs of the boards libhackrf knows. 0x6089 is a HackRF One or a HackRF Pro.</summary>
    private static string UsbBoardName(int usbBoardId) => usbBoardId switch
    {
        HackrfOneUsbId => "HackRF",
        0x604B => "HackRF Jawbreaker",
        0xCC15 => "rad1o",
        _ => "HackRF",
    };

    /// <summary>
    /// Opens a listed HackRF for a moment to read its board ID, as a HackRF One and a HackRF Pro look the same on
    /// USB. When it cannot be opened (in use), the name seen at its last open is used, or plain "HackRF".
    /// </summary>
    private static string ProbeBoard(DeviceList* list, int index, string serial)
    {
        if (!OpenSerials.ContainsKey(serial) && Native.hackrf_device_list_open(list, index, out var handle) >= 0 && handle != 0)
        {
            try
            {
                var board = ReadBoard(handle);
                if (board.Length > 0)
                {
                    Boards[serial] = board;
                    return board;
                }
            }
            finally
            {
                Native.hackrf_close(handle);
            }
        }

        return Boards.TryGetValue(serial, out var known) ? known : "HackRF";
    }

    /// <summary>
    /// The board's name from its board ID (hackrf_board_id). Named here rather than by hackrf_board_id_name for the
    /// boards FlexDecoder tells apart, as libhackrf before v2026.01.1 does not know the HackRF Pro (ID 5).
    /// </summary>
    internal static string BoardIdName(byte id, Func<byte, string?> libraryName) => id switch
    {
        2 or 4 => HackrfModels.OneName, // BOARD_ID_HACKRF1_OG, BOARD_ID_HACKRF1_R9
        5 => HackrfModels.ProName,      // BOARD_ID_PRALINE
        0xFE or 0xFF => "",              // unrecognised, undetected
        _ => libraryName(id)?.Trim() ?? "",
    };

    private static string ReadBoard(nint handle)
    {
        byte id = 0xFF;
        if (Native.hackrf_board_id_read(handle, &id) < 0)
        {
            return "";
        }

        return BoardIdName(id, i => Marshal.PtrToStringAnsi((nint)Native.hackrf_board_id_name(i)));
    }

    private static void EnsureInitialised()
    {
        lock (InitLock)
        {
            if (!_initialised)
            {
                // Once per process: hackrf_exit is left to process exit, as other streams may be open.
                Check(Native.hackrf_init(), "Starting libhackrf");
                _initialised = true;
            }
        }
    }

    /// <summary>Turns a missing library into a <see cref="HackrfException"/> with directions.</summary>
    private static T Call<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new HackrfException(MissingLibraryMessage, ex);
        }
    }

    private static void Check(int result, string what)
    {
        if (result < 0)
        {
            var name = Marshal.PtrToStringAnsi((nint)Native.hackrf_error_name(result));
            var hint = result == -5 ? ": not plugged in, or another program has it open" : "";
            throw new HackrfException($"{what} failed ({name ?? $"hackrf error {result}"}){hint}.");
        }
    }

    private sealed class Device : IHackrfDevice
    {
        private readonly Lock _lock = new();
        private nint _handle;
        private GCHandle _self;
        private IqSamplesHandler? _handler;
        private float[] _floats = [];

        public Device(nint handle, string serial)
        {
            _handle = handle;
            Serial = serial;
            OpenSerials[serial] = 0;
            Board = ReadBoard(handle);
            Firmware = ReadFirmware(handle);
            if (Board.Length > 0)
            {
                Boards[serial] = Board;
            }
        }

        public string Serial { get; }

        public string Board { get; }

        public string Firmware { get; }

        public bool IsStreaming
        {
            get
            {
                lock (_lock)
                {
                    return _handle != 0 && Native.hackrf_is_streaming(_handle) == True;
                }
            }
        }

        public void SetSampleRate(int sampleRate) => Do(h => Native.hackrf_set_sample_rate(h, sampleRate), $"Setting the sample rate to {sampleRate / 1e6:0.###} MS/s");

        public int SetBasebandFilter(int hz)
        {
            var width = Native.hackrf_compute_baseband_filter_bw((uint)Math.Max(hz, 0));
            Do(h => Native.hackrf_set_baseband_filter_bandwidth(h, width), "Setting the baseband filter");
            return (int)width;
        }

        public void SetFrequency(double hz) => Do(h => Native.hackrf_set_freq(h, (ulong)Math.Round(hz)), $"Tuning to {hz / 1e3:0.###} kHz");

        public void SetLnaGain(int db) => Do(h => Native.hackrf_set_lna_gain(h, (uint)db), "Setting the LNA gain");

        public void SetVgaGain(int db) => Do(h => Native.hackrf_set_vga_gain(h, (uint)db), "Setting the VGA gain");

        public void SetAmp(bool on) => Do(h => Native.hackrf_set_amp_enable(h, on ? (byte)1 : (byte)0), "Setting the RF amplifier");

        public void Start(IqSamplesHandler handler)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_handle == 0, this);
                _handler = handler;
                if (!_self.IsAllocated)
                {
                    _self = GCHandle.Alloc(this);
                }

                Check(Native.hackrf_start_rx(_handle, &OnTransfer, GCHandle.ToIntPtr(_self)), "Starting the stream");
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_handle != 0)
                {
                    // Waits for libhackrf's transfer thread, so the callback has finished when this returns.
                    Native.hackrf_stop_rx(_handle);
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

                Native.hackrf_stop_rx(_handle);
                Native.hackrf_close(_handle);
                _handle = 0;
                OpenSerials.TryRemove(Serial, out _);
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
                if (GCHandle.FromIntPtr(transfer->RxCtx).Target is Device { _handler: { } handler } device && transfer->ValidLength > 1)
                {
                    // Interleaved signed 8-bit I, Q.
                    var bytes = new ReadOnlySpan<sbyte>(transfer->Buffer, transfer->ValidLength & ~1);
                    if (device._floats.Length < bytes.Length)
                    {
                        device._floats = new float[bytes.Length];
                    }

                    var floats = device._floats.AsSpan(0, bytes.Length);
                    for (var i = 0; i < bytes.Length; i++)
                    {
                        floats[i] = bytes[i] * (1f / 128f);
                    }

                    handler(floats, 0);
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
            var buffer = stackalloc byte[256];
            if (Native.hackrf_version_string_read(handle, buffer, 255) < 0)
            {
                return "";
            }

            buffer[255] = 0;
            return Encoding.ASCII.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(buffer)).Trim();
        }
    }

    /// <summary>hackrf_transfer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Transfer
    {
        public nint Device;
        public byte* Buffer;
        public int BufferLength;
        public int ValidLength;
        public nint RxCtx;
        public nint TxCtx;
    }

    /// <summary>hackrf_device_list_t.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceList
    {
        public byte** SerialNumbers;
        public int* UsbBoardIds;
        public int* UsbDeviceIndex;
        public int DeviceCount;
        public void** UsbDevices;
        public int UsbDeviceCount;
    }

    private static partial class Native
    {
        [LibraryImport(Lib)]
        public static partial int hackrf_init();

        [LibraryImport(Lib)]
        public static partial DeviceList* hackrf_device_list();

        [LibraryImport(Lib)]
        public static partial void hackrf_device_list_free(DeviceList* list);

        [LibraryImport(Lib)]
        public static partial int hackrf_device_list_open(DeviceList* list, int idx, out nint device);

        [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
        public static partial int hackrf_open_by_serial(string? desiredSerialNumber, out nint device);

        [LibraryImport(Lib)]
        public static partial int hackrf_close(nint device);

        [LibraryImport(Lib)]
        public static partial int hackrf_start_rx(nint device, delegate* unmanaged[Cdecl]<Transfer*, int> callback, nint rxCtx);

        [LibraryImport(Lib)]
        public static partial int hackrf_stop_rx(nint device);

        [LibraryImport(Lib)]
        public static partial int hackrf_is_streaming(nint device);

        [LibraryImport(Lib)]
        public static partial int hackrf_set_freq(nint device, ulong freqHz);

        [LibraryImport(Lib)]
        public static partial int hackrf_set_sample_rate(nint device, double freqHz);

        [LibraryImport(Lib)]
        public static partial uint hackrf_compute_baseband_filter_bw(uint bandwidthHz);

        [LibraryImport(Lib)]
        public static partial int hackrf_set_baseband_filter_bandwidth(nint device, uint bandwidthHz);

        [LibraryImport(Lib)]
        public static partial int hackrf_set_lna_gain(nint device, uint value);

        [LibraryImport(Lib)]
        public static partial int hackrf_set_vga_gain(nint device, uint value);

        [LibraryImport(Lib)]
        public static partial int hackrf_set_amp_enable(nint device, byte value);

        [LibraryImport(Lib)]
        public static partial int hackrf_board_id_read(nint device, byte* value);

        [LibraryImport(Lib)]
        public static partial byte* hackrf_board_id_name(int boardId);

        [LibraryImport(Lib)]
        public static partial int hackrf_version_string_read(nint device, byte* version, byte length);

        [LibraryImport(Lib)]
        public static partial byte* hackrf_error_name(int errcode);
    }
}
