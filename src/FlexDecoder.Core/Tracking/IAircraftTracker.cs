using FlexDecoder.Core.Model;

namespace FlexDecoder.Core.Tracking;

/// <summary>The current set of aircraft heard. Safe to use from any thread.</summary>
public interface IAircraftTracker
{
    /// <summary>Raised after any change, on the thread that made it.</summary>
    event EventHandler? Changed;

    IReadOnlyList<AircraftState> Snapshot();

    AircraftState? Find(string id);

    /// <summary>
    /// Merges <paramref name="update"/> into the known state for its ID: fields that are
    /// null in the update keep their previous values, and an update older than the known
    /// state (it was processed late) only fills fields that are still unknown.
    /// </summary>
    void Update(AircraftState update);

    /// <summary>
    /// The aircraft known as <paramref name="fromId"/> is the one known as <paramref name="intoId"/>
    /// (e.g. its ICAO address was learned): merges the first entry into the second and removes it.
    /// </summary>
    void Merge(string fromId, string intoId);

    /// <summary>Removes aircraft last seen before <paramref name="cutoff"/>; returns how many.</summary>
    int RemoveStale(DateTimeOffset cutoff);
}
