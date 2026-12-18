using System.Text.Json;
using System.Text.Json.Serialization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Core.Frequencies;

/// <summary>
/// Known frequencies from the bundled <c>Data/frequencies.json</c>, every HFDL ground-station
/// frequency (the system table's and those learned from squitters), frequencies learned from
/// messages, and the user's bookmarks (kept in <see cref="AppSettings.Bookmarks"/>).
/// </summary>
public sealed class FrequencyDatabase : IFrequencyDatabase
{
    private const string ResourceName = "FlexDecoder.Core.Data.frequencies.json";

    /// <summary>HFDL ground-station frequencies are USB dial frequencies; the signal sits this far above.</summary>
    public const double HfdlSignalOffsetHz = 1440;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IReadOnlyList<KnownFrequency> _bundled;
    private readonly IGroundStationDirectory _groundStations;
    private readonly List<KnownFrequency> _learned = [];
    private IReadOnlyList<KnownFrequency> _hfdl = [];
    private readonly ISettingsService _settings;
    private readonly Lock _lock = new();
    private IReadOnlyList<KnownFrequency> _all = [];

    public FrequencyDatabase(IGroundStationDirectory groundStations, ISettingsService settings)
    {
        _settings = settings;
        _groundStations = groundStations;
        _bundled = LoadBundled();
        _hfdl = [.. HfdlEntries(groundStations)];
        Rebuild();
        groundStations.FrequenciesChanged += (_, _) =>
        {
            lock (_lock)
            {
                _hfdl = [.. HfdlEntries(_groundStations)];
                Rebuild();
            }

            Changed?.Invoke(this, EventArgs.Empty);
        };
    }

    public bool Learn(KnownFrequency frequency)
    {
        lock (_lock)
        {
            if (_all.Any(f => f.ModeId == frequency.ModeId && Math.Abs(f.FrequencyHz - frequency.FrequencyHz) < 500))
            {
                return false;
            }

            _learned.Add(frequency);
            Rebuild();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public IReadOnlyList<KnownFrequency> All
    {
        get
        {
            lock (_lock)
            {
                return _all;
            }
        }
    }

    public event EventHandler? Changed;

    public IReadOnlyList<KnownFrequency> Between(double lowHz, double highHz) =>
        [.. All.Where(f => f.CentreHz >= lowHz && f.CentreHz <= highHz)];

    public void AddBookmark(KnownFrequency bookmark)
    {
        lock (_lock)
        {
            _settings.Current.Bookmarks.Add(BookmarkSettings.From(bookmark));
            _settings.Save();
            Rebuild();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool RemoveBookmark(KnownFrequency bookmark)
    {
        bool removed;
        lock (_lock)
        {
            var match = _settings.Current.Bookmarks.FirstOrDefault(b =>
                Math.Abs(b.FrequencyHz - bookmark.FrequencyHz) < 0.5 && b.Name == bookmark.Name && b.ModeId == bookmark.ModeId);
            removed = match is not null && _settings.Current.Bookmarks.Remove(match);
            if (removed)
            {
                _settings.Save();
                Rebuild();
            }
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    private void Rebuild() =>
        _all = [.. _bundled.Concat(_hfdl).Concat(_learned).Concat(_settings.Current.Bookmarks.Select(b => b.ToKnownFrequency())).OrderBy(f => f.FrequencyHz)];

    private static IEnumerable<KnownFrequency> HfdlEntries(IGroundStationDirectory groundStations) =>
        groundStations.AllFrequenciesKhz.Select(khz =>
        {
            var stations = groundStations.StationsOn(khz);
            var inTable = stations.Any(s => s.FrequenciesKhz.Any(f => Math.Abs(f - khz) < 0.5));
            return new KnownFrequency(
                khz * 1e3,
                "hfdl",
                "HFDL " + string.Join(" / ", stations.Select(s => s.Name.Split(',')[0])),
                ModeCategory.Aviation,
                HfdlSignalOffsetHz,
                2400,
                LearnedFrom: inTable ? null : "HFDL squitter (not in system table v" + groundStations.SystemTableVersion + ")");
        });

    internal static IReadOnlyList<KnownFrequency> LoadBundled()
    {
        using var stream = typeof(FrequencyDatabase).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        var file = JsonSerializer.Deserialize<FileModel>(stream, JsonOptions)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is empty.");

        return [.. file.Groups.SelectMany(g => g.Entries.Select(e =>
            new KnownFrequency(e.Khz * 1e3, g.Mode, e.Name, g.Category, g.SignalOffsetHz, g.BandwidthHz,
                Regions: e.Regions is { Count: > 0 } r ? r : g.Regions is { Count: > 0 } gr ? gr : null)))];
    }

    private sealed record FileModel(List<Group> Groups);

    /// <summary>A group of entries; <paramref name="Regions"/> applies to those that name none of their own.</summary>
    private sealed record Group(string Mode, ModeCategory Category, double SignalOffsetHz, double BandwidthHz, List<Entry> Entries,
        List<RadioRegion>? Regions = null);

    private sealed record Entry(double Khz, string Name, List<RadioRegion>? Regions = null);
}
