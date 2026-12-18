using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Ale;

namespace FlexDecoder.ViewModels;

/// <summary>One row in the ALE call list.</summary>
public sealed record AleCallRow(
    DateTimeOffset Time,
    double ChannelKhz,
    string Network,
    string Kind,
    string From,
    string To,
    string Text,
    int Words,
    int Votes)
{
    public string TimeText => Time.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public string ChannelText => ChannelKhz.ToString("0.###", CultureInfo.InvariantCulture);
}

public sealed partial class AleViewModel : ObservableObject
{
    private const int MaxRows = 500;

    private readonly AleDecoderMode _ale;
    private readonly DecoderEngine _engine;
    private readonly ISettingsService _settings;
    private readonly IFrequencyDatabase _frequencies;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _timer;

    public AleViewModel(AleDecoderMode ale, DecoderEngine engine, ISettingsService settings, IFrequencyDatabase frequencies)
    {
        _ale = ale;
        _frequencies = frequencies;
        _engine = engine;
        _settings = settings;
        _channelsText = FormatChannels(settings.Current.Ale.ChannelsKhz);
        _enabled = settings.Current.Ale.Enabled;

        _ale.CallDecoded += (_, r) => _dispatcher.InvokeAsync(() => Add(r));
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshStatus(), _dispatcher);
        _timer.Start();
        RefreshStatus();
    }

    public ObservableCollection<AleCallRow> Calls { get; } = [];

    [ObservableProperty]
    private string _channelsText;

    [ObservableProperty]
    private string _channelsError = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _enabled;

    public bool IsListEmpty => Calls.Count == 0;

    partial void OnEnabledChanged(bool value)
    {
        _settings.Current.Ale.Enabled = value;
        _settings.Save();
        _ale.ReloadChannels();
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

        if (parsed.Count == 0)
        {
            ChannelsError = "Enter at least one channel, or turn ALE decoding off.";
            return;
        }

        ChannelsError = "";
        _settings.Current.Ale.ChannelsKhz = [.. parsed.Distinct().Order()];
        _settings.Save();
        ChannelsText = FormatChannels(_settings.Current.Ale.ChannelsKhz);
        _ale.ReloadChannels();
    }

    [RelayCommand]
    private void ResetChannels()
    {
        ChannelsText = FormatChannels(AleSettings.DefaultChannelsKhz);
        SaveChannels();
    }

    [RelayCommand]
    private void Clear()
    {
        Calls.Clear();
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void Add(AleReception r)
    {
        var call = r.Call;
        Calls.Insert(0, new AleCallRow(
            r.Time,
            r.ChannelKhz,
            NetworkOf(r.ChannelKhz),
            AleDecoderMode.KindText(call),
            call.From ?? "",
            string.Join(", ", call.To),
            call.Text,
            call.Words.Count,
            call.WorstUnanimous));
        while (Calls.Count > MaxRows)
        {
            Calls.RemoveAt(Calls.Count - 1);
        }

        OnPropertyChanged(nameof(IsListEmpty));
    }

    /// <summary>
    /// The network a channel belongs to, from the frequency list's ALE entries (bundled nets and
    /// bookmarks) within 0.5 kHz; empty when the channel is not listed there.
    /// </summary>
    private string NetworkOf(double channelKhz) =>
        _frequencies.All
            .Where(f => f.ModeId == AleDecoderMode.ModeId && Math.Abs(f.FrequencyHz - (channelKhz * 1e3)) < 500)
            .MinBy(f => Math.Abs(f.FrequencyHz - (channelKhz * 1e3)))?.Name ?? "";

    private void RefreshStatus()
    {
        var channels = _engine.GetChannelStatuses().Where(c => c.ModeId == AleDecoderMode.ModeId).ToList();
        var running = channels.Where(c => c.State == ChannelState.Running).ToList();
        if (!Enabled && channels.Count == 0)
        {
            Status = "ALE decoding is off.";
        }
        else if (channels.FirstOrDefault(c => c.State == ChannelState.Failed) is { } failed)
        {
            Status = $"ALE on {failed.FrequencyHz / 1e3:0.###} kHz failed: {failed.Error}";
        }
        else if (running.Count > 0)
        {
            Status = $"Decoding {FormatChannels(running.Select(c => c.FrequencyHz / 1e3))} kHz · {running.Sum(c => c.Stats.Found):N0} words · {running.Sum(c => c.Stats.Decoded):N0} calls";
        }
        else
        {
            Status = "No ALE channel is inside a running stream. Start a stream on a panadapter covering one, e.g. 14109 kHz.";
        }
    }

    private static string FormatChannels(IEnumerable<double> khz) =>
        string.Join(", ", khz.Select(k => k.ToString("0.###", CultureInfo.InvariantCulture)));
}
