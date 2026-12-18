using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Ais;

/// <summary>A station heard on AIS: what its position reports and its static data said, merged.</summary>
/// <param name="Mmsi">Its MMSI (the key), nine digits.</param>
/// <param name="Kind">"Class A", "Class B", "Base station", "AtoN", "SAR aircraft", "AIS-SART" …</param>
/// <param name="Track">Positions so far, oldest first, the last one included.</param>
public sealed record Vessel(
    string Mmsi,
    string Kind,
    string? Name,
    string? Callsign,
    uint? Imo,
    int? ShipType,
    string? Destination,
    double? DraughtM,
    AisDimensions? Dimensions,
    GeoPosition? Position,
    IReadOnlyList<GeoPosition> Track,
    double? SpeedKn,
    double? CourseDeg,
    int? HeadingDeg,
    int? NavStatus,
    int? AltitudeM,
    bool Alert,
    AisMessage Last,
    DateTimeOffset FirstHeard,
    DateTimeOffset LastHeard,
    DateTimeOffset? PositionHeard,
    int Messages)
{
    /// <summary>Its name if known, else its MMSI.</summary>
    public string Label => string.IsNullOrEmpty(Name) ? Mmsi : Name;

    /// <summary>A position report from a fixed station (base station or aid to navigation).</summary>
    public bool IsFixed => Kind is "Base station" or "AtoN";
}

/// <summary>
/// Keeps every AIS station heard, with its last position, track and static data, for the map and
/// lists. Stations not heard for <see cref="MaxAge"/> are dropped. Safe to call from decoder threads.
/// </summary>
public sealed class VesselTracker
{
    /// <summary>How long a station stays without being heard.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    public const int MaxVessels = 5000;

    public const int MaxTrackPoints = 500;

    /// <summary>A new track point once the vessel has moved this far, m.</summary>
    private const double TrackStepM = 30;

    private readonly object _lock = new();
    private readonly Dictionary<string, Vessel> _vessels = new(StringComparer.Ordinal);

    /// <summary>Raised (on the caller's thread) after a station is added, updated or removed.</summary>
    public event EventHandler? Changed;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _vessels.Count;
            }
        }
    }

    public void Add(AisReception reception)
    {
        var m = reception.Message;
        if (m.Mmsi == 0)
        {
            return;
        }

        // Messages that are about another station, or that only address one, do not describe the sender's state.
        if (m.Type is 7 or 10 or 13 or 15 or 16 or 20 or 22 or 23 or 25 or 26)
        {
            return;
        }

        GeoPosition? position = m.HasPosition && m.Type != 17 ? new GeoPosition(m.Latitude!.Value, m.Longitude!.Value) : null;
        var t = reception.Time;
        lock (_lock)
        {
            if (_vessels.TryGetValue(m.MmsiText, out var old))
            {
                var track = old.Track;
                if (position is { } p && (track.Count == 0 || Distance(track[^1], p) >= TrackStepM))
                {
                    var list = new List<GeoPosition>(Math.Min(track.Count + 1, MaxTrackPoints));
                    list.AddRange(track.Count >= MaxTrackPoints ? track.Skip(track.Count - MaxTrackPoints + 1) : track);
                    list.Add(p);
                    track = list;
                }

                var kind = KeepKind(old.Kind, m.StationKind);
                _vessels[m.MmsiText] = old with
                {
                    Kind = kind,
                    Name = m.Name ?? old.Name,
                    Callsign = m.Callsign ?? old.Callsign,
                    Imo = m.Imo ?? old.Imo,
                    ShipType = m.ShipType ?? old.ShipType,
                    Destination = m.Destination ?? old.Destination,
                    DraughtM = m.DraughtM ?? old.DraughtM,
                    Dimensions = m.Dimensions ?? old.Dimensions,
                    Position = position ?? old.Position,
                    Track = track,
                    SpeedKn = position is null ? old.SpeedKn : m.SpeedKn,
                    CourseDeg = position is null ? old.CourseDeg : m.CourseDeg,
                    HeadingDeg = position is null ? old.HeadingDeg : m.HeadingDeg,
                    NavStatus = m.NavStatus ?? old.NavStatus,
                    AltitudeM = m.AltitudeM ?? old.AltitudeM,
                    Alert = m.StationKind is "AIS-SART" or "MOB device" or "EPIRB-AIS" || (m.NavStatus ?? old.NavStatus) == 14,
                    Last = m,
                    LastHeard = t > old.LastHeard ? t : old.LastHeard,
                    PositionHeard = position is null ? old.PositionHeard : t,
                    Messages = old.Messages + 1,
                };
            }
            else
            {
                _vessels[m.MmsiText] = new Vessel(m.MmsiText, m.StationKind, m.Name, m.Callsign, m.Imo, m.ShipType, m.Destination,
                    m.DraughtM, m.Dimensions, position, position is { } p ? [p] : [], m.SpeedKn, m.CourseDeg, m.HeadingDeg,
                    m.NavStatus, m.AltitudeM, m.IsAlert, m, t, t, position is null ? null : t, 1);
                if (_vessels.Count > MaxVessels)
                {
                    foreach (var v in _vessels.Values.OrderBy(v => v.LastHeard).Take(_vessels.Count - MaxVessels).ToList())
                    {
                        _vessels.Remove(v.Mmsi);
                    }
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops stations not heard since <paramref name="now"/> − <see cref="MaxAge"/>.</summary>
    public int Expire(DateTimeOffset now)
    {
        int removed;
        lock (_lock)
        {
            var old = _vessels.Values.Where(v => v.LastHeard < now - MaxAge).Select(v => v.Mmsi).ToList();
            old.ForEach(id => _vessels.Remove(id));
            removed = old.Count;
        }

        if (removed > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    public Vessel? Find(string mmsi)
    {
        lock (_lock)
        {
            return _vessels.GetValueOrDefault(mmsi);
        }
    }

    /// <summary>Every station, most recently heard first.</summary>
    public IReadOnlyList<Vessel> Snapshot()
    {
        lock (_lock)
        {
            return [.. _vessels.Values.OrderByDescending(v => v.LastHeard)];
        }
    }

    /// <summary>A static-data message says "Class A"; a later safety message should not turn it into "Station".</summary>
    private static string KeepKind(string old, string now) =>
        now is "Station" ? old : old is "AIS-SART" or "MOB device" or "EPIRB-AIS" ? old : now;

    private static double Distance(GeoPosition a, GeoPosition b)
    {
        const double r = 6_371_000;
        var dLat = (b.Latitude - a.Latitude) * Math.PI / 180;
        var dLon = (b.Longitude - a.Longitude) * Math.PI / 180 * Math.Cos(a.Latitude * Math.PI / 180);
        return r * Math.Sqrt((dLat * dLat) + (dLon * dLon));
    }
}
