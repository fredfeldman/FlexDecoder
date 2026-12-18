using FlexDecoder.Core.Model;

namespace FlexDecoder.Core.Tracking;

public sealed class AircraftTracker : IAircraftTracker
{
    private readonly Dictionary<string, AircraftState> _aircraft = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    public event EventHandler? Changed;

    public IReadOnlyList<AircraftState> Snapshot()
    {
        lock (_lock)
        {
            return [.. _aircraft.Values];
        }
    }

    public AircraftState? Find(string id)
    {
        lock (_lock)
        {
            return _aircraft.GetValueOrDefault(id);
        }
    }

    public void Update(AircraftState update)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Id);

        lock (_lock)
        {
            _aircraft[update.Id] = _aircraft.TryGetValue(update.Id, out var known) ? Combine(known, update) : update;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Merge(string fromId, string intoId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fromId);
        ArgumentException.ThrowIfNullOrWhiteSpace(intoId);
        if (string.Equals(fromId, intoId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_lock)
        {
            if (!_aircraft.Remove(fromId, out var old))
            {
                return;
            }

            old = old with { Id = intoId };
            _aircraft[intoId] = _aircraft.TryGetValue(intoId, out var into) ? Combine(into, old) : old;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The newer of the two states wins where both know a field; the older one only fills gaps.
    /// Bursts are demodulated in parallel, so an older one can arrive after a newer one.
    /// </summary>
    private static AircraftState Combine(AircraftState known, AircraftState update)
    {
        var (newer, older) = update.LastSeen >= known.LastSeen ? (update, known) : (known, update);
        return known with
        {
            LastSeen = newer.LastSeen,
            Registration = newer.Registration ?? older.Registration,
            Flight = newer.Flight ?? older.Flight,
            Position = newer.Position ?? older.Position,
            GroundStationId = newer.GroundStationId ?? older.GroundStationId,
        };
    }

    public int RemoveStale(DateTimeOffset cutoff)
    {
        int removed;
        lock (_lock)
        {
            var stale = _aircraft.Values.Where(a => a.LastSeen < cutoff).Select(a => a.Id).ToList();
            foreach (var id in stale)
            {
                _aircraft.Remove(id);
            }

            removed = stale.Count;
        }

        if (removed > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }
}
