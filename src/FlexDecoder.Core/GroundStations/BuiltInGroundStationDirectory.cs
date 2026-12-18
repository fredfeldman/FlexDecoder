using System.Text.Json;
using FlexDecoder.Core.Model;

namespace FlexDecoder.Core.GroundStations;

/// <summary>
/// Ground stations from the table bundled with the app (<c>Data/ground-stations.json</c>).
/// Positions and frequencies are those of the HFDL system table the ground stations broadcast,
/// version 52, as listed in dumphfdl's <c>systable.conf</c>. Kept current from the air: a newer
/// system table broadcast by the ground stations replaces the list (and is saved, so it is used
/// from the next start), squitters say which frequencies each station has in use, and a station
/// heard on a frequency not in its list has that frequency learned.
/// </summary>
public sealed class BuiltInGroundStationDirectory : IGroundStationDirectory
{
    /// <summary>System-table version of the bundled list.</summary>
    public const int BundledSystemTableVersion = 52;

    private const string ResourceName = "FlexDecoder.Core.Data.ground-stations.json";

    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly Dictionary<int, GroundStationActivity> _activity = [];
    private readonly Lock _lock = new();
    private readonly string? _savePath;
    private IReadOnlyList<GroundStation> _stations;
    private Dictionary<int, GroundStation> _byId;
    private IReadOnlyList<double> _allKhz = [];
    private int _version = BundledSystemTableVersion;
    private int? _announced;

    /// <param name="savePath">
    /// Where a system table received on the air is saved, and loaded from at start when it is
    /// newer than the bundled one. Null: nothing is saved.
    /// </param>
    public BuiltInGroundStationDirectory(string? savePath = null)
    {
        _savePath = savePath;
        using var stream = typeof(BuiltInGroundStationDirectory).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");

        var entries = JsonSerializer.Deserialize<List<Entry>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is empty.");

        _stations = [.. entries
            .Select(e => new GroundStation(e.Id, e.Name, new GeoPosition(e.Latitude, e.Longitude)) { FrequenciesKhz = e.FrequenciesKhz ?? [] })
            .OrderBy(s => s.Id)];
        _byId = _stations.ToDictionary(s => s.Id);
        if (Load(savePath) is { } saved && SystemTable.IsNewer(_version, saved.Version))
        {
            Replace(saved);
        }

        RebuildFrequencies();
    }

    public IReadOnlyList<GroundStation> Stations
    {
        get
        {
            lock (_lock)
            {
                return _stations;
            }
        }
    }

    public int SystemTableVersion
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    public int? AnnouncedSystemTableVersion
    {
        get
        {
            lock (_lock)
            {
                return _announced;
            }
        }
    }

    public event EventHandler? FrequenciesChanged;

    public event EventHandler? SystemTableChanged;

    public GroundStation? Find(int id)
    {
        lock (_lock)
        {
            return _byId.GetValueOrDefault(id);
        }
    }

    public IReadOnlyList<double> AllFrequenciesKhz
    {
        get
        {
            lock (_lock)
            {
                return _allKhz;
            }
        }
    }

    public IReadOnlyList<GroundStation> StationsOn(double khz)
    {
        lock (_lock)
        {
            return [.. _stations.Where(s => s.FrequenciesKhz.Any(f => Same(f, khz))
                || (_activity.TryGetValue(s.Id, out var a) && a.LearnedKhz.Any(f => Same(f, khz))))];
        }
    }

    public GroundStationActivity Activity(int id)
    {
        lock (_lock)
        {
            return _activity.GetValueOrDefault(id) ?? Empty(id);
        }
    }

    public bool Heard(int id, double khz, DateTimeOffset time)
    {
        if (Find(id) is not { } station)
        {
            return false;
        }

        bool learned;
        lock (_lock)
        {
            var a = _activity.GetValueOrDefault(id) ?? Empty(id);
            learned = !station.FrequenciesKhz.Any(f => Same(f, khz)) && !a.LearnedKhz.Any(f => Same(f, khz));
            var later = a.LastHeard is null || time >= a.LastHeard;
            _activity[id] = a with
            {
                LastHeard = later ? time : a.LastHeard,
                LastHeardKhz = later ? khz : a.LastHeardKhz,
                LearnedKhz = learned ? [.. a.LearnedKhz.Append(Math.Round(khz, 1)).Order()] : a.LearnedKhz,
            };
            if (learned)
            {
                RebuildFrequencies();
            }
        }

        if (learned)
        {
            FrequenciesChanged?.Invoke(this, EventArgs.Empty);
        }

        return learned;
    }

    public IReadOnlyList<double> InUse(int id, uint frequencyMask, int systemTableVersion, DateTimeOffset time)
    {
        if (systemTableVersion != SystemTableVersion || Find(id) is not { } station)
        {
            return [];
        }

        var inUse = Enumerable.Range(0, 32).Where(i => (frequencyMask & (1u << i)) != 0 && i < station.FrequenciesKhz.Count)
            .Select(i => station.FrequenciesKhz[i]).ToList();
        lock (_lock)
        {
            var a = _activity.GetValueOrDefault(id) ?? Empty(id);
            if (a.InUseTime is null || time >= a.InUseTime)
            {
                _activity[id] = a with { InUseKhz = inUse, InUseTime = time };
            }
        }

        return inUse;
    }

    public void Announced(int systemTableVersion)
    {
        lock (_lock)
        {
            if (_announced is not { } announced || SystemTable.IsNewer(announced, systemTableVersion))
            {
                _announced = systemTableVersion;
            }
        }
    }

    public bool Apply(SystemTable table)
    {
        lock (_lock)
        {
            if (!SystemTable.IsNewer(_version, table.Version) || table.Stations.Count == 0)
            {
                return false;
            }

            Replace(table);
            RebuildFrequencies();
        }

        Save(table);
        SystemTableChanged?.Invoke(this, EventArgs.Empty);
        FrequenciesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Takes the table's stations, keeping names by ID (the table carries none), and drops learned frequencies it now lists.</summary>
    private void Replace(SystemTable table)
    {
        var names = _byId;
        _stations = [.. table.Stations
            .Select(t => new GroundStation(t.Id, names.GetValueOrDefault(t.Id)?.Name ?? $"Ground station {t.Id}", t.Position) { FrequenciesKhz = t.FrequenciesKhz })
            .OrderBy(s => s.Id)];
        _byId = _stations.ToDictionary(s => s.Id);
        _version = table.Version;
        foreach (var (id, a) in _activity.ToList())
        {
            var listed = _byId.GetValueOrDefault(id)?.FrequenciesKhz ?? [];
            _activity[id] = a with { LearnedKhz = [.. a.LearnedKhz.Where(k => !listed.Any(f => Same(f, k)))] };
        }
    }

    private void Save(SystemTable table)
    {
        if (_savePath is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_savePath))!);
            var temp = _savePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Saved.From(table), SaveOptions));
            File.Move(temp, _savePath, overwrite: true);
        }
        catch (IOException)
        {
            // Not saved: it is received again the next time it is broadcast.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static SystemTable? Load(string? path)
    {
        try
        {
            return path is not null && File.Exists(path)
                ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), SaveOptions)?.ToTable()
                : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static GroundStationActivity Empty(int id) => new(id, null, null, [], null, []);

    private static bool Same(double a, double b) => Math.Abs(a - b) < 0.5;

    private void RebuildFrequencies() =>
        _allKhz = [.. _stations.SelectMany(s => s.FrequenciesKhz)
            .Concat(_activity.Values.SelectMany(a => a.LearnedKhz))
            .Distinct().Order()];

    private sealed record Entry(int Id, string Name, double Latitude, double Longitude, List<double>? FrequenciesKhz);

    /// <summary>A received system table as saved to disk.</summary>
    private sealed record Saved(int Version, DateTimeOffset Received, List<SavedStation> Stations)
    {
        public static Saved From(SystemTable t) => new(t.Version, DateTimeOffset.UtcNow,
            [.. t.Stations.Select(s => new SavedStation(s.Id, s.UtcSync, s.Position.Latitude, s.Position.Longitude, s.SpduVersion, [.. s.FrequenciesKhz], [.. s.MasterFrameSlots]))]);

        public SystemTable? ToTable() => Stations is { Count: > 0 }
            ? new SystemTable(Version, [.. Stations.Select(s => new SystemTableStation(s.Id, s.UtcSync, new GeoPosition(s.Latitude, s.Longitude), s.SpduVersion, s.FrequenciesKhz ?? [], s.MasterFrameSlots ?? []))])
            : null;
    }

    private sealed record SavedStation(int Id, bool UtcSync, double Latitude, double Longitude, int SpduVersion, List<double>? FrequenciesKhz, List<int>? MasterFrameSlots);
}
