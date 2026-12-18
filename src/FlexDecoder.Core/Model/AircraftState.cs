namespace FlexDecoder.Core.Model;

/// <summary>
/// What is currently known about one aircraft. HFDL messages each carry only part of this,
/// so <see cref="Tracking.AircraftTracker"/> merges updates into the last known state.
/// </summary>
/// <param name="Id">Stable key: the ICAO 24-bit address in hex when known.</param>
/// <param name="GroundStationId">The ground station the aircraft was last heard on or logged on to.</param>
public sealed record AircraftState(
    string Id,
    DateTimeOffset LastSeen,
    string? Registration = null,
    string? Flight = null,
    GeoPosition? Position = null,
    int? GroundStationId = null)
{
    /// <summary>The best short label: flight number, else registration, else ID.</summary>
    public string DisplayName => Flight ?? Registration ?? Id;
}
