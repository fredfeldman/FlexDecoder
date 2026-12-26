using System.IO;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Services;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.AcarsVhf;
using FlexDecoder.Modes.Paging;
using FlexDecoder.Modes.Dmr;
using FlexDecoder.Modes.Ais;
using FlexDecoder.Modes.Beacon406;
using FlexDecoder.Modes.Radiosonde;
using FlexDecoder.Modes.Aprs;
using FlexDecoder.Modes.Atsc3;
using FlexDecoder.Modes.Vdl2;
using FlexDecoder.Modes.DStar;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Ft8;
using FlexDecoder.Modes.Psk;
using FlexDecoder.Modes.Tones.Cw;
using FlexDecoder.Modes.Wspr;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Modes.Wefax;

namespace FlexDecoder.ViewModels;

/// <summary>A choice in the region list; a null region means "from Windows".</summary>
public sealed record RegionOption(RadioRegion? Region, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly ThemeService _themeService;
    private AppTheme _selectedTheme;

    private readonly MessageService _messages;
    private int _retentionDays;

    private readonly HfdlDecoderMode _hfdl;
    private readonly NavtexDecoderMode _navtex;
    private readonly DscDecoderMode _dsc;
    private readonly WefaxDecoderMode _wefax;
    private readonly PskDecoderMode _psk;
    private readonly CwDecoderMode _cw;
    private readonly Ft8DecoderMode _ft8;
    private readonly Ft4DecoderMode _ft4;
    private readonly WsprDecoderMode _wspr;
    private readonly SitorBDecoderMode _sitorB;
    private readonly AprsDecoderMode _aprs;
    private readonly AisDecoderMode _ais;
    private readonly Beacon406DecoderMode _beacon406;
    private readonly RadiosondeDecoderMode _radiosonde;
    private readonly VhfDscDecoderMode _vhfDsc;
    private readonly AcarsVhfDecoderMode _acarsVhf;
    private readonly PocsagDecoderMode _pocsag;
    private readonly DmrDecoderMode _dmr;
    private readonly SameDecoderMode _same;
    private readonly DStarDecoderMode _dstar;
    private readonly Vdl2DecoderMode _vdl2;
    private readonly Atsc3DecoderMode _atsc3;
    private readonly IReadOnlyList<IAutoChannelMode> _autoChannelModes;

    public SettingsViewModel(ISettingsService settings, ThemeService themeService, MessageService messages,
        HfdlDecoderMode hfdl, NavtexDecoderMode navtex, DscDecoderMode dsc, WefaxDecoderMode wefax, PskDecoderMode psk, CwDecoderMode cw, Ft8DecoderMode ft8, Ft4DecoderMode ft4, WsprDecoderMode wspr,
        SitorBDecoderMode sitorB, AprsDecoderMode aprs, Vdl2DecoderMode vdl2, AisDecoderMode ais, Beacon406DecoderMode beacon406, RadiosondeDecoderMode radiosonde, VhfDscDecoderMode vhfDsc, AcarsVhfDecoderMode acarsVhf,
        PocsagDecoderMode pocsag, SameDecoderMode same, DStarDecoderMode dstar, DmrDecoderMode dmr,
        Atsc3DecoderMode atsc3, IEnumerable<IDecoderMode> modes)
    {
        _autoChannelModes = [.. modes.OfType<IAutoChannelMode>()];
        _atsc3 = atsc3;
        _dmr = dmr;
        _dstar = dstar;
        _same = same;
        _pocsag = pocsag;
        _acarsVhf = acarsVhf;
        _vhfDsc = vhfDsc;
        _ais = ais;
        _beacon406 = beacon406;
        _radiosonde = radiosonde;
        _vdl2 = vdl2;
        _aprs = aprs;
        _sitorB = sitorB;
        _wspr = wspr;
        _ft4 = ft4;
        _ft8 = ft8;
        _psk = psk;
        _cw = cw;
        _wefax = wefax;
        _hfdl = hfdl;
        _navtex = navtex;
        _dsc = dsc;
        _settings = settings;
        _themeService = themeService;
        _messages = messages;
        _selectedTheme = settings.Current.Theme;
        _retentionDays = settings.Current.Storage.RetentionDays;
    }

    public IReadOnlyList<int> RetentionChoices { get; } = [0, 1, 7, 30, 90, 365];

    /// <summary>Why the last location entry was refused; empty when it was taken.</summary>
    [ObservableProperty]
    private string _locationError = "";

    /// <summary>Receiver latitude, decimal degrees; empty clears it.</summary>
    public string LatitudeText
    {
        get => Format(_settings.Current.Receiver.Latitude);
        set => SetCoordinate(value, 90, "Latitude", v => _settings.Current.Receiver.Latitude = v);
    }

    /// <summary>Receiver longitude, decimal degrees; empty clears it.</summary>
    public string LongitudeText
    {
        get => Format(_settings.Current.Receiver.Longitude);
        set => SetCoordinate(value, 180, "Longitude", v => _settings.Current.Receiver.Longitude = v);
    }

    private static string Format(double? degrees) =>
        degrees?.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture) ?? "";

    private void SetCoordinate(string text, double limit, string name, Action<double?> set)
    {
        double? value = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            if (!double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                || Math.Abs(parsed) > limit)
            {
                LocationError = $"{name} must be a number of degrees from -{limit} to {limit}.";
                OnPropertyChanged(string.Empty);
                return;
            }

            value = parsed;
        }

        LocationError = "";
        set(value);
        _settings.Save();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Decode every HFDL ground-station frequency a stream covers.</summary>
    public bool HfdlEnabled
    {
        get => _settings.Current.Hfdl.Enabled;
        set => Switch(() => _settings.Current.Hfdl.Enabled = value, _hfdl.ReloadChannels);
    }

    /// <summary>Decode 490, 518 and 4209.5 kHz NAVTEX wherever a stream covers them.</summary>
    public bool NavtexEnabled
    {
        get => _settings.Current.Navtex.Enabled;
        set => Switch(() => _settings.Current.Navtex.Enabled = value, _navtex.ReloadChannels);
    }

    /// <summary>Decode the SITOR-B frequencies in the frequency database wherever a stream covers them.</summary>
    public bool SitorBEnabled
    {
        get => _settings.Current.SitorB.Enabled;
        set => Switch(() => _settings.Current.SitorB.Enabled = value, _sitorB.ReloadChannels);
    }

    /// <summary>Decode the MF/HF DSC frequencies wherever a stream covers them.</summary>
    public bool DscEnabled
    {
        get => _settings.Current.Dsc.Enabled;
        set => Switch(() => _settings.Current.Dsc.Enabled = value, _dsc.ReloadChannels);
    }

    /// <summary>Decode VHF DSC on channel 70 wherever a stream covers it.</summary>
    public bool VhfDscEnabled
    {
        get => _settings.Current.Dsc.VhfEnabled;
        set => Switch(() => _settings.Current.Dsc.VhfEnabled = value, _vhfDsc.ReloadChannels);
    }

    /// <summary>Decode NOAA Weather Radio SAME alerts wherever a stream covers the NWR channels.</summary>
    public bool SameEnabled
    {
        get => _settings.Current.Same.Enabled;
        set => Switch(() => _settings.Current.Same.Enabled = value, _same.ReloadChannels);
    }

    /// <summary>Decode D-STAR on the frequencies bookmarked with the mode "dstar".</summary>
    public bool DStarEnabled
    {
        get => _settings.Current.DStar.Enabled;
        set => Switch(() => _settings.Current.DStar.Enabled = value, _dstar.ReloadChannels);
    }

    /// <summary>Decode the WEFAX stations in the frequency database wherever a stream covers them.</summary>
    public bool WefaxEnabled
    {
        get => _settings.Current.Wefax.Enabled;
        set => Switch(() => _settings.Current.Wefax.Enabled = value, _wefax.ReloadChannels);
    }

    /// <summary>Decode the amateur PSK watch frequencies wherever a stream covers them.</summary>
    public bool PskEnabled
    {
        get => _settings.Current.Psk.Enabled;
        set => Switch(() => _settings.Current.Psk.Enabled = value, _psk.ReloadChannels);
    }

    /// <summary>Decode the CW calling and beacon frequencies wherever a stream covers them.</summary>
    public bool CwEnabled
    {
        get => _settings.Current.Cw.Enabled;
        set => Switch(() => _settings.Current.Cw.Enabled = value, _cw.ReloadChannels);
    }

    /// <summary>Decode the amateur FT8 frequencies wherever a stream covers them.</summary>
    public bool Ft8Enabled
    {
        get => _settings.Current.Ft8.Enabled;
        set => Switch(() => _settings.Current.Ft8.Enabled = value, _ft8.ReloadChannels);
    }

    /// <summary>Decode the amateur FT4 frequencies wherever a stream covers them.</summary>
    public bool Ft4Enabled
    {
        get => _settings.Current.Ft4.Enabled;
        set => Switch(() => _settings.Current.Ft4.Enabled = value, _ft4.ReloadChannels);
    }

    /// <summary>Decode the amateur WSPR frequencies wherever a stream covers them.</summary>
    public bool WsprEnabled
    {
        get => _settings.Current.Wspr.Enabled;
        set => Switch(() => _settings.Current.Wspr.Enabled = value, _wspr.ReloadChannels);
    }

    /// <summary>Decode the APRS frequencies wherever a stream covers them.</summary>
    public bool AprsEnabled
    {
        get => _settings.Current.Aprs.Enabled;
        set => Switch(() => _settings.Current.Aprs.Enabled = value, _aprs.ReloadChannels);
    }

    /// <summary>Decode the AIS channels wherever a stream covers them.</summary>
    public bool AisEnabled
    {
        get => _settings.Current.Ais.Enabled;
        set => Switch(() => _settings.Current.Ais.Enabled = value, _ais.ReloadChannels);
    }

    /// <summary>Decode the 406 MHz distress beacon band wherever a stream covers it.</summary>
    public bool Beacon406Enabled
    {
        get => _settings.Current.Beacon406.Enabled;
        set => Switch(() => _settings.Current.Beacon406.Enabled = value, _beacon406.ReloadChannels);
    }

    /// <summary>Search 400 to 406 MHz for RS41 radiosondes wherever a stream covers it.</summary>
    public bool RadiosondeEnabled
    {
        get => _settings.Current.Radiosonde.Enabled;
        set => Switch(() => _settings.Current.Radiosonde.Enabled = value, _radiosonde.ReloadChannels);
    }

    /// <summary>Play a sound when a beacon's distress alert is first heard.</summary>
    public bool Beacon406AlertSound
    {
        get => _settings.Current.Beacon406.AlertSound;
        set => Switch(() => _settings.Current.Beacon406.AlertSound = value, () => { });
    }

    /// <summary>Decode the VDL2 frequencies wherever a stream covers them.</summary>
    public bool Vdl2Enabled
    {
        get => _settings.Current.Vdl2.Enabled;
        set => Switch(() => _settings.Current.Vdl2.Enabled = value, _vdl2.ReloadChannels);
    }

    /// <summary>Decode the VHF ACARS frequencies in the frequency database wherever a stream covers them.</summary>
    public bool AcarsVhfEnabled
    {
        get => _settings.Current.AcarsVhf.Enabled;
        set => Switch(() => _settings.Current.AcarsVhf.Enabled = value, _acarsVhf.ReloadChannels);
    }

    /// <summary>Decode the POCSAG pager frequencies in the frequency database wherever a stream covers them.</summary>
    public bool PocsagEnabled
    {
        get => _settings.Current.Pocsag.Enabled;
        set => Switch(() => _settings.Current.Pocsag.Enabled = value, _pocsag.ReloadChannels);
    }

    /// <summary>Decode the DMR frequencies in the frequency database wherever a stream covers them.</summary>
    public bool DmrEnabled
    {
        get => _settings.Current.Dmr.Enabled;
        set => Switch(() => _settings.Current.Dmr.Enabled = value, _dmr.ReloadChannels);
    }

    /// <summary>Open a decoder on each DMR Tier III traffic channel a control channel grants, for the call.</summary>
    public bool DmrFollowTraffic
    {
        get => _settings.Current.Dmr.FollowTrafficChannels;
        set => Switch(() => _settings.Current.Dmr.FollowTrafficChannels = value, _dmr.ReloadChannels);
    }

    /// <summary>The DMR Tier III channel plan, "LPCN = MHz" per line.</summary>
    public string DmrChannelPlan
    {
        get => _settings.Current.Dmr.ChannelPlan;
        set => Switch(() => _settings.Current.Dmr.ChannelPlan = value ?? "", _dmr.ReloadChannels);
    }

    /// <summary>Lines of the channel plan that could not be read.</summary>
    public string DmrChannelPlanErrors => _dmr.Plan.Errors.Count == 0 ? "" : "Not understood: " + string.Join(", ", _dmr.Plan.Errors);

    /// <summary>Decode the ATSC 3.0 TV channels bookmarked in the frequency list wherever a stream covers them.</summary>
    public bool Atsc3Enabled
    {
        get => _settings.Current.Atsc3.Enabled;
        set => Switch(() => _settings.Current.Atsc3.Enabled = value, _atsc3.ReloadChannels);
    }

    private void Switch(Action set, Action reload)
    {
        set();
        _settings.Save();
        reload();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Days of message history kept; 0 keeps everything.</summary>
    public int RetentionDays
    {
        get => _retentionDays;
        set
        {
            if (!SetProperty(ref _retentionDays, value))
            {
                return;
            }

            // Only saved here: the messages go at the next clean-up (startup and daily), or now if the
            // user presses Delete now. Deleting from the setter lost history at each arrow-key step.
            _settings.Current.Storage.RetentionDays = value;
            _settings.Save();
            _ = CountExpiredAsync(value);
        }
    }

    private int _retentionCheck;

    /// <summary>What lowering the retention will delete, or the result of Delete now; empty when nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRetentionNote))]
    private string _retentionNote = string.Empty;

    public bool HasRetentionNote => RetentionNote.Length > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteExpiredCommand))]
    private long _expiredCount;

    private async Task CountExpiredAsync(int days)
    {
        var check = ++_retentionCheck;
        ExpiredCount = 0;
        RetentionNote = string.Empty;
        long count;
        try
        {
            count = await Task.Run(() => _messages.CountOlderThan(days));
        }
        catch (Exception ex)
        {
            if (check == _retentionCheck)
            {
                RetentionNote = $"Could not count the old messages: {ex.Message}";
            }

            return;
        }

        if (check != _retentionCheck || count == 0)
        {
            return;
        }

        ExpiredCount = count;
        RetentionNote = $"{count:N0} {(count == 1 ? "message is" : "messages are")} older than {days} {(days == 1 ? "day" : "days")}. "
                        + "They will be deleted at the next start or daily clean-up, or press Delete now.";
    }

    private bool CanDeleteExpired() => ExpiredCount > 0;

    [RelayCommand(CanExecute = nameof(CanDeleteExpired))]
    private async Task DeleteExpiredAsync()
    {
        ++_retentionCheck;
        ExpiredCount = 0;
        RetentionNote = "Deleting old messages…";
        var deleted = await Task.Run(_messages.ApplyRetention);
        RetentionNote = $"Deleted {deleted:N0} {(deleted == 1 ? "message" : "messages")}.";
    }

    public string DatabasePath => _messages.DatabasePath;

    public IReadOnlyList<AppTheme> Themes { get; } = Enum.GetValues<AppTheme>();

    /// <summary>"Automatic" (from Windows), then every region.</summary>
    public IReadOnlyList<RegionOption> Regions { get; } =
    [
        new(null, $"Automatic ({RadioRegions.Name(RadioRegions.FromWindows)}, from Windows)"),
        .. Enum.GetValues<RadioRegion>().Select(r => new RegionOption(r, RadioRegions.Name(r))),
    ];

    /// <summary>The region whose channels are decoded automatically; a change reloads every mode's channels.</summary>
    public RegionOption SelectedRegion
    {
        get => Regions.First(o => o.Region == _settings.Current.Region);
        set
        {
            if (value is null || value.Region == _settings.Current.Region)
            {
                return;
            }

            Switch(() => _settings.Current.Region = value.Region, () =>
            {
                foreach (var mode in _autoChannelModes)
                {
                    mode.ReloadChannels();
                }
            });
        }
    }

    public AppTheme SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (!SetProperty(ref _selectedTheme, value))
            {
                return;
            }

            _settings.Current.Theme = value;
            _settings.Save();
            _themeService.Apply(value);
        }
    }

    public string DataFolder => AppPaths.Root;

    public string LogFolder => AppPaths.LogDirectory;

    public string Version => AppPaths.DisplayVersion;

    [RelayCommand]
    private static void OpenDataFolder() => OpenFolder(AppPaths.Root);

    [RelayCommand]
    private static void OpenLogFolder() => OpenFolder(AppPaths.LogDirectory);

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }
}
