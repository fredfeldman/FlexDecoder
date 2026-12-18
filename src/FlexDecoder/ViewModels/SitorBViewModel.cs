using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Fsk;

namespace FlexDecoder.ViewModels;

/// <summary>One finished SITOR-B transmission in the list.</summary>
public sealed class SitorTransmissionRow(SitorReception r)
{
    public SitorReception Reception { get; } = r;

    public string TimeText => Reception.Transmission.Start.UtcDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string FrequencyText => Reception.FrequencyKhz.ToString("0.0", CultureInfo.InvariantCulture);

    public string Station => Reception.Station ?? "";

    public string DurationText
    {
        get
        {
            var d = Reception.Transmission.Duration;
            return d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : d.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        }
    }

    public string ErrorText => Reception.Transmission.CharacterErrorRate.ToString("P1", CultureInfo.InvariantCulture);

    public string Notes
    {
        get
        {
            var t = Reception.Transmission;
            var notes = new List<string>();
            if (t.Part > 1 || t.Continues)
            {
                notes.Add($"part {t.Part}{(t.Continues ? ", continues" : "")}");
            }

            if (t.Navtex.Count > 0)
            {
                notes.Add("NAVTEX " + string.Join(" ", t.Navtex.Select(m => m.Id)));
            }

            return string.Join("; ", notes);
        }
    }

    public string FirstLine => Reception.Transmission.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    public string Text => Reception.Transmission.Text.Replace("\r", "");

    public string Header
    {
        get
        {
            var t = Reception.Transmission;
            return $"{Reception.FrequencyKhz:0.0} kHz{(Reception.Station is null ? "" : $" · {Reception.Station}")} · "
                + $"{t.Start.UtcDateTime:yyyy-MM-dd HH:mm:ss}–{t.End.UtcDateTime:HH:mm:ss} UTC · {Reception.ShiftHz:0} Hz{(Reception.Inverted ? " inverted" : "")} · "
                + $"{t.Errors} of {t.Characters} lost ({t.CharacterErrorRate:P1})";
        }
    }
}

/// <summary>A channel printing text right now.</summary>
public sealed partial class SitorLiveRow(string key, double frequencyKhz, string? station) : ObservableObject
{
    /// <summary>Text kept for the live view; older text is in the finished transmission.</summary>
    private const int MaxLiveCharacters = 8000;

    public string Key { get; } = key;

    public string Title { get; } = $"{frequencyKhz:0.0} kHz" + (station is null ? "" : $" · {station}");

    [ObservableProperty]
    private string _text = "";

    [ObservableProperty]
    private string _lastHeard = "";

    public DateTimeOffset LastUpdate { get; private set; }

    public void Append(string text, DateTimeOffset now)
    {
        var all = Text + text.Replace("\r", "");
        Text = all.Length > MaxLiveCharacters ? all[^MaxLiveCharacters..] : all;
        LastUpdate = now;
        LastHeard = now.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    }
}

public sealed partial class SitorBViewModel : ObservableObject
{
    private const int MaxRows = 1000;

    private readonly DecoderEngine _engine;
    private readonly SitorBDecoderMode _mode;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public SitorBViewModel(SitorBDecoderMode mode, DecoderEngine engine)
    {
        _mode = mode;
        _engine = engine;
        mode.TextReceived += (_, u) => _dispatcher.InvokeAsync(() => AddText(u));
        mode.TransmissionEnded += (_, r) => _dispatcher.InvokeAsync(() => AddTransmission(r));
        new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshStatus(), _dispatcher).Start();
        RefreshStatus();
    }

    public ObservableCollection<SitorTransmissionRow> Transmissions { get; } = [];

    public ObservableCollection<SitorLiveRow> Live { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadingHeader), nameof(ReadingText))]
    private SitorTransmissionRow? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadingHeader), nameof(ReadingText))]
    private SitorLiveRow? _selectedLive;

    [ObservableProperty]
    private string _status = "";

    public bool IsListEmpty => Transmissions.Count == 0;

    /// <summary>What the reading pane shows: the chosen transmission, else the chosen live channel.</summary>
    public string ReadingHeader => Selected?.Header ?? (SelectedLive is { } live ? $"{live.Title} · receiving" : "");

    public string ReadingText => Selected?.Text ?? SelectedLive?.Text ?? "Select a transmission, or a channel that is receiving, to read it.";

    partial void OnSelectedChanged(SitorTransmissionRow? value)
    {
        if (value is not null)
        {
            SelectedLive = null;
        }
    }

    partial void OnSelectedLiveChanged(SitorLiveRow? value)
    {
        if (value is not null)
        {
            Selected = null;
        }
    }

    [RelayCommand]
    private void Clear()
    {
        Selected = null;
        Transmissions.Clear();
        OnPropertyChanged(nameof(IsListEmpty));
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (_mode.TextFolder is not { } folder)
        {
            return;
        }

        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void AddText(SitorTextUpdate u)
    {
        var key = $"{u.Source}/{u.FrequencyKhz:0.0}";
        var row = Live.FirstOrDefault(l => l.Key == key);
        if (row is null)
        {
            row = new SitorLiveRow(key, u.FrequencyKhz, _mode.StationAt(u.FrequencyKhz * 1e3));
            Live.Add(row);
        }

        row.Append(u.Text, DateTimeOffset.UtcNow);
        if (ReferenceEquals(row, SelectedLive))
        {
            OnPropertyChanged(nameof(ReadingText));
        }
    }

    private void AddTransmission(SitorReception r)
    {
        var row = new SitorTransmissionRow(r);
        Transmissions.Insert(0, row);
        if (Transmissions.Count > MaxRows)
        {
            Transmissions.RemoveAt(Transmissions.Count - 1);
        }

        // The live text of a transmission that ended is now in the list.
        var key = $"{r.Source}/{r.FrequencyKhz:0.0}";
        if (!r.Transmission.Continues && Live.FirstOrDefault(l => l.Key == key) is { } live)
        {
            if (ReferenceEquals(live, SelectedLive))
            {
                Selected = row;
            }

            Live.Remove(live);
        }

        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void RefreshStatus()
    {
        var running = _engine.GetChannelStatuses().Where(c => c.ModeId == SitorBDecoderMode.ModeId && c.State == ChannelState.Running).ToList();
        Status = running.Count == 0
            ? "No SITOR-B channel is inside a running stream. Bookmark a station as SITOR-B on the Spectrum page, add a channel on the Channels page, or let the Signal Identifier add one."
            : "Listening on " + string.Join(", ", running.Select(c =>
                $"{c.FrequencyHz / 1e3:0.0} kHz{(c.Stats.Synced ? " (receiving)" : "")}")) + $" · {Transmissions.Count} transmissions";
    }
}
