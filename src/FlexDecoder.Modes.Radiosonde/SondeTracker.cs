using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Radiosonde;

/// <summary>A sonde being heard, and the way it has come.</summary>
public sealed record TrackedSonde(SondeReport Last, IReadOnlyList<GeoPosition> Track, DateTimeOffset FirstHeard, int Frames)
{
    public GeoPosition? Position => Track.Count > 0 ? Track[^1] : null;
}

/// <summary>The sondes heard, by serial number, for the map. Safe to call from decoder threads.</summary>
public sealed class SondeTracker
{
    /// <summary>How long a sonde stays without being heard. Its last position is where to look for it.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);

    public const int MaxSondes = 200;

    /// <summary>Between points of a track; the latest position is always its end.</summary>
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(10);

    private const int MaxPoints = 3000;

    private sealed class Entry
    {
        public required SondeReport Last { get; set; }

        public DateTimeOffset First { get; init; }

        public DateTimeOffset Kept { get; set; } = DateTimeOffset.MinValue;

        public int Frames { get; set; }

        public List<GeoPosition> Points { get; } = [];
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _sondes = [];

    /// <summary>Raised (on the caller's thread) after a sonde is added, updated or removed.</summary>
    public event EventHandler? Changed;

    public void Add(SondeReport r)
    {
        lock (_lock)
        {
            if (!_sondes.TryGetValue(r.Telemetry.Serial, out var e))
            {
                if (_sondes.Count >= MaxSondes)
                {
                    _sondes.Remove(_sondes.MinBy(s => s.Value.Last.Time).Key);
                }

                _sondes[r.Telemetry.Serial] = e = new Entry { Last = r, First = r.Time };
            }

            e.Last = r;
            e.Frames++;
            if (r.Telemetry.Position is { } p)
            {
                // The end of the track moves with the sonde until it is far enough on to be kept.
                if (e.Points.Count > 1 && (r.Time - e.Kept).Duration() < Step)
                {
                    e.Points[^1] = p;
                }
                else
                {
                    e.Points.Add(p);
                    e.Kept = r.Time;
                    if (e.Points.Count > MaxPoints)
                    {
                        e.Points.RemoveAt(0);
                    }
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The sondes heard, latest first.</summary>
    public IReadOnlyList<TrackedSonde> Snapshot()
    {
        lock (_lock)
        {
            return [.. _sondes.Values.OrderByDescending(e => e.Last.Time).Select(e => new TrackedSonde(e.Last, [.. e.Points], e.First, e.Frames))];
        }
    }

    /// <summary>Drops sondes not heard for <see cref="MaxAge"/>.</summary>
    public void Expire(DateTimeOffset now)
    {
        bool any;
        lock (_lock)
        {
            var gone = _sondes.Where(s => now - s.Value.Last.Time > MaxAge).Select(s => s.Key).ToList();
            gone.ForEach(k => _sondes.Remove(k));
            any = gone.Count > 0;
        }

        if (any)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
