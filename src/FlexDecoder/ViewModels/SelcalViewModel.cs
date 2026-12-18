using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Tones;

namespace FlexDecoder.ViewModels;

/// <summary>One row in the SELCAL call list.</summary>
public sealed record SelcalCallRow(
    DateTimeOffset Time,
    double ChannelKhz,
    string Code,
    string System,
    string Tones,
    double OffsetHz,
    double SnrDb,
    int Heard,
    bool Repeat)
{
    public string TimeText => Time.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public string ChannelText => ChannelKhz.ToString("0.###", CultureInfo.InvariantCulture);

    public string OffsetText => OffsetHz.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture);

    public string SnrText => SnrDb.ToString("0", CultureInfo.InvariantCulture);

    public string RepeatText => Repeat ? "repeat" : "";
}

public sealed partial class SelcalViewModel : ObservableObject
{
    private const int MaxRows = 1000;

    private readonly SelcalMode _selcal;
    private readonly DecoderEngine _engine;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, int> _heard = [];

    public SelcalViewModel(SelcalMode selcal, DecoderEngine engine, ISettingsService settings)
    {
        _selcal = selcal;
        _engine = engine;
        _settings = settings;
        _channelsText = FormatChannels(settings.Current.Selcal.ChannelsKhz);
        _enabled = settings.Current.Selcal.Enabled;

        _selcal.CallHeard += (_, r) => _dispatcher.InvokeAsync(() => Add(r));
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshStatus(), _dispatcher);
        _timer.Start();
        RefreshStatus();
    }

    public ObservableCollection<SelcalCallRow> Calls { get; } = [];

    [ObservableProperty]
    private string _channelsText;

    [ObservableProperty]
    private string _channelsError = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private bool _enabled;

    public bool IsListEmpty => Calls.Count == 0;

    partial void OnEnabledChanged(bool value)
    {
        _settings.Current.Selcal.Enabled = value;
        _settings.Save();
        _selcal.ReloadChannels();
        RefreshStatus();
    }

    [RelayCommand]
    private void SaveChannels()
    {
        var parsed = new List<double>();
        foreach (var part in ChannelsText.Split([',', ' ', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var khz) || khz is < 1_500 or > 30_000)
            {
                ChannelsError = $"'{part}' is not a frequency in kHz between 1500 and 30000.";
                return;
            }

            parsed.Add(khz);
        }

        ChannelsError = "";
        _settings.Current.Selcal.ChannelsKhz = [.. parsed.Distinct().Order()];
        _settings.Save();
        ChannelsText = FormatChannels(_settings.Current.Selcal.ChannelsKhz);
        _selcal.ReloadChannels();
        RefreshStatus();
    }

    [RelayCommand]
    private void ResetChannels()
    {
        ChannelsText = FormatChannels(SelcalSettings.DefaultChannelsKhz);
        SaveChannels();
    }

    [RelayCommand]
    private void Clear()
    {
        Calls.Clear();
        _heard.Clear();
        UpdateSummary();
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void Add(SelcalReception r)
    {
        var call = r.Call;
        _heard[call.Code] = _heard.GetValueOrDefault(call.Code) + 1;
        var hz = call.Tones.Select(t => Selcal.FrequenciesHz[t].ToString("0.0", CultureInfo.InvariantCulture)).ToArray();
        Calls.Insert(0, new SelcalCallRow(
            r.Time,
            r.ChannelKhz,
            call.Code,
            Selcal.IsClassic(call.Tones) ? "16-tone" : "SELCAL 32",
            $"{hz[0]} + {hz[1]}, {hz[2]} + {hz[3]} Hz",
            call.MistuneHz,
            call.SnrDb,
            _heard[call.Code],
            r.Repeat));
        while (Calls.Count > MaxRows)
        {
            Calls.RemoveAt(Calls.Count - 1);
        }

        UpdateSummary();
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void UpdateSummary() =>
        Summary = _heard.Count == 0 ? "" : $"{_heard.Values.Sum():N0} calls, {_heard.Count:N0} different codes";

    private void RefreshStatus()
    {
        var channels = _engine.GetChannelStatuses().Where(c => c.ModeId == SelcalMode.ModeId).ToList();
        var running = channels.Where(c => c.State == ChannelState.Running).ToList();
        if (!Enabled && channels.Count == 0)
        {
            Status = "SELCAL decoding is off.";
        }
        else if (channels.FirstOrDefault(c => c.State == ChannelState.Failed) is { } failed)
        {
            Status = $"SELCAL on {failed.FrequencyHz / 1e3:0.###} kHz failed: {failed.Error}";
        }
        else if (running.Count > 0)
        {
            Status = $"Watching {FormatChannels(running.Select(c => c.FrequencyHz / 1e3))} kHz · {running.Sum(c => c.Stats.Decoded):N0} calls";
        }
        else if (Enabled && _settings.Current.Selcal.ChannelsKhz.Count == 0)
        {
            Status = "No channels listed. Add the voice channels to watch, e.g. 8831.";
        }
        else
        {
            Status = "No SELCAL channel is inside a running stream. Start a stream on a panadapter covering one.";
        }
    }

    private static string FormatChannels(IEnumerable<double> khz) =>
        string.Join(", ", khz.Select(k => k.ToString("0.###", CultureInfo.InvariantCulture)));
}
