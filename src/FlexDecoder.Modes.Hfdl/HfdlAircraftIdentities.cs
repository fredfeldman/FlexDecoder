
namespace FlexDecoder.Modes.Hfdl;

/// <summary>What one PDU told us about one aircraft.</summary>
/// <param name="Key">Tracker key: ICAO address in hex when known, else flight, else registration.</param>
/// <param name="PreviousKey">
/// The key this aircraft was reported under before, when it has just changed (e.g. its ICAO
/// address was learned): the tracker should merge that entry into <paramref name="Key"/>.
/// </param>
public sealed record HfdlAircraftUpdate(
    string Key,
    string? Icao,
    string? Registration,
    string? Flight,
    HfdlAircraftPosition? Position,
    int? GroundStationId,
    string? PreviousKey = null)
{
    public string DisplayName => Flight ?? Registration ?? Icao ?? Key;
}

/// <summary>
/// HFDL addresses aircraft by a one-octet ID that a ground station assigns at logon and that is
/// only meaningful on that station's frequency. This remembers, per frequency and ID, the ICAO
/// address (from logons), flight (performance and frequency data, ACARS downlinks) and
/// registration (ACARS), so later PDUs can be tied to an aircraft. Thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// IDs are handed to other aircraft, and the logon that does so is often not heard. So an ID is
/// taken to belong to a new aircraft when a logon brings another ICAO address, when performance
/// or frequency data bring another flight, or when ACARS brings another registration. When the
/// key an aircraft is tracked under changes (its address is learned), the update says so in
/// <see cref="HfdlAircraftUpdate.PreviousKey"/>.
/// </para>
/// <para>
/// HFNPDUs carry the ICAO-style flight ("AVA256") and ACARS the airline-code style ("AV0256"),
/// so the two are kept apart: the HFNPDU one is shown and keyed on when known.
/// </para>
/// </remarks>
public sealed class HfdlAircraftIdentities
{
    private static readonly TimeSpan Forget = TimeSpan.FromHours(2);

    private readonly Lock _lock = new();
    private readonly Dictionary<(int Khz, int Gs, int Id), Identity> _byId = [];

    /// <summary>Records what <paramref name="pdu"/> says and returns an update for each aircraft it mentions with something known.</summary>
    public IReadOnlyList<HfdlAircraftUpdate> Learn(double khz, HfdlPdu pdu, DateTimeOffset? now = null)
    {
        if (pdu is not HfdlMpdu mpdu)
        {
            return [];
        }

        var at = now ?? DateTimeOffset.UtcNow;
        var updates = new List<HfdlAircraftUpdate>();
        lock (_lock)
        {
            foreach (var lpdu in mpdu.Lpdus.Where(l => l.CrcOk))
            {
                var id = lpdu.AssignedAircraftId ?? lpdu.AircraftId;
                var key = (Khz: (int)Math.Round(khz), Gs: mpdu.GroundStationId, Id: id);

                if (lpdu.Type is HfdlLpduType.LogoffRequest or HfdlLpduType.LogonDenied)
                {
                    // Often sent to the broadcast ID with the aircraft's ICAO address: forget that aircraft wherever it is.
                    _byId.Remove(key);
                    if (lpdu.IcaoAddress is { } gone)
                    {
                        var hex = gone.ToString("X6");
                        foreach (var k in _byId.Where(e => e.Key.Khz == key.Khz && e.Key.Gs == key.Gs && e.Value.Icao == hex)
                                     .Select(e => e.Key).ToList())
                        {
                            _byId.Remove(k);
                        }
                    }

                    continue;
                }

                if (!_byId.TryGetValue(key, out var who) || at - who.Seen > Forget)
                {
                    who = new Identity();
                    _byId[key] = who;
                }

                // Another aircraft on this ID: start afresh, so nothing of the last one carries over.
                void Reassigned()
                {
                    who = new Identity();
                    _byId[key] = who;
                }

                if (lpdu.Type is HfdlLpduType.LogonConfirm or HfdlLpduType.LogonResumeConfirm or HfdlLpduType.LogonResume
                    && lpdu.IcaoAddress is { } icao)
                {
                    var hex = icao.ToString("X6");
                    // Without an address yet, what was heard on this ID is taken to be this aircraft's.
                    if (who.Icao is not null && who.Icao != hex)
                    {
                        Reassigned();
                    }

                    who.Icao = hex;
                }

                HfdlAircraftPosition? position = null;
                switch (lpdu.Network)
                {
                    case HfnPerformanceData p:
                        LearnHfnFlight(Clean(p.FlightId));
                        position = p.Position;
                        break;
                    case HfnFrequencyData f:
                        LearnHfnFlight(Clean(f.FlightId));
                        position = f.Position;
                        break;
                    case HfnEnvelopedData { Acars: { CrcOk: true } a }:
                        var registration = Clean(a.Tail);
                        if (registration is not null && who.Registration is not null && registration != who.Registration)
                        {
                            Reassigned();
                        }

                        who.Registration = registration ?? who.Registration;
                        who.AcarsFlight = Clean(a.FlightId) ?? who.AcarsFlight;
                        position = ApplicationPosition(a, at);
                        break;
                }

                void LearnHfnFlight(string? flight)
                {
                    if (flight is not null && who.HfnFlight is not null && flight != who.HfnFlight)
                    {
                        Reassigned();
                    }

                    who.HfnFlight = flight ?? who.HfnFlight;
                }

                who.Seen = at;
                if (position is not null && (!double.IsFinite(position.Latitude) || !double.IsFinite(position.Longitude)
                    || Math.Abs(position.Latitude) >= 90 || Math.Abs(position.Longitude) > 180
                    || (position.Latitude == 0 && position.Longitude == 0)))
                {
                    position = null;
                }

                var trackerKey = who.Icao ?? who.Flight ?? who.Registration;
                if (trackerKey is not null)
                {
                    var previous = who.TrackerKey is { } k && k != trackerKey ? k : null;
                    who.TrackerKey = trackerKey;
                    updates.Add(new HfdlAircraftUpdate(trackerKey, who.Icao, who.Registration, who.Flight, position, mpdu.GroundStationId, previous));
                }
            }
        }

        return updates;
    }

    /// <summary>Position from an ADS-C report or a CPDLC position report in a downlink, if any.</summary>
    public static HfdlAircraftPosition? ApplicationPosition(AcarsMessage a, DateTimeOffset at)
    {
        if (!a.IsDownlink || a.DecodeApplication() is not { CrcOk: true } app)
        {
            return null;
        }

        var now = at.UtcDateTime.TimeOfDay;
        if (app.Adsc?.Position is { } r)
        {
            // ADS-C gives seconds past the hour: take the latest such time not after now.
            var time = TimeSpan.FromHours(Math.Floor(now.TotalHours)) + TimeSpan.FromSeconds(r.SecondsPastHour);
            if (time > now + TimeSpan.FromMinutes(5))
            {
                time -= TimeSpan.FromHours(1);
            }

            return new HfdlAircraftPosition(r.Latitude, r.Longitude, time < TimeSpan.Zero ? time + TimeSpan.FromDays(1) : time);
        }

        if (app.Cpdlc?.Position is { } p)
        {
            return new HfdlAircraftPosition(p.Latitude, p.Longitude, p.Time ?? now);
        }

        return null;
    }

    private static string? Clean(string? s)
    {
        var t = s?.Trim().Trim('.');
        return string.IsNullOrEmpty(t) ? null : t;
    }

    private sealed class Identity
    {
        public string? Icao { get; set; }

        /// <summary>ICAO-style flight from performance or frequency data, e.g. "AVA256".</summary>
        public string? HfnFlight { get; set; }

        /// <summary>Airline-code-style flight from ACARS, e.g. "AV0256".</summary>
        public string? AcarsFlight { get; set; }

        public string? Flight => HfnFlight ?? AcarsFlight;

        public string? Registration { get; set; }

        /// <summary>The key this aircraft was last reported to the tracker under.</summary>
        public string? TrackerKey { get; set; }

        public DateTimeOffset Seen { get; set; }
    }
}
