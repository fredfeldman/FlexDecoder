using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Aprs;

/// <summary>An APRS station, object or item heard.</summary>
/// <param name="Id">Callsign (with SSID) of the station, or the object or item name.</param>
/// <param name="IsObject">True for an object or item.</param>
/// <param name="Position">Its last reported position, if it has sent one.</param>
/// <param name="Track">Positions reported so far, oldest first, the last one included.</param>
/// <param name="Symbol">Symbol table and code, e.g. "/>", when given.</param>
/// <param name="SymbolName">The symbol's name, when known.</param>
/// <param name="LastPacket">The last packet heard from it (or about it, for an object or item).</param>
/// <param name="Raw">That packet as monitor text.</param>
/// <param name="ReportedBy">For an object or item, or relayed traffic: the station that sent the last packet.</param>
/// <param name="FirstHeard">When it was first heard.</param>
/// <param name="LastHeard">When it was last heard.</param>
/// <param name="PositionHeard">When its last position was heard.</param>
/// <param name="Packets">Packets heard from it.</param>
/// <param name="FrequencyHz">Channel the last packet came on.</param>
public sealed record AprsStation(
    string Id,
    bool IsObject,
    GeoPosition? Position,
    IReadOnlyList<GeoPosition> Track,
    string? Symbol,
    string? SymbolName,
    AprsPacket LastPacket,
    string Raw,
    string? ReportedBy,
    DateTimeOffset FirstHeard,
    DateTimeOffset LastHeard,
    DateTimeOffset? PositionHeard,
    int Packets,
    double FrequencyHz)
{
    /// <summary>The one-line summary of the last packet.</summary>
    public string Summary => LastPacket.Summary;
}

/// <summary>
/// Keeps every APRS station, object and item heard, with its last position and track, for the
/// map and the APRS page. A killed object or item is removed. Stations not heard for
/// <see cref="MaxAge"/> are dropped, and at most <see cref="MaxStations"/> are kept (the least
/// recently heard go first). Safe to call from decoder threads.
/// </summary>
public sealed class AprsStationTracker
{
    /// <summary>How long a station stays without being heard.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(3);

    public const int MaxStations = 2000;

    /// <summary>Positions kept per station for its track.</summary>
    public const int MaxTrackPoints = 100;

    private readonly object _lock = new();
    private readonly Dictionary<string, AprsStation> _stations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised (on the caller's thread) after a station is added, updated or removed.</summary>
    public event EventHandler? Changed;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _stations.Count;
            }
        }
    }

    /// <summary>Takes in a decoded packet; returns true when the list has changed.</summary>
    public bool Add(AprsReception reception)
    {
        var p = reception.Packet;
        if (p.Station.Length == 0)
        {
            return false;
        }

        bool changed;
        lock (_lock)
        {
            if (p.Killed)
            {
                changed = _stations.Remove(p.Station);
            }
            else
            {
                var sender = reception.Frame.Source.ToString();
                var reportedBy = p.IsObject || !string.Equals(sender, p.Station, StringComparison.OrdinalIgnoreCase)
                    ? sender
                    : null;
                var raw = reception.Frame.ToMonitorString();
                var time = reception.Time;
                var position = p.Position;

                if (_stations.TryGetValue(p.Station, out var old))
                {
                    var track = old.Track;
                    if (position is { } pos && (track.Count == 0 || track[^1] != pos))
                    {
                        var list = new List<GeoPosition>(Math.Min(track.Count + 1, MaxTrackPoints));
                        list.AddRange(track.Count >= MaxTrackPoints ? track.Skip(track.Count - MaxTrackPoints + 1) : track);
                        list.Add(pos);
                        track = list;
                    }

                    _stations[p.Station] = old with
                    {
                        Position = position ?? old.Position,
                        Track = track,
                        Symbol = p.Symbol ?? old.Symbol,
                        SymbolName = p.Symbol is not null ? p.SymbolName : old.SymbolName,
                        LastPacket = p,
                        Raw = raw,
                        ReportedBy = reportedBy,
                        LastHeard = time > old.LastHeard ? time : old.LastHeard,
                        PositionHeard = position is not null ? time : old.PositionHeard,
                        Packets = old.Packets + 1,
                        FrequencyHz = reception.FrequencyHz,
                    };
                }
                else
                {
                    _stations[p.Station] = new AprsStation(
                        p.Station, p.IsObject, position, position is { } pos ? [pos] : [], p.Symbol, p.SymbolName,
                        p, raw, reportedBy, time, time, position is not null ? time : null, 1, reception.FrequencyHz);
                    TrimToLimit();
                }

                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    /// <summary>Drops stations not heard since <paramref name="now"/> − <see cref="MaxAge"/>.</summary>
    public int Expire(DateTimeOffset now)
    {
        int removed;
        lock (_lock)
        {
            var cutoff = now - MaxAge;
            var old = _stations.Values.Where(s => s.LastHeard < cutoff).Select(s => s.Id).ToList();
            foreach (var id in old)
            {
                _stations.Remove(id);
            }

            removed = old.Count;
        }

        if (removed > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    public AprsStation? Find(string id)
    {
        lock (_lock)
        {
            return _stations.GetValueOrDefault(id);
        }
    }

    /// <summary>Every station, most recently heard first.</summary>
    public IReadOnlyList<AprsStation> Snapshot()
    {
        lock (_lock)
        {
            return [.. _stations.Values.OrderByDescending(s => s.LastHeard)];
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _stations.Clear();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void TrimToLimit()
    {
        if (_stations.Count <= MaxStations)
        {
            return;
        }

        foreach (var s in _stations.Values.OrderBy(s => s.LastHeard).Take(_stations.Count - MaxStations).ToList())
        {
            _stations.Remove(s.Id);
        }
    }
}
