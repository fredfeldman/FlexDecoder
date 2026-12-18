using FlexDecoder.Core.Model;

namespace FlexDecoder.Core.GroundStations;

/// <summary>One ground station as an HFDL system table gives it.</summary>
/// <param name="Id">Ground-station ID (1–127).</param>
/// <param name="UtcSync">The station is synchronised to UTC.</param>
/// <param name="SpduVersion">Squitter format version.</param>
/// <param name="FrequenciesKhz">Its frequencies in table order: squitter masks index them.</param>
/// <param name="MasterFrameSlots">Master-frame slot of each frequency.</param>
public sealed record SystemTableStation(
    int Id,
    bool UtcSync,
    GeoPosition Position,
    int SpduVersion,
    IReadOnlyList<double> FrequenciesKhz,
    IReadOnlyList<int> MasterFrameSlots);

/// <summary>An HFDL system table: every ground station and its frequencies, as broadcast by the ground stations.</summary>
public sealed record SystemTable(int Version, IReadOnlyList<SystemTableStation> Stations)
{
    /// <summary>Versions are 12 bits and wrap.</summary>
    public const int VersionCount = 4096;

    /// <summary>
    /// Whether <paramref name="candidate"/> is a later version than <paramref name="current"/>:
    /// ahead by less than half the version space, so a wrap from 4095 to 0 still counts as newer.
    /// </summary>
    public static bool IsNewer(int current, int candidate)
    {
        var ahead = ((candidate - current) % VersionCount + VersionCount) % VersionCount;
        return ahead != 0 && ahead < VersionCount / 2;
    }
}
