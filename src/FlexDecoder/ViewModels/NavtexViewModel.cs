using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Fsk;

namespace FlexDecoder.ViewModels;

/// <summary>One NAVTEX message in the list.</summary>
public sealed class NavtexRow(NavtexReception r, bool duplicate)
{
    public NavtexReception Reception { get; } = r;

    public string TimeText => Reception.Time.UtcDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string FrequencyText => Reception.FrequencyKhz.ToString("0.#", CultureInfo.InvariantCulture);

    public string Id => Reception.Message.Id;

    public string Subject => Reception.Message.SubjectName;

    public string ErrorText => Reception.Message.CharacterErrorRate.ToString("P1", CultureInfo.InvariantCulture);

    public string State => !Reception.Message.Complete ? "Incomplete" : duplicate ? "Repeat" : "";

    public bool Duplicate { get; } = duplicate;

    public string FirstLine => Reception.Message.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";

    public string Text => Reception.Message.Text;
}

/// <summary>One transmitter (B1 letter on a frequency) in the station list.</summary>
public sealed partial class NavtexStationRow(string key) : ObservableObject
{
    public string Key { get; } = key;

    [ObservableProperty]
    private int _messages;

    [ObservableProperty]
    private string _lastHeard = "";
}

public sealed partial class NavtexViewModel : ObservableObject
{
    private const int MaxRows = 1000;

    private readonly DecoderEngine _engine;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly HashSet<string> _seen = [];
    private readonly List<NavtexRow> _all = [];

    public NavtexViewModel(NavtexDecoderMode navtex, DecoderEngine engine)
    {
        _engine = engine;
        navtex.MessageDecoded += (_, r) => _dispatcher.InvokeAsync(() => Add(r));
        new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshStatus(), _dispatcher).Start();
        RefreshStatus();
    }

    public ObservableCollection<NavtexRow> Messages { get; } = [];

    public ObservableCollection<NavtexStationRow> Stations { get; } = [];

    [ObservableProperty]
    private NavtexRow? _selected;

    [ObservableProperty]
    private string _status = "";

    /// <summary>Hide repeats of a message already received (same B1B2B3B4; serial 00 is never a repeat).</summary>
    [ObservableProperty]
    private bool _hideRepeats = true;

    public bool IsListEmpty => Messages.Count == 0;

    partial void OnHideRepeatsChanged(bool value) => Rebuild();

    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        _seen.Clear();
        Messages.Clear();
        Stations.Clear();
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void Add(NavtexReception r)
    {
        var m = r.Message;
        var key = $"{r.FrequencyKhz:0.#}/{m.Id}";
        var duplicate = m.Complete && m.Serial != 0 && !_seen.Add(key);
        var row = new NavtexRow(r, duplicate);
        _all.Insert(0, row);
        if (_all.Count > MaxRows)
        {
            _all.RemoveAt(_all.Count - 1);
        }

        if (!(duplicate && HideRepeats))
        {
            Messages.Insert(0, row);
            if (Messages.Count > MaxRows)
            {
                Messages.RemoveAt(Messages.Count - 1);
            }
        }

        var stationKey = r.Sender is { } sender
            ? $"{m.Station} on {r.FrequencyKhz:0.#} kHz: {sender.Label}"
            : $"{m.Station} on {r.FrequencyKhz:0.#} kHz";
        var station = Stations.FirstOrDefault(s => s.Key == stationKey);
        if (station is null)
        {
            station = new NavtexStationRow(stationKey);
            Stations.Add(station);
        }

        station.Messages++;
        station.LastHeard = r.Time.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void Rebuild()
    {
        Messages.Clear();
        foreach (var row in _all.Where(r => !(r.Duplicate && HideRepeats)))
        {
            Messages.Add(row);
        }

        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void RefreshStatus()
    {
        var running = _engine.GetChannelStatuses().Where(c => c.ModeId == NavtexDecoderMode.ModeId && c.State == ChannelState.Running).ToList();
        Status = running.Count == 0
            ? "No NAVTEX frequency (424, 490, 518, 4209.5 kHz) is inside a running stream. Switch NAVTEX in Settings."
            : "Listening on " + string.Join(", ", running.Select(c =>
                $"{c.FrequencyHz / 1e3:0.#} kHz{(c.Stats.Synced ? " (receiving)" : "")}")) + $" · {_all.Count} messages";
    }
}
