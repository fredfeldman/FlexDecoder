using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Aprs;

namespace FlexDecoder.ViewModels;

/// <summary>One APRS station, object or item in the list.</summary>
public sealed class AprsStationRow(string id) : ObservableObject
{
    public string Id { get; } = id;

    public AprsStation? Station { get; private set; }

    public string KindText => Station?.IsObject == true ? "Object" : "Station";

    public string SymbolText => Station?.SymbolName ?? Station?.Symbol ?? "";

    public string PositionText => Station?.Position is { } p ? AprsParser.FormatPosition(p.Latitude, p.Longitude) : "";

    public DateTimeOffset LastHeard => Station?.LastHeard ?? default;

    public string LastHeardText => LastHeard.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public int Packets => Station?.Packets ?? 0;

    public string Via => Station?.ReportedBy ?? "";

    /// <summary>The last packet's summary without the leading "CALL: ".</summary>
    public string LastPacketText => Station is { } s ? AprsViewModel.WithoutSender(s.Summary) : "";

    public void Update(AprsStation station)
    {
        Station = station;
        OnPropertyChanged(string.Empty);
    }

    public bool Matches(string filter) =>
        Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || SymbolText.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Via.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || LastPacketText.Contains(filter, StringComparison.OrdinalIgnoreCase);

    public string Details
    {
        get
        {
            if (Station is not { } s)
            {
                return "";
            }

            var b = new StringBuilder();
            b.AppendLine(CultureInfo.InvariantCulture, $"{(s.IsObject ? "Object" : "Station")}: {s.Id}");
            if (s.Symbol is not null)
            {
                b.AppendLine(CultureInfo.InvariantCulture, $"Symbol: {s.Symbol}{(s.SymbolName is not null ? $" ({s.SymbolName})" : "")}");
            }

            if (s.Position is { } p)
            {
                b.AppendLine(CultureInfo.InvariantCulture,
                    $"Position: {AprsParser.FormatPosition(p.Latitude, p.Longitude)} at {s.PositionHeard?.UtcDateTime:HH:mm:ss}Z, {s.Track.Count} point{(s.Track.Count == 1 ? "" : "s")} in its track");
            }

            if (s.ReportedBy is not null)
            {
                b.AppendLine(CultureInfo.InvariantCulture, $"{(s.IsObject ? "Reported" : "Relayed")} by: {s.ReportedBy}");
            }

            b.AppendLine(CultureInfo.InvariantCulture,
                $"Heard: {s.FirstHeard.UtcDateTime:MM-dd HH:mm:ss}Z to {s.LastHeard.UtcDateTime:MM-dd HH:mm:ss}Z, {s.Packets} packet{(s.Packets == 1 ? "" : "s")}, last on {s.FrequencyHz / 1e6:0.000} MHz");
            b.AppendLine();
            b.AppendLine("Last packet:");
            foreach (var f in s.LastPacket.Fields)
            {
                b.AppendLine(CultureInfo.InvariantCulture, $"  {f.Key}: {f.Value}");
            }

            b.Append(CultureInfo.InvariantCulture, $"  Raw: {s.Raw}");
            return b.ToString();
        }
    }
}

/// <summary>One APRS message, bulletin or announcement in the list.</summary>
public sealed class AprsMessageRow(AprsMessage message) : ObservableObject
{
    public AprsMessage Message { get; } = message;

    public string TimeText => Message.FirstHeard.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string KindText => Message.Kind switch
    {
        AprsMessageKind.Bulletin => "Bulletin",
        AprsMessageKind.Announcement => "Announcement",
        AprsMessageKind.WeatherBulletin => "Weather",
        _ => "Message",
    };

    public string From => Message.From;

    public string To => Message.To;

    public string Text => Message.Text;

    public string Number => Message.Number ?? "";

    public string StateText => Message.State switch
    {
        AprsMessageState.Acked => "acked",
        AprsMessageState.Rejected => "rejected",
        _ => "",
    };

    public string CountText => Message.Count > 1 ? $"×{Message.Count}" : "";

    public bool IsBulletin => Message.Kind != AprsMessageKind.Message;

    public void Refresh() => OnPropertyChanged(string.Empty);

    public bool Matches(string filter) =>
        From.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || To.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Text.Contains(filter, StringComparison.OrdinalIgnoreCase);

    public string Details
    {
        get
        {
            var m = Message;
            var b = new StringBuilder();
            b.AppendLine(CultureInfo.InvariantCulture, $"{KindText} from {m.From} to {m.To}");
            b.AppendLine(CultureInfo.InvariantCulture, $"Text: {m.Text}");
            b.AppendLine(m.Number is null ? "No message number: the sender asks for no ack" : $"Message number: {m.Number}");
            if (m.Kind == AprsMessageKind.Message)
            {
                b.AppendLine(m.State switch
                {
                    AprsMessageState.Acked => $"Acked by {m.To}",
                    AprsMessageState.Rejected => $"Rejected by {m.To}",
                    _ => "No ack heard",
                });
            }

            if (m.RelayedBy is not null)
            {
                b.AppendLine(CultureInfo.InvariantCulture, $"Relayed by: {m.RelayedBy}");
            }

            var until = m.Count > 1 ? FormattableString.Invariant($" to {m.LastHeard.UtcDateTime:MM-dd HH:mm:ss}Z") : "";
            b.Append(CultureInfo.InvariantCulture,
                $"Heard {m.Count} time{(m.Count == 1 ? "" : "s")}: {m.FirstHeard.UtcDateTime:MM-dd HH:mm:ss}Z{until}, on {m.FrequencyHz / 1e6:0.000} MHz");
            return b.ToString();
        }
    }
}

/// <summary>
/// The APRS page: every station, object and item heard (from <see cref="AprsStationTracker"/>,
/// shared with the map) and the messages, bulletins and announcements, with their acks.
/// </summary>
public sealed partial class AprsViewModel : ObservableObject
{
    private const string NoSelection = "Select a station or message for everything it carried.";

    private readonly AprsStationTracker _tracker;
    private readonly DecoderEngine _engine;
    private readonly AprsMessageLog _log = new();
    private readonly Dictionary<string, AprsStationRow> _stationsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AprsMessage, AprsMessageRow> _messageRows = [];
    private readonly ListCollectionView _stationsView;
    private readonly ListCollectionView _messagesView;
    private int _stationsDirty = 1;

    public AprsViewModel(AprsDecoderMode mode, AprsStationTracker tracker, DecoderEngine engine)
    {
        _tracker = tracker;
        _engine = engine;
        var dispatcher = Dispatcher.CurrentDispatcher;

        _stationsView = (ListCollectionView)CollectionViewSource.GetDefaultView(Stations);
        _stationsView.SortDescriptions.Add(new SortDescription(nameof(AprsStationRow.LastHeard), ListSortDirection.Descending));
        _stationsView.IsLiveSorting = true;
        _stationsView.LiveSortingProperties.Add(nameof(AprsStationRow.LastHeard));
        _stationsView.Filter = o => FilterText.Length == 0 || ((AprsStationRow)o).Matches(FilterText);

        _messagesView = (ListCollectionView)CollectionViewSource.GetDefaultView(Messages);
        _messagesView.Filter = o => o is AprsMessageRow row
            && (ShowBulletins || !row.IsBulletin)
            && (FilterText.Length == 0 || row.Matches(FilterText));

        mode.PacketDecoded += (_, r) => dispatcher.InvokeAsync(() => AddMessage(r));
        tracker.Changed += (_, _) => Interlocked.Exchange(ref _stationsDirty, 1);
        new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => SyncStations(), dispatcher).Start();
        new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshStatus(), dispatcher).Start();
        SyncStations();
        RefreshStatus();
    }

    public ObservableCollection<AprsStationRow> Stations { get; } = [];

    /// <summary>Newest first.</summary>
    public ObservableCollection<AprsMessageRow> Messages { get; } = [];

    public ICollectionView StationsView => _stationsView;

    public ICollectionView MessagesView => _messagesView;

    [ObservableProperty]
    private string _filterText = "";

    [ObservableProperty]
    private bool _showBulletins = true;

    [ObservableProperty]
    private AprsStationRow? _selectedStation;

    [ObservableProperty]
    private AprsMessageRow? _selectedMessage;

    [ObservableProperty]
    private string _details = NoSelection;

    [ObservableProperty]
    private string _status = "";

    public string StationsHeader => FilterText.Length == 0
        ? $"Stations ({Stations.Count})"
        : $"Stations ({_stationsView.Count} of {Stations.Count})";

    public string MessagesHeader => $"Messages ({_messagesView.Count})";

    public bool IsStationsEmpty => _stationsView.Count == 0;

    public bool IsMessagesEmpty => _messagesView.Count == 0;

    public string StationsEmptyText => Stations.Count == 0 ? "No APRS stations heard yet." : "No station matches the filter.";

    public string MessagesEmptyText => Messages.Count == 0 ? "No APRS messages or bulletins heard yet." : "No message matches.";

    /// <summary>"N0CALL-9: position …" without the "N0CALL-9: ".</summary>
    internal static string WithoutSender(string summary) =>
        summary.IndexOf(": ", StringComparison.Ordinal) is var i and >= 0 ? summary[(i + 2)..] : summary;

    partial void OnFilterTextChanged(string value)
    {
        var trimmed = value.Trim();
        if (trimmed != value)
        {
            FilterText = trimmed;
            return;
        }

        _stationsView.Refresh();
        _messagesView.Refresh();
        UpdateCounts();
    }

    partial void OnShowBulletinsChanged(bool value)
    {
        _messagesView.Refresh();
        UpdateCounts();
    }

    partial void OnSelectedStationChanged(AprsStationRow? value)
    {
        if (value is not null)
        {
            SelectedMessage = null;
            Details = value.Details;
        }
        else if (SelectedMessage is null)
        {
            Details = NoSelection;
        }
    }

    partial void OnSelectedMessageChanged(AprsMessageRow? value)
    {
        if (value is not null)
        {
            SelectedStation = null;
            Details = value.Details;
        }
        else if (SelectedStation is null)
        {
            Details = NoSelection;
        }
    }

    /// <summary>Clears the station list (the map's too) and the messages.</summary>
    [RelayCommand]
    private void Clear()
    {
        _tracker.Clear();
        _log.Clear();
        _messageRows.Clear();
        Messages.Clear();
        SyncStations();
        UpdateCounts();
    }

    private void AddMessage(AprsReception r)
    {
        var change = _log.Add(r);
        if (change.Added is { } added)
        {
            var row = new AprsMessageRow(added);
            _messageRows[added] = row;
            Messages.Insert(0, row);
            if (Messages.Count > AprsMessageLog.MaxMessages)
            {
                var last = Messages[^1];
                Messages.RemoveAt(Messages.Count - 1);
                _messageRows.Remove(last.Message);
            }

            UpdateCounts();
        }
        else if (change.Updated is { } updated && _messageRows.TryGetValue(updated, out var row))
        {
            row.Refresh();
            if (ReferenceEquals(row, SelectedMessage))
            {
                Details = row.Details;
            }
        }
    }

    private void SyncStations()
    {
        if (Interlocked.Exchange(ref _stationsDirty, 0) == 0)
        {
            return;
        }

        var snapshot = _tracker.Snapshot();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in snapshot)
        {
            seen.Add(s.Id);
            if (_stationsById.TryGetValue(s.Id, out var row))
            {
                if (!ReferenceEquals(row.Station, s))
                {
                    row.Update(s);
                    if (ReferenceEquals(row, SelectedStation))
                    {
                        Details = row.Details;
                    }
                }
            }
            else
            {
                row = new AprsStationRow(s.Id);
                row.Update(s);
                _stationsById.Add(s.Id, row);
                Stations.Add(row);
            }
        }

        foreach (var gone in _stationsById.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            var row = _stationsById[gone];
            _stationsById.Remove(gone);
            Stations.Remove(row);
            if (ReferenceEquals(row, SelectedStation))
            {
                SelectedStation = null;
            }
        }

        if (FilterText.Length > 0)
        {
            _stationsView.Refresh();
        }

        UpdateCounts();
    }

    private void UpdateCounts()
    {
        OnPropertyChanged(nameof(StationsHeader));
        OnPropertyChanged(nameof(MessagesHeader));
        OnPropertyChanged(nameof(IsStationsEmpty));
        OnPropertyChanged(nameof(IsMessagesEmpty));
        OnPropertyChanged(nameof(StationsEmptyText));
        OnPropertyChanged(nameof(MessagesEmptyText));
    }

    private void RefreshStatus()
    {
        var running = _engine.GetChannelStatuses()
            .Where(c => c.ModeId == AprsDecoderMode.ModeId && c.State == ChannelState.Running)
            .ToList();
        Status = running.Count == 0
            ? "No APRS channel is running: no stream covers an APRS frequency (144.390 MHz in North America, 144.800 MHz in Europe). With APRS switched on in Settings, every APRS frequency a stream covers is decoded; other frequencies can be added on the Channels page."
            : "Listening on " + string.Join(", ", running.Select(ChannelText))
              + $" · {Stations.Count} stations, {Messages.Count} messages. Stations not heard for three hours are dropped."
              + WeakSignalHint(running.Sum(c => c.Stats.Found), running.Sum(c => c.Stats.Decoded));
    }

    /// <summary>"144.390 MHz (12 packets heard, 9 decoded)": how much of what arrives gets through.</summary>
    internal static string ChannelText(ChannelStatus c)
    {
        var heard = c.Stats.Found;
        var mhz = (c.FrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture);
        return heard == 0
            ? $"{mhz} MHz (no packets heard yet)"
            : $"{mhz} MHz ({heard:N0} packet{(heard == 1 ? "" : "s")} heard, {c.Stats.Decoded:N0} decoded)";
    }

    /// <summary>
    /// When packets arrive but most fail their checksum, say so: bursts are then plainly visible
    /// on the waterfall while the lists stay empty, and nothing else tells the user why.
    /// </summary>
    internal static string WeakSignalHint(long heard, long decoded)
    {
        var failed = heard - decoded;
        if (failed < 3 || failed <= decoded)
        {
            return "";
        }

        return $" {failed:N0} of {heard:N0} packets failed their checksum: the signal is too weak or distorted to decode."
               + " Check the antenna and the receiver gain, or listen closer to a digipeater; a burst that looks strong on the waterfall can still be too noisy for 1200 bit/s AFSK.";
    }
}
