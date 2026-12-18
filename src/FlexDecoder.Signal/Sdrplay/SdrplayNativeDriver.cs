using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace FlexDecoder.Signal.Sdrplay;

/// <summary>
/// <see cref="ISdrplayDriver"/> over SDRplay's API v3 (<c>sdrplay_api.dll</c>). The API is not
/// shipped with FlexDecoder (its licence forbids it): install SDRplay's API package, which also
/// runs the SDRplay service the API talks to. The DLL is found on the normal search path, then
/// in the folder the installer records in the registry, then in Program Files\SDRplay\API\x64.
/// </summary>
/// <remarks>
/// Struct layouts follow the v3 headers (sdrplay_api_*.h). Newer 3.x versions only append
/// fields, which this code never reads. As a check that the layout matches, the defaults the API
/// fills in on opening (2 MHz ADC rate, a valid IF filter, an RF frequency in range) are
/// verified before anything is written.
/// </remarks>
public sealed unsafe partial class SdrplayNativeDriver : ISdrplayDriver
{
    public const string MissingApiMessage =
        "The SDRplay API was not found. Install the SDRplay API package (version 3) from sdrplay.com; it includes the service the API needs.";

    private const string Lib = "sdrplay_api";
    private const int MaxDevices = 16;

    private static readonly Lock OpenLock = new();
    private static int _openCount;

    static SdrplayNativeDriver()
    {
        NativeLibraries.Register(Lib, "sdrplay_api.dll", CandidateFolders);
    }

    public static SdrplayNativeDriver Instance { get; } = new();

    private static IEnumerable<string> CandidateFolders()
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        string? installDir = null;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SDRplay\Service\API");
            installDir = key?.GetValue("Install_Dir") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        if (!string.IsNullOrWhiteSpace(installDir))
        {
            yield return Path.Combine(installDir, "x64");
            yield return installDir;
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SDRplay", "API", "x64");
    }

    public IReadOnlyList<SdrplayDeviceInfo> ListDevices() => Call(() =>
    {
        AcquireApi();
        try
        {
            return GetDevices().Select(d => d.Info).ToArray();
        }
        finally
        {
            ReleaseApi();
        }
    });

    public ISdrplayDevice Open(string serial, SdrplayAntenna antenna) => Call(() =>
    {
        AcquireApi();
        try
        {
            Check(Native.sdrplay_api_LockDeviceApi(), "Locking the SDRplay API");
            try
            {
                var found = GetDevicesLocked().FirstOrDefault(d => d.Info.Serial == serial);
                if (found.Info is null)
                {
                    throw new SdrplayException($"RSP {serial} is not plugged in, or another program is using it.");
                }

                var device = found.Raw;
                if (found.Info.HardwareId == SdrplayModels.RspDuo)
                {
                    // One tuner of the two: tuner 2 when antenna B is asked for, else tuner 1.
                    device.Tuner = antenna == SdrplayAntenna.B ? TunerB : TunerA;
                    device.RspDuoMode = RspDuoModeSingleTuner;
                }

                Check(Native.sdrplay_api_SelectDevice(&device), $"Selecting RSP {serial}");
                try
                {
                    return (ISdrplayDevice)new Device(found.Info, device);
                }
                catch
                {
                    Native.sdrplay_api_ReleaseDevice(&device);
                    throw;
                }
            }
            finally
            {
                Native.sdrplay_api_UnlockDeviceApi();
            }
        }
        catch
        {
            ReleaseApi();
            throw;
        }
    });

    private static T Call<T>(Func<T> f)
    {
        try
        {
            return f();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new SdrplayException(MissingApiMessage, ex);
        }
    }

    /// <summary>sdrplay_api_Open is per process: opened on first use, closed after the last.</summary>
    private static void AcquireApi()
    {
        lock (OpenLock)
        {
            if (_openCount == 0)
            {
                var err = Native.sdrplay_api_Open();
                if (err != 0)
                {
                    throw new SdrplayException(err == ErrServiceNotResponding
                        ? "The SDRplay API service is not responding. Start the \"SDRplay API Service\" (or reinstall the API) and try again."
                        : $"Opening the SDRplay API failed: {ErrorString(err)}.");
                }

                float version = 0;
                if (Native.sdrplay_api_ApiVersion(&version) is var verr && verr != 0 && version == 0)
                {
                    Native.sdrplay_api_Close();
                    throw new SdrplayException($"Reading the SDRplay API version failed: {ErrorString(verr)}.");
                }

                if (version is < 3.0f or >= 4.0f)
                {
                    Native.sdrplay_api_Close();
                    throw new SdrplayException($"SDRplay API {version:0.00} is installed; FlexDecoder needs version 3.");
                }

                ApiVersion = version;
            }

            _openCount++;
        }
    }

    private static void ReleaseApi()
    {
        lock (OpenLock)
        {
            if (_openCount > 0 && --_openCount == 0)
            {
                Native.sdrplay_api_Close();
            }
        }
    }

    /// <summary>Version reported by the API when it was last opened.</summary>
    public static float ApiVersion { get; private set; }

    private static List<(SdrplayDeviceInfo Info, DeviceT Raw)> GetDevices()
    {
        Check(Native.sdrplay_api_LockDeviceApi(), "Locking the SDRplay API");
        try
        {
            return GetDevicesLocked();
        }
        finally
        {
            Native.sdrplay_api_UnlockDeviceApi();
        }
    }

    private static List<(SdrplayDeviceInfo Info, DeviceT Raw)> GetDevicesLocked()
    {
        var devices = stackalloc DeviceT[MaxDevices];
        uint count = 0;
        Check(Native.sdrplay_api_GetDevices(devices, &count, MaxDevices), "Listing RSPs");
        var list = new List<(SdrplayDeviceInfo, DeviceT)>();
        for (var i = 0; i < Math.Min(count, (uint)MaxDevices); i++)
        {
            var serial = Encoding.ASCII.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(devices[i].SerNo)).Trim();
            list.Add((new SdrplayDeviceInfo(serial, devices[i].HwVer), devices[i]));
        }

        return list;
    }

    private static void Check(int err, string what)
    {
        if (err != 0)
        {
            throw new SdrplayException($"{what} failed: {ErrorString(err)}.");
        }
    }

    private static string ErrorString(int err)
    {
        try
        {
            var p = Native.sdrplay_api_GetErrorString(err);
            return p == 0 ? $"error {err}" : Marshal.PtrToStringAnsi(p) ?? $"error {err}";
        }
        catch (EntryPointNotFoundException)
        {
            return $"error {err}";
        }
    }

    private sealed class Device : ISdrplayDevice
    {
        private readonly Lock _lock = new();
        private DeviceT _device;
        private DeviceParams* _params;
        private bool _selected = true;
        private bool _streaming;
        private GCHandle _self;
        private SdrplaySamplesHandler? _onSamples;
        private Action<SdrplayEventKind>? _onEvent;

        /// <summary>Takes over a selected device; on failure the caller releases it.</summary>
        public Device(SdrplayDeviceInfo info, DeviceT device)
        {
            Info = info;
            _device = device;
            DeviceParams* p = null;
            Check(Native.sdrplay_api_GetDeviceParams(device.Dev, &p), "Reading the RSP's parameters");
            if (p is null || p->Dev is null || Channel(p) is null)
            {
                throw new SdrplayException("The SDRplay API returned no parameters for this RSP.");
            }

            _params = p;
            var fs = p->Dev->FsFreq.FsHz;
            var ch = Channel(p);
            if (fs is < 1e6 or > 12e6 || !ValidBandwidths.Contains(ch->TunerParams.BwType) || ch->TunerParams.RfFreq.RfHz is <= 0 or > 3e9)
            {
                throw new SdrplayException(
                    $"SDRplay API {ApiVersion:0.00} lays out its parameters differently from what FlexDecoder expects (read ADC rate {fs}, IF filter {ch->TunerParams.BwType}). Nothing was changed.");
            }
        }

        public SdrplayDeviceInfo Info { get; }

        private int Tuner => _device.Tuner is TunerA or TunerB ? _device.Tuner : TunerA;

        private static RxChannelParams* Channel(DeviceParams* p) => p->RxB is not null && p->RxA is null ? p->RxB : p->RxA;

        private RxChannelParams* Ch => _device.Tuner == TunerB && _params->RxB is not null ? _params->RxB : _params->RxA;

        public void Start(SdrplaySettings settings, SdrplaySamplesHandler onSamples, Action<SdrplayEventKind> onEvent)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(!_selected, this);
                var (fs, decimation, bandwidthKhz) = SdrplayModels.RatePlan(settings.SampleRate);
                var ch = Ch;
                _params->Dev->FsFreq.FsHz = fs;
                ch->TunerParams.IfType = IfZero;
                ch->TunerParams.BwType = bandwidthKhz;
                ch->TunerParams.LoMode = LoAuto;
                ch->TunerParams.RfFreq.RfHz = settings.CenterHz;
                ch->CtrlParams.Decimation.Enable = (byte)(decimation > 1 ? 1 : 0);
                ch->CtrlParams.Decimation.DecimationFactor = (byte)decimation;
                ch->CtrlParams.Decimation.WideBandSignal = 0;
                ch->CtrlParams.DcOffset.DCenable = 1;
                ch->CtrlParams.DcOffset.IQenable = 1;
                WriteGain(ch, settings.Gain);
                ApplyAntenna(settings.Antenna);

                _onSamples = onSamples;
                _onEvent = onEvent;
                if (!_self.IsAllocated)
                {
                    _self = GCHandle.Alloc(this);
                }

                var callbacks = new CallbackFns
                {
                    StreamA = &OnStream,
                    StreamB = &OnStream,
                    Event = &OnEventCallback,
                };
                Check(Native.sdrplay_api_Init(_device.Dev, &callbacks, GCHandle.ToIntPtr(_self)), "Starting the RSP");
                _streaming = true;
            }
        }

        private void ApplyAntenna(SdrplayAntenna antenna)
        {
            if (antenna == SdrplayAntenna.Default)
            {
                return;
            }

            var ch = Ch;
            switch (Info.HardwareId)
            {
                case SdrplayModels.Rsp2 when antenna is SdrplayAntenna.A or SdrplayAntenna.B:
                    ch->Rsp2TunerParams.AntennaSel = antenna == SdrplayAntenna.A ? Rsp2AntennaA : Rsp2AntennaB;
                    ch->Rsp2TunerParams.AmPortSel = AmPort2;
                    break;
                case SdrplayModels.Rsp2 when antenna == SdrplayAntenna.HiZ:
                    ch->Rsp2TunerParams.AmPortSel = AmPort1;
                    break;
                case SdrplayModels.RspDuo when antenna is SdrplayAntenna.A or SdrplayAntenna.B:
                    // Tuner chosen on opening; the 50 Ω port of tuner 1.
                    ch->RspDuoTunerParams.Tuner1AmPortSel = AmPort2;
                    break;
                case SdrplayModels.RspDuo when antenna == SdrplayAntenna.HiZ:
                    ch->RspDuoTunerParams.Tuner1AmPortSel = AmPort1;
                    break;
                case SdrplayModels.RspDx or SdrplayModels.RspDxR2 when antenna is SdrplayAntenna.A or SdrplayAntenna.B or SdrplayAntenna.C:
                    _params->Dev->RspDxParams.AntennaSel = antenna - SdrplayAntenna.A;
                    break;
                case SdrplayModels.Rsp1 or SdrplayModels.Rsp1A or SdrplayModels.Rsp1B when antenna == SdrplayAntenna.A:
                    break;
                default:
                    throw new SdrplayException($"The {Info.Model} has no antenna input {AntennaName(antenna)}.");
            }
        }

        private static string AntennaName(SdrplayAntenna antenna) => antenna == SdrplayAntenna.HiZ ? "Hi-Z" : antenna.ToString();

        private static void WriteGain(RxChannelParams* ch, SdrplayGain gain)
        {
            ch->CtrlParams.Agc.Enable = gain.Agc ? Agc50Hz : AgcDisable;
            ch->TunerParams.Gain.GRdB = Math.Clamp(gain.GainReductionDb, 20, 59);
            ch->TunerParams.Gain.LnaState = (byte)Math.Clamp(gain.LnaState, 0, 27);
        }

        public void SetFrequency(double hz)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(!_selected, this);
                Ch->TunerParams.RfFreq.RfHz = hz;
                if (_streaming)
                {
                    Check(Native.sdrplay_api_Update(_device.Dev, Tuner, UpdateTunerFrf, 0), $"Tuning to {hz / 1e3:0.###} kHz");
                }
            }
        }

        public void SetGain(SdrplayGain gain)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(!_selected, this);
                WriteGain(Ch, gain);
                if (_streaming)
                {
                    Check(Native.sdrplay_api_Update(_device.Dev, Tuner, UpdateCtrlAgc | UpdateTunerGr, 0), "Setting the gain");
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_streaming)
                {
                    // Waits for the API's threads, so no callback runs after this.
                    Native.sdrplay_api_Uninit(_device.Dev);
                    _streaming = false;
                }

                _onSamples = null;
                _onEvent = null;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                Stop();
                Release();
                if (_self.IsAllocated)
                {
                    _self.Free();
                }
            }
        }

        private void Release()
        {
            if (!_selected)
            {
                return;
            }

            _selected = false;
            _params = null;
            Native.sdrplay_api_LockDeviceApi();
            var device = _device;
            Native.sdrplay_api_ReleaseDevice(&device);
            Native.sdrplay_api_UnlockDeviceApi();
            ReleaseApi();
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnStream(short* xi, short* xq, StreamCbParams* p, uint numSamples, uint reset, nint context)
        {
            try
            {
                if (GCHandle.FromIntPtr(context).Target is Device { _onSamples: { } handler } && numSamples > 0)
                {
                    handler(new ReadOnlySpan<short>(xi, (int)numSamples), new ReadOnlySpan<short>(xq, (int)numSamples), p is not null && p->RfChanged != 0);
                }
            }
            catch
            {
                // Nothing may unwind into the API.
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnEventCallback(int eventId, int tuner, int* eventParams, nint context)
        {
            try
            {
                if (GCHandle.FromIntPtr(context).Target is not Device device)
                {
                    return;
                }

                switch (eventId)
                {
                    case EventPowerOverloadChange:
                        // The API sends no further overload messages until this one is acknowledged.
                        Native.sdrplay_api_Update(device._device.Dev, tuner, UpdateCtrlOverloadMsgAck, 0);
                        device._onEvent?.Invoke(eventParams is not null && *eventParams == OverloadDetected
                            ? SdrplayEventKind.OverloadDetected
                            : SdrplayEventKind.OverloadCorrected);
                        break;
                    case EventDeviceRemoved:
                        device._onEvent?.Invoke(SdrplayEventKind.DeviceRemoved);
                        break;
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>Sizes and key offsets of the structures as laid out here, for the layout test (x64 C layout of the v3 headers).</summary>
    internal static IReadOnlyDictionary<string, int> Layout() => new Dictionary<string, int>
    {
        ["DeviceT"] = sizeof(DeviceT),
        ["DeviceT.Dev"] = (int)Marshal.OffsetOf<DeviceT>(nameof(DeviceT.Dev)),
        ["Gain"] = sizeof(Gain),
        ["TunerParams"] = sizeof(TunerParams),
        ["TunerParams.RfFreq"] = (int)Marshal.OffsetOf<TunerParams>(nameof(TunerParams.RfFreq)),
        ["ControlParams"] = sizeof(ControlParams),
        ["ControlParams.Agc"] = (int)Marshal.OffsetOf<ControlParams>(nameof(ControlParams.Agc)),
        ["RxChannelParams"] = sizeof(RxChannelParams),
        ["RxChannelParams.Rsp2TunerParams"] = (int)Marshal.OffsetOf<RxChannelParams>(nameof(RxChannelParams.Rsp2TunerParams)),
        ["RxChannelParams.RspDuoTunerParams"] = (int)Marshal.OffsetOf<RxChannelParams>(nameof(RxChannelParams.RspDuoTunerParams)),
        ["DevParams"] = sizeof(DevParams),
        ["DevParams.FsFreq"] = (int)Marshal.OffsetOf<DevParams>(nameof(DevParams.FsFreq)),
        ["DevParams.RspDxParams"] = (int)Marshal.OffsetOf<DevParams>(nameof(DevParams.RspDxParams)),
        ["StreamCbParams.RfChanged"] = (int)Marshal.OffsetOf<StreamCbParams>(nameof(StreamCbParams.RfChanged)),
    };

    private static readonly int[] ValidBandwidths = [200, 300, 600, 1536, 5000, 6000, 7000, 8000];

    private const int ErrServiceNotResponding = 14;
    private const int TunerA = 1;
    private const int TunerB = 2;
    private const int RspDuoModeSingleTuner = 1;
    private const int IfZero = 0;
    private const int LoAuto = 1;
    private const int AgcDisable = 0;
    private const int Agc50Hz = 2;
    private const int Rsp2AntennaA = 5;
    private const int Rsp2AntennaB = 6;
    private const int AmPort1 = 1;
    private const int AmPort2 = 0;
    private const int EventPowerOverloadChange = 1;
    private const int EventDeviceRemoved = 2;
    private const int OverloadDetected = 0;
    private const int UpdateTunerGr = 0x00008000;
    private const int UpdateTunerFrf = 0x00020000;
    private const int UpdateCtrlAgc = 0x01000000;
    private const int UpdateCtrlOverloadMsgAck = 0x04000000;

    // ---- sdrplay_api v3 structures (sdrplay_api.h, _dev.h, _rx_channel.h, _tuner.h, _control.h, _rsp*.h) ----

    /// <summary>sdrplay_api_DeviceT. Byte 76 is "valid" in later 3.x and padding before; it is never read, and the size (96) is the same either way.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceT
    {
        public fixed byte SerNo[64];
        public byte HwVer;
        public int Tuner;
        public int RspDuoMode;
        public byte Valid;
        public double RspDuoSampleFreq;
        public nint Dev;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GainValues
    {
        public float Curr;
        public float Max;
        public float Min;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Gain
    {
        public int GRdB;
        public byte LnaState;
        public byte SyncUpdate;
        public int MinGr;
        public GainValues GainVals;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RfFreq
    {
        public double RfHz;
        public byte SyncUpdate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DcOffsetTuner
    {
        public byte DcCal;
        public byte SpeedUp;
        public int TrackTime;
        public int RefreshRateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TunerParams
    {
        public int BwType;
        public int IfType;
        public int LoMode;
        public Gain Gain;
        public RfFreq RfFreq;
        public DcOffsetTuner DcOffsetTuner;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DcOffset
    {
        public byte DCenable;
        public byte IQenable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Decimation
    {
        public byte Enable;
        public byte DecimationFactor;
        public byte WideBandSignal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Agc
    {
        public int Enable;
        public int SetPointDbfs;
        public ushort AttackMs;
        public ushort DecayMs;
        public ushort DecayDelayMs;
        public ushort DecayThresholdDb;
        public int SyncUpdate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ControlParams
    {
        public DcOffset DcOffset;
        public Decimation Decimation;
        public Agc Agc;
        public int AdsbMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rsp1aTunerParams
    {
        public byte BiasTEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rsp2TunerParams
    {
        public byte BiasTEnable;
        public int AmPortSel;
        public int AntennaSel;
        public byte RfNotchEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RspDuoTunerParams
    {
        public byte BiasTEnable;
        public int Tuner1AmPortSel;
        public byte Tuner1AmNotchEnable;
        public byte RfNotchEnable;
        public byte RfDabNotchEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RspDxTunerParams
    {
        public int HdrBw;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RxChannelParams
    {
        public TunerParams TunerParams;
        public ControlParams CtrlParams;
        public Rsp1aTunerParams Rsp1aTunerParams;
        public Rsp2TunerParams Rsp2TunerParams;
        public RspDuoTunerParams RspDuoTunerParams;
        public RspDxTunerParams RspDxTunerParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FsFreq
    {
        public double FsHz;
        public byte SyncUpdate;
        public byte ReCal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SyncUpdate
    {
        public uint SampleNum;
        public uint Period;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResetFlags
    {
        public byte ResetGainUpdate;
        public byte ResetRfUpdate;
        public byte ResetFsUpdate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rsp1aParams
    {
        public byte RfNotchEnable;
        public byte RfDabNotchEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rsp2Params
    {
        public byte ExtRefOutputEn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RspDuoParams
    {
        public int ExtRefOutputEn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RspDxParams
    {
        public byte HdrEnable;
        public byte BiasTEnable;
        public int AntennaSel;
        public byte RfNotchEnable;
        public byte RfDabNotchEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevParams
    {
        public double Ppm;
        public FsFreq FsFreq;
        public SyncUpdate SyncUpdate;
        public ResetFlags ResetFlags;
        public int Mode;
        public uint SamplesPerPkt;
        public Rsp1aParams Rsp1aParams;
        public Rsp2Params Rsp2Params;
        public RspDuoParams RspDuoParams;
        public RspDxParams RspDxParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceParams
    {
        public DevParams* Dev;
        public RxChannelParams* RxA;
        public RxChannelParams* RxB;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamCbParams
    {
        public uint FirstSampleNum;
        public int GrChanged;
        public int RfChanged;
        public int FsChanged;
        public uint NumSamples;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackFns
    {
        public delegate* unmanaged[Cdecl]<short*, short*, StreamCbParams*, uint, uint, nint, void> StreamA;
        public delegate* unmanaged[Cdecl]<short*, short*, StreamCbParams*, uint, uint, nint, void> StreamB;
        public delegate* unmanaged[Cdecl]<int, int, int*, nint, void> Event;
    }

    private static partial class Native
    {
        [LibraryImport(Lib)]
        public static partial int sdrplay_api_Open();

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_Close();

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_ApiVersion(float* apiVer);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_LockDeviceApi();

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_UnlockDeviceApi();

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_GetDevices(DeviceT* devices, uint* numDevs, uint maxDevs);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_SelectDevice(DeviceT* device);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_ReleaseDevice(DeviceT* device);

        [LibraryImport(Lib)]
        public static partial nint sdrplay_api_GetErrorString(int err);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_GetDeviceParams(nint dev, DeviceParams** deviceParams);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_Init(nint dev, CallbackFns* callbackFns, nint cbContext);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_Uninit(nint dev);

        [LibraryImport(Lib)]
        public static partial int sdrplay_api_Update(nint dev, int tuner, int reasonForUpdate, int reasonForUpdateExt1);
    }
}
