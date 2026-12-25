using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Beacon406;

/// <summary>A beacon heard, as its latest message has it.</summary>
/// <param name="Position">Its last position, from an earlier message when the latest has none.</param>
/// <param name="ResolutionM">How far that position may be out by its coding, m.</param>
/// <param name="Bursts">Transmissions heard.</param>
public sealed record TrackedBeacon(
    BeaconMessage Last,
    GeoPosition? Position,
    double? ResolutionM,
    double FrequencyHz,
    DateTimeOffset FirstHeard,
    DateTimeOffset LastHeard,
    DateTimeOffset? PositionHeard,
    int Bursts);

/// <summary>
/// The beacons heard, by their 15-digit identification, for the map and the alert sound. A
/// self-test counts apart from the same beacon's alerts. Safe to call from decoder threads.
/// </summary>
public sealed class BeaconTracker
{
    /// <summary>How long a beacon stays without being heard: they run for 24 hours or more, but may go out of range for hours.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    public const int MaxBeacons = 500;

    private readonly object _lock = new();
    private readonly Dictionary<(string HexId, bool SelfTest), TrackedBeacon> _beacons = [];

    /// <summary>Raised (on the caller's thread) after a beacon is added, updated or removed.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised (on the caller's thread) when a beacon's distress alert is heard for the first time.</summary>
    public event EventHandler<TrackedBeacon>? AlertStarted;

    public void Add(BeaconReception r)
    {
        TrackedBeacon now;
        bool started;
        lock (_lock)
        {
            var key = (r.Message.HexId, r.Message.IsSelfTest);
            var old = _beacons.GetValueOrDefault(key);
            var fresh = r.Message.Position is not null;
            now = new TrackedBeacon(
                r.Message,
                fresh ? r.Message.Position : old?.Position,
                fresh ? r.Message.ResolutionM : old?.ResolutionM,
                r.FrequencyHz,
                old?.FirstHeard ?? r.Time,
                r.Time,
                fresh ? r.Time : old?.PositionHeard,
                (old?.Bursts ?? 0) + 1);
            _beacons[key] = now;
            started = r.Message.IsAlert && old?.Last.IsAlert != true;
            if (_beacons.Count > MaxBeacons)
            {
                _beacons.Remove(_beacons.MinBy(b => b.Value.LastHeard).Key);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        if (started)
        {
            AlertStarted?.Invoke(this, now);
        }
    }

    /// <summary>The beacons heard, latest first.</summary>
    public IReadOnlyList<TrackedBeacon> Snapshot()
    {
        lock (_lock)
        {
            return [.. _beacons.Values.OrderByDescending(b => b.LastHeard)];
        }
    }

    /// <summary>Drops beacons not heard for <see cref="MaxAge"/>.</summary>
    public void Expire(DateTimeOffset now)
    {
        bool any;
        lock (_lock)
        {
            var gone = _beacons.Where(b => now - b.Value.LastHeard > MaxAge).Select(b => b.Key).ToList();
            gone.ForEach(k => _beacons.Remove(k));
            any = gone.Count > 0;
        }

        if (any)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
