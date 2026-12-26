using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;

namespace FlexDecoder.Core.Settings;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>Saved size and position of a window.</summary>
public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

/// <summary>User settings persisted between runs.</summary>
public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>
    /// Where the receiver is, for the channels used in one region only (APRS, ACARS, pagers, NOAA
    /// Weather Radio); null takes it from the country set in Windows.
    /// </summary>
    public RadioRegion? Region { get; set; }

    public WindowPlacement? MainWindow { get; set; }

    public ReceiverSettings Receiver { get; set; } = new();

    public AleSettings Ale { get; set; } = new();

    public SelcalSettings Selcal { get; set; } = new();

    public HfdlSettings Hfdl { get; set; } = new();

    public NavtexSettings Navtex { get; set; } = new();

    public DscSettings Dsc { get; set; } = new();

    public SitorBSettings SitorB { get; set; } = new();

    public WefaxSettings Wefax { get; set; } = new();

    public PskSettings Psk { get; set; } = new();

    public CwSettings Cw { get; set; } = new();

    public Ft8Settings Ft8 { get; set; } = new();

    public Ft4Settings Ft4 { get; set; } = new();

    public WsprSettings Wspr { get; set; } = new();

    public AprsSettings Aprs { get; set; } = new();

    public Vdl2Settings Vdl2 { get; set; } = new();

    public AcarsVhfSettings AcarsVhf { get; set; } = new();

    public PocsagSettings Pocsag { get; set; } = new();

    public DmrSettings Dmr { get; set; } = new();

    public SameSettings Same { get; set; } = new();

    public DStarSettings DStar { get; set; } = new();

    public AisSettings Ais { get; set; } = new();

    public Beacon406Settings Beacon406 { get; set; } = new();

    public RadiosondeSettings Radiosonde { get; set; } = new();

    public Atsc3Settings Atsc3 { get; set; } = new();

    public IdentifierSettings Identifier { get; set; } = new();

    /// <summary>Channels to decode: a mode on a published frequency, in whichever stream covers it.</summary>
    public List<ChannelSettings> Channels { get; set; } = [];

    /// <summary>Frequencies the user added to the frequency database.</summary>
    public List<BookmarkSettings> Bookmarks { get; set; } = [];

    public StorageSettings Storage { get; set; } = new();

    public SpectrumSettings Spectrum { get; set; } = new();

    public AnalyzerSettings Analyzer { get; set; } = new();
}

/// <summary>A decoder channel.</summary>
public sealed class ChannelSettings
{
    public string ModeId { get; set; } = "";

    /// <summary>Published frequency, Hz.</summary>
    public double FrequencyHz { get; set; }

    public bool Enabled { get; set; } = true;
}

/// <summary>A user bookmark in the frequency database.</summary>
public sealed class BookmarkSettings
{
    public double FrequencyHz { get; set; }

    public string ModeId { get; set; } = "";

    public string Name { get; set; } = "";

    public ModeCategory Category { get; set; } = ModeCategory.Utility;

    public double SignalOffsetHz { get; set; }

    public double BandwidthHz { get; set; } = 3000;

    public static BookmarkSettings From(KnownFrequency f) => new()
    {
        FrequencyHz = f.FrequencyHz,
        ModeId = f.ModeId,
        Name = f.Name,
        Category = f.Category,
        SignalOffsetHz = f.SignalOffsetHz,
        BandwidthHz = f.BandwidthHz,
    };

    public KnownFrequency ToKnownFrequency() =>
        new(FrequencyHz, ModeId, Name, Category, SignalOffsetHz, BandwidthHz, IsBookmark: true);
}

/// <summary>Message history.</summary>
public sealed class StorageSettings
{
    /// <summary>Messages older than this are deleted at startup and daily; 0 keeps everything.</summary>
    public int RetentionDays { get; set; } = 30;
}

/// <summary>Spectrum and waterfall display.</summary>
public sealed class SpectrumSettings
{
    /// <summary>Bottom of the colour scale, dBFS.</summary>
    public double FloorDb { get; set; } = -120;

    /// <summary>Colour scale range, dB.</summary>
    public double RangeDb { get; set; } = 60;

    /// <summary>Set the floor from the noise automatically.</summary>
    public bool AutoFloor { get; set; } = true;
}

/// <summary>Spectrum Analyzer page.</summary>
public sealed class AnalyzerSettings
{
    /// <summary>Bins per FFT (power of two); sets the resolution bandwidth.</summary>
    public int FftSize { get; set; } = 8192;

    /// <summary>Frames in the Average trace.</summary>
    public int AverageCount { get; set; } = 10;

    /// <summary>Level at the top of the graticule, dBFS.</summary>
    public double RefLevelDb { get; set; } = -20;

    /// <summary>Vertical scale, dB per division (ten divisions).</summary>
    public double DbPerDiv { get; set; } = 10;
}

/// <summary>HFDL decoding.</summary>
public sealed class HfdlSettings
{
    /// <summary>Decode every known HFDL frequency inside the receiver's band.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>NAVTEX decoding.</summary>
public sealed class NavtexSettings
{
    /// <summary>
    /// 518 kHz international, 490 kHz national, 424 kHz Japan's national service (in Japanese),
    /// 4209.5 kHz HF NAVTEX: every frequency of the bundled station list.
    /// </summary>
    public static readonly IReadOnlyList<double> DefaultFrequenciesKhz = [424, 490, 518, 4209.5];

    public bool Enabled { get; set; } = true;

    public List<double> FrequenciesKhz { get; set; } = [.. DefaultFrequenciesKhz];
}

/// <summary>SITOR-B broadcasts.</summary>
public sealed class SitorBSettings
{
    /// <summary>Decode every SITOR-B frequency in the frequency database (bookmarks included) inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Amateur FT4.</summary>
public sealed class Ft4Settings
{
    /// <summary>Decode the FT4 frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Amateur APRS / AX.25 packet on VHF.</summary>
public sealed class AprsSettings
{
    /// <summary>Decode the APRS frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>VDL Mode 2 aviation data link on VHF.</summary>
public sealed class Vdl2Settings
{
    /// <summary>Decode the VDL2 frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Plain-old ACARS on VHF.</summary>
public sealed class AcarsVhfSettings
{
    /// <summary>Decode the VHF ACARS frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>D-STAR digital voice (callsigns, messages and positions; no voice).</summary>
public sealed class DStarSettings
{
    /// <summary>Decode the "dstar" frequencies in the frequency database (bookmarks) inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>NOAA Weather Radio SAME alerts.</summary>
public sealed class SameSettings
{
    /// <summary>Decode the NOAA Weather Radio frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>POCSAG pagers.</summary>
public sealed class PocsagSettings
{
    /// <summary>
    /// Decode the POCSAG frequencies in the frequency database inside a running stream. Off by
    /// default: pages are often personal, and some countries forbid listening to them.
    /// </summary>
    public bool Enabled { get; set; }
}

/// <summary>DMR (ETSI TS 102 361) land mobile radio, and following DMR Tier III trunked systems.</summary>
public sealed class DmrSettings
{
    /// <summary>
    /// Decode the DMR frequencies in the frequency database inside a running stream. Off by
    /// default: land mobile traffic carries personal data (radio IDs, talker aliases, positions,
    /// messages), and some countries forbid listening to it. Results stay on this computer.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Follow Tier III control channels: open a decoder on each granted traffic channel the stream covers, for the call.</summary>
    public bool FollowTrafficChannels { get; set; } = true;

    /// <summary>
    /// Logical channel numbers to frequencies for trunked systems that do not broadcast them,
    /// one "LPCN = MHz" per line (radios hold this plan; it is not on the air unless the system
    /// sends absolute grants or channel announcements).
    /// </summary>
    public string ChannelPlan { get; set; } = "";
}

/// <summary>AIS (ships) on VHF.</summary>
public sealed class AisSettings
{
    /// <summary>Decode the AIS frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>406 MHz distress beacons.</summary>
public sealed class Beacon406Settings
{
    /// <summary>Decode the 406.0 to 406.1 MHz beacon band inside a running stream.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Play a sound the first time a beacon's distress alert is heard (not for tests).</summary>
    public bool AlertSound { get; set; } = true;
}

/// <summary>Weather balloons' radiosondes.</summary>
public sealed class RadiosondeSettings
{
    /// <summary>Search the 400 to 406 MHz band inside a running stream for RS41 radiosondes.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>ATSC 3.0 (NextGen TV) on the UHF and VHF TV channels.</summary>
public sealed class Atsc3Settings
{
    /// <summary>Decode the ATSC 3.0 channels bookmarked in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Amateur WSPR.</summary>
public sealed class WsprSettings
{
    /// <summary>Decode the WSPR frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Amateur FT8.</summary>
public sealed class Ft8Settings
{
    /// <summary>Decode the FT8 frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Amateur PSK31/63/125.</summary>
public sealed class PskSettings
{
    /// <summary>Decode the PSK watch frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Morse code.</summary>
public sealed class CwSettings
{
    /// <summary>Decode the CW calling and beacon frequencies in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>MF/HF DSC decoding.</summary>
public sealed class DscSettings
{
    /// <summary>The MF/HF distress and safety DSC frequencies.</summary>
    public static readonly IReadOnlyList<double> DefaultFrequenciesKhz = [2187.5, 4207.5, 6312, 8414.5, 12577, 16804.5];

    public bool Enabled { get; set; } = true;

    public List<double> FrequenciesKhz { get; set; } = [.. DefaultFrequenciesKhz];

    /// <summary>Play a sound for distress and urgency calls.</summary>
    public bool AlertSound { get; set; } = true;

    /// <summary>Decode VHF DSC (channel 70, from the frequency database) inside a running stream.</summary>
    public bool VhfEnabled { get; set; } = true;
}

/// <summary>The signal identifier and scanner.</summary>
public sealed class IdentifierSettings
{
    /// <summary>Seconds of I/Q captured for each identification (detection, features, trial decodes).</summary>
    public double CaptureSeconds { get; set; } = 10;

    /// <summary>Give a signal confirmed by a trial decode a channel of that mode automatically.</summary>
    public bool AutoDecode { get; set; }

    /// <summary>Save every capture that holds a signal as a SigMF recording, labelled with what was identified on it.</summary>
    public bool SaveCaptures { get; set; }

    /// <summary>Minutes between automatic searches of the stream while watching.</summary>
    public double WatchMinutes { get; set; } = 2;

    /// <summary>Pan centres for the scanner, kHz.</summary>
    public List<double> ScanFrequenciesKhz { get; set; } = [];

    /// <summary>Seconds the scanner listens on each frequency (the capture runs after the pan settles).</summary>
    public double DwellSeconds { get; set; } = 12;
}

/// <summary>WEFAX decoding.</summary>
public sealed class WefaxSettings
{
    /// <summary>Decode every WEFAX station in the frequency database inside a running stream.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Where finished charts are saved; null for the default (Images in the data folder).</summary>
    public string? ImageFolder { get; set; }

    /// <summary>Line period adjustment (ppm) used when the period cannot be measured from phasing.</summary>
    public double SlantPpm { get; set; }

    /// <summary>Line rate for manual starts and transmissions without phasing.</summary>
    public int DefaultLpm { get; set; } = 120;

    /// <summary>Index of cooperation for manual starts.</summary>
    public int DefaultIoc { get; set; } = 576;

    /// <summary>Broadcast times to show and, optionally, tune to. Starts as <see cref="NewDefaultSchedule"/>.</summary>
    public List<WefaxScheduleEntry> Schedule { get; set; } = NewDefaultSchedule();

    /// <summary>Retune the pan to each scheduled chart shortly before it starts.</summary>
    public bool TuneToSchedule { get; set; }

    private const string DefaultScheduleResource = "FlexDecoder.Core.Data.wefax-schedule.json";

    private static readonly Lazy<IReadOnlyList<WefaxScheduleEntry>> BundledSchedule = new(() =>
    {
        using var stream = typeof(WefaxSettings).Assembly.GetManifestResourceStream(DefaultScheduleResource)
            ?? throw new InvalidOperationException($"Embedded resource {DefaultScheduleResource} is missing.");
        var file = System.Text.Json.JsonSerializer.Deserialize<ScheduleFile>(stream, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException($"Embedded resource {DefaultScheduleResource} is empty.");
        return file.Entries;
    });

    /// <summary>
    /// The bundled schedule (<c>Data/wefax-schedule.json</c>): every daily chart of the US Coast Guard
    /// stations in NOAA's radiofax schedule, as fresh copies the caller may change.
    /// </summary>
    public static List<WefaxScheduleEntry> NewDefaultSchedule() =>
        [.. BundledSchedule.Value.Select(e => new WefaxScheduleEntry { Station = e.Station, FrequencyKhz = e.FrequencyKhz, UtcTime = e.UtcTime, Title = e.Title })];

    private sealed record ScheduleFile(List<WefaxScheduleEntry> Entries);
}

/// <summary>A scheduled WEFAX broadcast: every day at <see cref="UtcTime"/> ("HH:mm").</summary>
public sealed class WefaxScheduleEntry
{
    public string Station { get; set; } = "";

    public double FrequencyKhz { get; set; }

    public string UtcTime { get; set; } = "00:00";

    public string Title { get; set; } = "";
}

/// <summary>2G ALE decoding.</summary>
public sealed class AleSettings
{
    /// <summary>
    /// Known ALE channels, USB dial in kHz: the amateur HFN and HFL nets (hflink.com) and the utility
    /// nets of the bundled frequency list (see the sources in <c>Data/frequencies.json</c>).
    /// </summary>
    public static readonly IReadOnlyList<double> DefaultChannelsKhz =
    [
        // Amateur HFN and HFL
        3596, 3791, 5357, 5371.5, 7102, 7185, 10145.5, 14109, 14346,
        18106, 18117.5, 21096, 21432.5, 24926, 24932, 28146, 28312.5,

        // USAF HFGCS ALE
        3137, 4721, 5708, 6721, 9025, 11226, 13215, 15043, 18003, 23337,

        // COTHEN (CBP/USCG)
        3369, 3428, 5732, 5909.5, 7527, 8912, 9982, 10242, 11494, 12222, 13312, 13907, 14582, 15867, 18594, 20890, 23214, 24838.5,

        // USCG TISCOM
        3053, 4730, 6709, 8980, 9034, 11196, 13221, 15082, 17988, 20135.5, 23072.6,

        // FEMA FNARS (active channels)
        2685, 3341, 4603, 7348, 9462, 10194, 10358, 10588, 10928, 11035, 12116, 12216, 13446, 14450, 14776, 14885, 15708, 19969, 21866,

        // SHARES (active channels)
        4458, 4490, 4618, 4990, 5429, 5760, 6765, 6845, 7403.5, 7554.5, 7791, 7991, 9106, 11426.5, 14396.5, 14928.5, 17458.5,
    ];

    public bool Enabled { get; set; } = true;

    /// <summary>ALE channels (USB dial, kHz); those inside the receiver's band are decoded.</summary>
    public List<double> ChannelsKhz { get; set; } = [.. DefaultChannelsKhz];
}

/// <summary>SELCAL page: aviation voice channels watched for selective calls.</summary>
public sealed class SelcalSettings
{
    /// <summary>
    /// Every HF voice channel the ITU Radio Regulations allot to the Major World Air Route Areas
    /// (Appendix 27, No. 27/213), USB dial in kHz: where oceanic and long-haul traffic is called.
    /// The same channels, named by area, are in <c>Data/frequencies.json</c>.
    /// </summary>
    public static readonly IReadOnlyList<double> DefaultChannelsKhz =
    [
        2851, 2854, 2869, 2872, 2878, 2887, 2889, 2932, 2935, 2944, 2962, 2971,
        2992, 2998, 3004, 3016, 3019, 3413, 3419, 3425, 3452, 3455, 3467, 3470,
        3473, 3476, 3479, 3485, 3491, 4657, 4666, 4669, 4675, 4678, 5493, 5520,
        5526, 5547, 5550, 5559, 5565, 5574, 5598, 5616, 5628, 5634, 5643, 5646,
        5649, 5652, 5655, 5658, 5661, 5664, 5667, 5670, 6532, 6535, 6556, 6559,
        6562, 6571, 6574, 6577, 6586, 6592, 6598, 6622, 6625, 6628, 6631, 6649,
        6655, 6661, 6673, 8825, 8831, 8843, 8846, 8855, 8861, 8864, 8867, 8879,
        8891, 8894, 8897, 8903, 8906, 8918, 8942, 8951, 10018, 10024, 10042, 10048,
        10057, 10066, 10081, 10084, 10096, 11279, 11282, 11291, 11300, 11309, 11327, 11330,
        11336, 11360, 11375, 11384, 11387, 11396, 13273, 13288, 13291, 13294, 13297, 13300,
        13303, 13306, 13309, 13312, 13315, 13318, 13357, 17904, 17907, 17946, 17955, 17958,
        17961,
    ];

    public bool Enabled { get; set; } = true;

    /// <summary>Voice channels (published USB dial, kHz); those inside the receiver's band are decoded.</summary>
    public List<double> ChannelsKhz { get; set; } = [.. DefaultChannelsKhz];
}

/// <summary>Last-used signal source choices.</summary>
public sealed class ReceiverSettings
{
    /// <summary>Receiver latitude, degrees (north positive); null when not set. Names NAVTEX senders.</summary>
    public double? Latitude { get; set; }

    /// <summary>Receiver longitude, degrees (east positive); null when not set.</summary>
    public double? Longitude { get; set; }

    /// <summary>FlexRadio address (IP or host name) last connected to.</summary>
    public string? FlexHost { get; set; }

    /// <summary>DAX IQ channel, 1–4.</summary>
    public int FlexDaxIqChannel { get; set; } = 1;

    /// <summary>DAX IQ rate to ask the radio for, samples per second (24000, 48000, 96000 or 192000).</summary>
    public int FlexDaxIqRate { get; set; } = 192_000;

    /// <summary>DAX audio channel last used, 1–8.</summary>
    public int FlexDaxAudioChannel { get; set; } = 1;

    /// <summary>Folder for I/Q recordings; null means the default under the data folder.</summary>
    public string? RecordingFolder { get; set; }

    /// <summary>Airspy HF+ serial number last used (hex); null means the first one found.</summary>
    public string? AirspySerial { get; set; }

    /// <summary>Airspy HF+ sample rate, samples per second.</summary>
    public int AirspySampleRate { get; set; } = 768_000;

    /// <summary>Airspy HF+ centre frequency, Hz.</summary>
    public double AirspyCenterHz { get; set; } = 10_000_000;

    /// <summary>Airspy HF+ AGC on.</summary>
    public bool AirspyAgc { get; set; } = true;

    /// <summary>Airspy HF+ attenuator with AGC off, dB (0–48, 6 dB steps).</summary>
    public int AirspyAttenuationDb { get; set; }

    /// <summary>Airspy HF+ LNA on.</summary>
    public bool AirspyLna { get; set; }

    /// <summary>SDRplay RSP serial number last used; null means the first one found.</summary>
    public string? SdrplaySerial { get; set; }

    /// <summary>SDRplay output sample rate, samples per second (2000000, 1000000, 500000 or 250000).</summary>
    public int SdrplaySampleRate { get; set; } = 1_000_000;

    /// <summary>SDRplay centre frequency, Hz.</summary>
    public double SdrplayCenterHz { get; set; } = 10_000_000;

    /// <summary>SDRplay antenna input: Default, A, B, C or HiZ.</summary>
    public string? SdrplayAntenna { get; set; }

    /// <summary>SDRplay IF AGC on.</summary>
    public bool SdrplayAgc { get; set; } = true;

    /// <summary>SDRplay IF gain reduction, dB (20–59).</summary>
    public int SdrplayGainReductionDb { get; set; } = 40;

    /// <summary>SDRplay LNA state (0 = most gain).</summary>
    public int SdrplayLnaState { get; set; }

    /// <summary>KiwiSDR address last used ("host" or "host:port"). The password is never saved.</summary>
    public string? KiwiAddress { get; set; }

    /// <summary>KiwiSDR centre frequency, Hz.</summary>
    public double KiwiCenterHz { get; set; } = 10_000_000;

    /// <summary>KiwiSDR AGC on.</summary>
    public bool KiwiAgc { get; set; } = true;

    /// <summary>KiwiSDR manual gain with AGC off, dB.</summary>
    public int KiwiManualGainDb { get; set; } = 50;

    /// <summary>SpyServer address last used ("host:5555" or "sdr://host:5555").</summary>
    public string? SpyServerAddress { get; set; }

    /// <summary>SpyServer centre frequency, Hz.</summary>
    public double SpyServerCenterHz { get; set; } = 10_000_000;

    /// <summary>The widest SpyServer I/Q rate wanted, samples per second; 0 for the widest the server allows.</summary>
    public int SpyServerMaxSampleRate { get; set; }

    /// <summary>SpyServer gain step to set when in control; −1 leaves the server's gain alone.</summary>
    public int SpyServerGainIndex { get; set; } = -1;

    /// <summary>SoapySDR device arguments last used ("driver=rtlsdr,serial=…").</summary>
    public string? SoapyArgs { get; set; }

    /// <summary>SoapySDR device label last used.</summary>
    public string? SoapyLabel { get; set; }

    /// <summary>SoapySDR sample rate, samples per second.</summary>
    public int SoapySampleRate { get; set; } = 1_024_000;

    /// <summary>SoapySDR centre frequency, Hz.</summary>
    public double SoapyCenterHz { get; set; } = 10_000_000;

    /// <summary>SoapySDR antenna, or null for the driver's default.</summary>
    public string? SoapyAntenna { get; set; }

    /// <summary>SoapySDR driver settings, "key=value,key=value".</summary>
    public string? SoapySettings { get; set; }

    /// <summary>SoapySDR automatic gain on.</summary>
    public bool SoapyAutomaticGain { get; set; } = true;

    /// <summary>SoapySDR gain with automatic gain off, dB.</summary>
    public int SoapyGainDb { get; set; } = 30;

    /// <summary>RTL-SDR serial number last used, or null to go by <see cref="RtlSdrIndex"/>.</summary>
    public string? RtlSdrSerial { get; set; }

    /// <summary>RTL-SDR place in the device list last used (0: the first).</summary>
    public int RtlSdrIndex { get; set; }

    /// <summary>RTL-SDR sample rate, samples per second.</summary>
    public int RtlSdrSampleRate { get; set; } = 1_024_000;

    /// <summary>RTL-SDR centre frequency, Hz.</summary>
    public double RtlSdrCenterHz { get; set; } = 10_000_000;

    /// <summary>RTL-SDR HF mode: Auto, Off, DirectQ or DirectI.</summary>
    public string RtlSdrHfMode { get; set; } = "Auto";

    /// <summary>RTL-SDR crystal correction, ppm.</summary>
    public int RtlSdrPpm { get; set; }

    /// <summary>RTL-SDR bias-T (antenna power) on.</summary>
    public bool RtlSdrBiasTee { get; set; }

    /// <summary>RTL-SDR AGC on.</summary>
    public bool RtlSdrAgc { get; set; } = true;

    /// <summary>RTL-SDR tuner gain with AGC off, dB.</summary>
    public int RtlSdrGainDb { get; set; } = 30;

    /// <summary>HackRF serial number last used; null means the first one found.</summary>
    public string? HackrfSerial { get; set; }

    /// <summary>Board name of that HackRF as last listed ("HackRF One", "HackRF Pro"); null when not known.</summary>
    public string? HackrfBoard { get; set; }

    /// <summary>HackRF sample rate, samples per second.</summary>
    public int HackrfSampleRate { get; set; } = 2_000_000;

    /// <summary>HackRF centre frequency, Hz.</summary>
    public double HackrfCenterHz { get; set; } = 10_000_000;

    /// <summary>HackRF IF (LNA) gain, dB: 0–40 in 8 dB steps.</summary>
    public int HackrfLnaDb { get; set; } = 16;

    /// <summary>HackRF baseband (VGA) gain, dB: 0–62 in 2 dB steps.</summary>
    public int HackrfVgaDb { get; set; } = 24;

    /// <summary>HackRF RF amplifier on.</summary>
    public bool HackrfAmp { get; set; }

    /// <summary>bladeRF serial number last used; null means the first one found.</summary>
    public string? BladerfSerial { get; set; }

    /// <summary>bladeRF sample rate, samples per second.</summary>
    public int BladerfSampleRate { get; set; } = 1_000_000;

    /// <summary>bladeRF centre frequency, Hz.</summary>
    public double BladerfCenterHz { get; set; } = 144_390_000;

    /// <summary>bladeRF AGC on.</summary>
    public bool BladerfAgc { get; set; } = true;

    /// <summary>bladeRF gain with AGC off, dB.</summary>
    public int BladerfGainDb { get; set; } = 30;

    /// <summary>bladeRF 1 with the XB-200 transverter fitted.</summary>
    public bool BladerfXb200 { get; set; }

    /// <summary>OpenHPSDR radio address last used ("192.168.1.30").</summary>
    public string? OpenHpsdrAddress { get; set; }

    /// <summary>OpenHPSDR sample rate, samples per second: 48 to 384 kHz (Protocol 1), up to 1536 kHz (Protocol 2).</summary>
    public int OpenHpsdrSampleRate { get; set; } = 192_000;

    /// <summary>OpenHPSDR receiver frequencies, kHz, one receiver each ("7074, 14074").</summary>
    public string OpenHpsdrFrequenciesKhz { get; set; } = "7074, 14074";

    /// <summary>Hermes-Lite 2 LNA gain, dB (−12 to +48).</summary>
    public int OpenHpsdrLnaDb { get; set; } = 20;

    /// <summary>Hermes / ANAN step attenuator, dB (0–31).</summary>
    public int OpenHpsdrAttenuationDb { get; set; }

    /// <summary>Sound card endpoint id last used, or null for the default recording device.</summary>
    public string? SoundCardId { get; set; }

    /// <summary>Sound card name last used.</summary>
    public string? SoundCardName { get; set; }

    /// <summary>Sound card channels: Left, Right, Mix (audio) or IQ, IQSwapped.</summary>
    public string SoundCardMode { get; set; } = "Left";

    /// <summary>Sound card frequency, Hz: the USB dial for audio, the centre for I/Q.</summary>
    public double SoundCardFrequencyHz { get; set; } = 10_000_000;

    /// <summary>Hamlib rigctld for the sound card's radio ("localhost:4532"), or null for no CAT control.</summary>
    public string? SoundCardCat { get; set; }

    /// <summary>Sound card CAT: None, Rigctld, Kenwood or Icom; null (older settings) means rigctld when <see cref="SoundCardCat"/> is set.</summary>
    public string? SoundCardCatKind { get; set; }

    /// <summary>Serial port for Kenwood or Icom CAT ("COM5").</summary>
    public string? SoundCardCatPort { get; set; }

    /// <summary>Serial speed for Kenwood or Icom CAT, as set in the radio's menu.</summary>
    public int SoundCardCatBaud { get; set; } = 9600;

    /// <summary>Icom CAT: the radio's CI-V address in hex ("A2" for an IC-9700).</summary>
    public string? SoundCardCivAddress { get; set; }
}
