using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.ViewModels;

/// <summary>One HFDL ground station in the table.</summary>
public sealed partial class GroundStationRowViewModel(GroundStation station) : ObservableObject
{
    public int Id => station.Id;

    public string Name => station.Name;

    public string Location => string.Create(CultureInfo.InvariantCulture,
        $"{Math.Abs(station.Position.Latitude):0.0}°{(station.Position.Latitude >= 0 ? "N" : "S")} {Math.Abs(station.Position.Longitude):0.0}°{(station.Position.Longitude >= 0 ? "E" : "W")}");

    public string Frequencies => string.Join(", ", station.FrequenciesKhz.Select(k => k.ToString("0", CultureInfo.InvariantCulture)));

    /// <summary>Frequencies the latest squitter said are in use, with how long ago.</summary>
    [ObservableProperty]
    private string _inUse = "";

    /// <summary>Frequencies it was heard on that the system table does not list.</summary>
    [ObservableProperty]
    private string _learned = "";

    /// <summary>Its frequencies being decoded now, kHz.</summary>
    [ObservableProperty]
    private string _decoding = "";

    /// <summary>When a squitter or frame from it was last decoded, UTC.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastHeardText))]
    private DateTimeOffset? _lastHeard;

    /// <summary>Frequency it was last heard on, kHz.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastHeardText))]
    private double _lastHeardKhz;

    public string LastHeardText => LastHeard is { } t
        ? string.Create(CultureInfo.InvariantCulture, $"{(t.UtcDateTime.Date == DateTime.UtcNow.Date ? "" : t.UtcDateTime.ToString("dd MMM ", CultureInfo.InvariantCulture))}{t.UtcDateTime:HH:mm:ss} on {LastHeardKhz:0}")
        : "";

    public IReadOnlyList<double> FrequenciesKhz => station.FrequenciesKhz;
}

/// <summary>The HFDL ground-station table: which stations are being listened to, and which have been heard.</summary>
public sealed partial class GroundStationsViewModel : ObservableObject
{
    private readonly DecoderEngine _engine;
    private readonly IGroundStationDirectory _stations;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<int, GroundStationRowViewModel> _byId = [];

    public GroundStationsViewModel(IGroundStationDirectory stations, HfdlDecoderMode hfdl, DecoderEngine engine)
    {
        _engine = engine;
        _stations = stations;
        LoadRows();
        stations.SystemTableChanged += (_, _) => _dispatcher.InvokeAsync(() =>
        {
            LoadRows();
            Refresh();
        });
        hfdl.BurstDecoded += (_, r) =>
        {
            var id = r.Pdu switch
            {
                HfdlSquitter sq => sq.GroundStationId,
                HfdlMpdu m => m.GroundStationId,
                _ => (int?)null,
            };
            if (id is { } gs)
            {
                _dispatcher.InvokeAsync(() => Heard(gs, r.Time, r.FrequencyKhz));
            }
        };
        new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Refresh(), _dispatcher).Start();
        Refresh();
    }

    public ObservableCollection<GroundStationRowViewModel> Stations { get; } = [];

    /// <summary>One row per station of the system table in use (again when a new table is applied).</summary>
    private void LoadRows()
    {
        var heard = _byId.Values.ToDictionary(r => r.Id, r => (r.LastHeard, r.LastHeardKhz));
        Stations.Clear();
        _byId.Clear();
        foreach (var station in _stations.Stations.OrderBy(s => s.Id))
        {
            var row = new GroundStationRowViewModel(station);
            if (heard.TryGetValue(station.Id, out var h))
            {
                row.LastHeard = h.LastHeard;
                row.LastHeardKhz = h.LastHeardKhz;
            }

            Stations.Add(row);
            _byId[station.Id] = row;
        }
    }

    [ObservableProperty]
    private string _summary = "";

    private void Heard(int id, DateTimeOffset time, double khz)
    {
        if (_byId.TryGetValue(id, out var row) && (row.LastHeard is null || time > row.LastHeard))
        {
            row.LastHeard = time;
            row.LastHeardKhz = khz;
        }
    }

    private void Refresh()
    {
        var decoding = _engine.GetChannelStatuses()
            .Where(c => c.ModeId == HfdlDecoderMode.ModeId && c.State == ChannelState.Running)
            .Select(c => c.FrequencyHz / 1e3)
            .ToHashSet();
        var now = DateTimeOffset.UtcNow;
        foreach (var row in Stations)
        {
            var a = _stations.Activity(row.Id);
            if (a.LastHeard is { } last && (row.LastHeard is null || last > row.LastHeard))
            {
                row.LastHeard = last;
                row.LastHeardKhz = a.LastHeardKhz ?? 0;
            }

            row.InUse = a.InUseTime is { } t
                ? string.Join(", ", a.InUseKhz.Select(k => k.ToString("0", CultureInfo.InvariantCulture)))
                    + string.Create(CultureInfo.InvariantCulture, $"  ({Ago(now - t)})")
                : "";
            row.Learned = string.Join(", ", a.LearnedKhz.Select(k => k.ToString("0.#", CultureInfo.InvariantCulture)));
            row.Decoding = string.Join(", ", row.FrequenciesKhz.Where(decoding.Contains).Select(k => k.ToString("0", CultureInfo.InvariantCulture)));
        }

        var heard = Stations.Count(s => s.LastHeard is not null);
        var table = $"System table v{_stations.SystemTableVersion}"
            + (_stations.AnnouncedSystemTableVersion is { } v && v != _stations.SystemTableVersion
                ? $" (squitters announce v{v}: frequencies in use are not applied until the table is updated; stations heard on new frequencies are still learned)"
                : _stations.AnnouncedSystemTableVersion is not null ? ", current" : "");
        Summary = (decoding.Count == 0
            ? $"{Stations.Count} ground stations. No HFDL frequency is inside a running stream."
            : $"{Stations.Count} ground stations · decoding {decoding.Count} frequenc{(decoding.Count == 1 ? "y" : "ies")} · {heard} heard")
            + " · " + table;
    }

    private static string Ago(TimeSpan span) => span.TotalMinutes < 1 ? "just now"
        : span.TotalHours < 1 ? $"{span.TotalMinutes:0} min ago"
        : span.TotalDays < 1 ? $"{span.TotalHours:0} h ago"
        : $"{span.TotalDays:0} d ago";
}
