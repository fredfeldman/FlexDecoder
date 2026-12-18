using System.Text.Json;
using System.Text.Json.Serialization;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Identify;

/// <summary>Where a tracked signal stands.</summary>
public enum TrackStatus
{
    /// <summary>Not known yet: still being worked out.</summary>
    Open,

    /// <summary>The user has found out what it is (named in the track); hearings still counted.</summary>
    Identified,

    /// <summary>Not worth following: hearings are still taken (so it is not tracked again), quietly.</summary>
    Dismissed,
}

/// <summary>When a hearing belongs to a tracked signal: on one of its frequencies, at an hour it keeps, fitting its format.</summary>
/// <param name="FrequenciesKhz">Signal centres it is heard on, kHz.</param>
/// <param name="ToleranceKhz">How far from one of them a hearing may be, kHz.</param>
/// <param name="MinMatch">How well the hearing must fit the format: the identifier's match (0–1).</param>
/// <param name="HoursUtc">UTC hours it is heard in; null or empty for any hour.</param>
public sealed record TrackingRule(double[] FrequenciesKhz, double ToleranceKhz = 0.5, double MinMatch = 0.6, int[]? HoursUtc = null)
{
    public bool OnFrequency(double hz) => FrequenciesKhz.Any(k => Math.Abs((k * 1e3) - hz) <= (ToleranceKhz * 1e3) + 1e-6);

    public bool InHours(DateTimeOffset time) => HoursUtc is not { Length: > 0 } hours || hours.Contains(time.UtcDateTime.Hour);
}

/// <summary>One hearing of a tracked signal.</summary>
/// <param name="Match">How well it fit the format at the time.</param>
/// <param name="TakenFor">What the identifier made of it (its best candidate), if anything.</param>
public sealed record Sighting(
    DateTimeOffset Time,
    string Source,
    double FrequencyHz,
    double BandwidthHz,
    double SnrDb,
    double Match,
    string? TakenFor,
    SignalFeatures Features);

/// <summary>
/// A signal followed over time: what it looks like (<see cref="Format"/>, a signature the
/// identifier's classifier scores hearings against), when a hearing counts as it
/// (<see cref="Rule"/>), what is known of it, and when it was heard.
/// </summary>
/// <param name="Format">Its format. <see cref="SignalSignature.Notes"/> holds what is known of its structure.</param>
/// <param name="Sightings">The most recent hearings, oldest first (<see cref="SignalTracker.SightingsKept"/> at most).</param>
/// <param name="Hearings">Every hearing, including those no longer kept in <see cref="Sightings"/>.</param>
public sealed record TrackedSignal(
    string Id,
    string Name,
    TrackStatus Status,
    SignalSignature Format,
    TrackingRule Rule,
    string Notes,
    DateTimeOffset FirstHeard,
    DateTimeOffset LastHeard,
    int Hearings,
    IReadOnlyList<Sighting> Sightings)
{
    /// <summary>Kept hearings by UTC hour of the day.</summary>
    public int[] ByHour()
    {
        var hours = new int[24];
        foreach (var s in Sightings)
        {
            hours[s.Time.UtcDateTime.Hour]++;
        }

        return hours;
    }
}

/// <summary>What became of one identification.</summary>
/// <param name="IsNew">A track was opened for it.</param>
/// <param name="Match">How well it fit the track's format.</param>
public sealed record TrackResult(TrackedSignal Track, bool IsNew, double Match);

/// <summary>
/// Follows the signals the identifier cannot name. A signal no signature fits well opens a
/// track, its format taken from what was measured; later hearings that keep the track's rule
/// (frequency, hours, format) are counted against it rather than opening another. The user names
/// tracks, writes down their format, tightens their rules, merges duplicates and marks them
/// identified or dismissed. Kept in a JSON file.
/// </summary>
public sealed class SignalTracker : IDisposable
{
    /// <summary>
    /// A best candidate matching less than this leaves a signal unidentified. Every synthetic type the
    /// identifier knows matches its own signature at 0.78 or more; signals no
    /// signature describes, 0.5 or less.
    /// </summary>
    public const double UnknownMatch = 0.6;

    /// <summary>How much better than a track the identifier's best guess must fit to keep a hearing from it.</summary>
    public const double KnownMargin = 0.15;

    /// <summary>Hearings kept per track (with their measurements, for refining the format).</summary>
    public const int SightingsKept = 40;

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string? _path;
    private readonly Lock _lock = new();
    private readonly List<TrackedSignal> _tracks = [];
    private readonly Timer _saveTimer;
    private bool _dirty;

    /// <param name="path">File to keep the tracks in; null keeps them in memory only.</param>
    public SignalTracker(string? path)
    {
        _path = path;
        _saveTimer = new Timer(_ => Flush());
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = File.OpenRead(path);
            if (JsonSerializer.Deserialize<FileModel>(stream, JsonOptions)?.Tracks is { } tracks)
            {
                _tracks.AddRange(tracks);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Unreadable: keep a copy rather than overwrite it, and start afresh.
            try
            {
                File.Copy(path, path + ".bad", overwrite: true);
            }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>A track was opened, heard, changed or removed (on the caller's thread).</summary>
    public event EventHandler? Changed;

    /// <summary>Every track, most recently heard first.</summary>
    public IReadOnlyList<TrackedSignal> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _tracks.OrderByDescending(t => t.LastHeard)];
            }
        }
    }

    public TrackedSignal? Find(string id)
    {
        lock (_lock)
        {
            return _tracks.FirstOrDefault(t => t.Id == id);
        }
    }

    /// <summary>
    /// Counts an identification against the track whose rule it keeps, or opens a track for it
    /// when nothing the identifier knows fits it. Returns null when it is neither: a signal the
    /// identifier named well, one a trial decode confirmed, the noise floor, or a simulated one.
    /// </summary>
    /// <param name="open">Open a track for an unidentified signal no track takes.</param>
    public TrackResult? Observe(Identification result, bool open = true)
    {
        if (result.OnlyNoiseFloor || result.Confirmed || SimulatedStream.Is(result.Source))
        {
            return null;
        }

        var knownMatch = result.Best?.Match ?? 0;
        TrackResult? outcome;
        lock (_lock)
        {
            // A track takes the hearing unless the identifier's own guess fits clearly better: a
            // track is a signature written (by the user, or from an earlier hearing) for this very
            // signal on this very frequency.
            var best = Score(result.Features, result.Time, _tracks)
                .Where(s => s.Match >= s.Track.Rule.MinMatch && s.Match + KnownMargin >= knownMatch)
                .OrderByDescending(s => s.Match)
                .FirstOrDefault();
            if (best.Track is not null)
            {
                outcome = new TrackResult(Hear(best.Track, result, best.Match), false, best.Match);
            }
            else if (open && knownMatch < UnknownMatch && !Ignored(result))
            {
                var track = Open(result, null);
                outcome = new TrackResult(track, true, track.Sightings[0].Match);
            }
            else
            {
                return null;
            }

            MarkDirty();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return outcome;
    }

    /// <summary>Opens a track for a signal by hand, whatever the identifier made of it.</summary>
    public TrackedSignal Track(Identification result, string? name = null)
    {
        TrackedSignal track;
        lock (_lock)
        {
            track = Open(result, name);
            MarkDirty();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return track;
    }

    /// <summary>Changes a track (its hearings are kept as they are).</summary>
    public TrackedSignal? Update(string id, Func<TrackedSignal, TrackedSignal> change)
    {
        TrackedSignal? updated;
        lock (_lock)
        {
            var i = _tracks.FindIndex(t => t.Id == id);
            if (i < 0)
            {
                return null;
            }

            var old = _tracks[i];
            updated = change(old) with
            {
                Id = old.Id,
                FirstHeard = old.FirstHeard,
                LastHeard = old.LastHeard,
                Hearings = old.Hearings,
                Sightings = old.Sightings,
            };
            updated = updated with { Format = updated.Format with { Id = FormatId(old.Id), Name = updated.Name, ModeId = null } };
            _tracks[i] = updated;
            MarkDirty();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    /// <summary>Rewrites a track's format from its kept hearings (keeping its notes).</summary>
    public TrackedSignal? Refine(string id) =>
        Update(id, t => t.Sightings.Count == 0 ? t : t with { Format = TrackFormat.FromSightings(t.Sightings, t.Format) });

    /// <summary>Folds one track into another: hearings, frequencies and notes together; the first is removed.</summary>
    public TrackedSignal? Merge(string fromId, string intoId)
    {
        if (fromId == intoId)
        {
            return Find(intoId);
        }

        TrackedSignal merged;
        lock (_lock)
        {
            var from = _tracks.FirstOrDefault(t => t.Id == fromId);
            var into = _tracks.FirstOrDefault(t => t.Id == intoId);
            if (from is null || into is null)
            {
                return null;
            }

            var sightings = into.Sightings.Concat(from.Sightings).OrderBy(s => s.Time).TakeLast(SightingsKept).ToList();
            var frequencies = into.Rule.FrequenciesKhz
                .Concat(from.Rule.FrequenciesKhz.Where(k => !into.Rule.FrequenciesKhz.Any(x => Math.Abs(x - k) <= into.Rule.ToleranceKhz)))
                .OrderBy(k => k).ToArray();
            var notes = string.Join("\n", new[] { into.Notes, from.Notes }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct());
            merged = into with
            {
                Notes = notes,
                Rule = into.Rule with { FrequenciesKhz = frequencies },
                Format = into.Format with { FrequenciesKhz = frequencies },
                FirstHeard = Min(into.FirstHeard, from.FirstHeard),
                LastHeard = Max(into.LastHeard, from.LastHeard),
                Hearings = into.Hearings + from.Hearings,
                Sightings = sightings,
            };
            _tracks[_tracks.IndexOf(into)] = merged;
            _tracks.Remove(from);
            MarkDirty();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return merged;
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (_tracks.RemoveAll(t => t.Id == id) == 0)
            {
                return false;
            }

            MarkDirty();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>The tracks whose frequency and hours the features keep, each with how well it fits the format.</summary>
    public IReadOnlyList<(TrackedSignal Track, double Match)> Candidates(SignalFeatures features, DateTimeOffset time)
    {
        lock (_lock)
        {
            return [.. Score(features, time, _tracks).OrderByDescending(s => s.Match)];
        }
    }

    /// <summary>Writes the tracks out now, if anything changed.</summary>
    public void Flush()
    {
        string json;
        lock (_lock)
        {
            if (!_dirty || _path is null)
            {
                _dirty = false;
                return;
            }

            json = JsonSerializer.Serialize(new FileModel(_tracks), JsonOptions);
            _dirty = false;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock)
            {
                _dirty = true;
            }
        }
    }

    public void Dispose()
    {
        _saveTimer.Dispose();
        Flush();
    }

    /// <summary>The identifier's signature id for a track's format.</summary>
    public static string FormatId(string trackId) => "track:" + trackId;

    /// <summary>
    /// Scores the features against each track that the frequency and hour allow. The format is
    /// scored as if listed on the hearing's own frequency: the rule has already judged the
    /// frequency, with its own tolerance, and the classifier's frequency check would judge it again.
    /// </summary>
    private static List<(TrackedSignal Track, double Match)> Score(SignalFeatures features, DateTimeOffset time, IEnumerable<TrackedSignal> tracks)
    {
        var allowed = tracks.Where(t => t.Rule.OnFrequency(features.CentreHz) && t.Rule.InHours(time)).ToList();
        if (allowed.Count == 0)
        {
            return [];
        }

        var ranked = Fit(features, allowed.Select(t => t.Format with { Id = t.Id }));
        return [.. allowed.Select(t => (t, ranked[t.Id]))];
    }

    /// <summary>The classifier's match of the features to each format, by format id, as if listed on the hearing's frequency.</summary>
    private static Dictionary<string, double> Fit(SignalFeatures features, IEnumerable<SignalSignature> formats)
    {
        var here = new[] { features.CentreHz / 1e3 };
        return Classifier.Rank(features, formats.Select(f => f with { ModeId = null, FrequenciesKhz = here }), [], new HashSet<string>())
            .ToDictionary(c => c.Signature.Id, c => c.Match);
    }

    /// <summary>Interference the identifier is sure of is not a signal to follow.</summary>
    private static bool Ignored(Identification result) =>
        result.Best is { Signature.Category: ModeCategory.Interference } b && b.Confidence >= 0.5;

    private TrackedSignal Open(Identification result, string? name)
    {
        var id = NewId();
        var format = TrackFormat.FromFeatures(result.Features, FormatId(id), "");
        var khz = Math.Round(result.Features.CentreHz / 100) / 10;
        var sighting = Sight(result, Fit(result.Features, [format with { Id = id }])[id]);
        var track = new TrackedSignal(
            id,
            name ?? $"Unknown {format.Modulation.ToString().ToUpperInvariant()} {khz:0.0} kHz",
            TrackStatus.Open,
            format with { Name = name ?? "", FrequenciesKhz = [khz] },
            new TrackingRule([khz], ToleranceFor(result.Features.BandwidthHz)),
            "",
            result.Time,
            result.Time,
            1,
            [sighting]);
        track = track with { Format = track.Format with { Name = track.Name } };
        _tracks.Add(track);
        return track;
    }

    private TrackedSignal Hear(TrackedSignal track, Identification result, double match)
    {
        var updated = track with
        {
            LastHeard = Max(track.LastHeard, result.Time),
            FirstHeard = Min(track.FirstHeard, result.Time),
            Hearings = track.Hearings + 1,
            Sightings = [.. track.Sightings.Append(Sight(result, match)).OrderBy(s => s.Time).TakeLast(SightingsKept)],
        };
        _tracks[_tracks.IndexOf(track)] = updated;
        return updated;
    }

    private static Sighting Sight(Identification result, double match) =>
        new(result.Time, result.Source, result.Features.CentreHz, result.Features.BandwidthHz, result.Features.SnrDb, match,
            result.Best?.Signature.Name, result.Features);

    /// <summary>Half the width, within 0.3–2 kHz: a hearing whose centre lies inside the signal it was.</summary>
    private static double ToleranceFor(double bandwidthHz) => Math.Round(Math.Clamp(bandwidthHz / 2e3, 0.3, 2), 1);

    private string NewId()
    {
        string id;
        do
        {
            id = Guid.NewGuid().ToString("N")[..8];
        }
        while (_tracks.Any(t => t.Id == id));

        return id;
    }

    private void MarkDirty()
    {
        _dirty = true;
        if (_path is not null)
        {
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    private sealed record FileModel(List<TrackedSignal> Tracks);
}
