using FlexDecoder.Core.Model;

namespace FlexDecoder.Core.GroundStations;

/// <summary>What has been heard of one ground station (this session and, restored, before).</summary>
/// <param name="LastHeard">Last squitter or frame from it.</param>
/// <param name="LastHeardKhz">Frequency it was last heard on.</param>
/// <param name="InUseKhz">Frequencies its latest squitter (from it or a neighbour) said are in use.</param>
/// <param name="InUseTime">When that squitter was heard.</param>
/// <param name="LearnedKhz">Frequencies it was heard on that are not in the system table.</param>
public sealed record GroundStationActivity(
    int Id,
    DateTimeOffset? LastHeard,
    double? LastHeardKhz,
    IReadOnlyList<double> InUseKhz,
    DateTimeOffset? InUseTime,
    IReadOnlyList<double> LearnedKhz);

public interface IGroundStationDirectory
{
    IReadOnlyList<GroundStation> Stations { get; }

    GroundStation? Find(int id);

    /// <summary>Every HFDL frequency in use, kHz, ascending: the system table's and those learned on the air.</summary>
    IReadOnlyList<double> AllFrequenciesKhz { get; }

    /// <summary>Stations assigned the given frequency, or heard on it (several may share one).</summary>
    IReadOnlyList<GroundStation> StationsOn(double khz);

    /// <summary>Version of the system table the station list comes from.</summary>
    int SystemTableVersion { get; }

    /// <summary>Highest system-table version announced in squitters, if one has been heard.</summary>
    int? AnnouncedSystemTableVersion { get; }

    /// <summary>What has been heard of the station.</summary>
    GroundStationActivity Activity(int id);

    /// <summary>The station was heard on a frequency (a frequency not in its list is learned).</summary>
    /// <returns>Whether the frequency was new for the station.</returns>
    bool Heard(int id, double khz, DateTimeOffset time);

    /// <summary>A squitter said which of the station's system-table frequencies are in use (bit i = i-th frequency).</summary>
    /// <param name="systemTableVersion">The table the squitter's indexes refer to: ignored unless it is <see cref="SystemTableVersion"/>.</param>
    /// <returns>The frequencies in use, or empty if the indexes could not be applied.</returns>
    IReadOnlyList<double> InUse(int id, uint frequencyMask, int systemTableVersion, DateTimeOffset time);

    /// <summary>A squitter announced the current system-table version.</summary>
    void Announced(int systemTableVersion);

    /// <summary>
    /// A system table was received. Applied if it is newer than the one in use: it replaces the
    /// station list (names kept by ID), and frequencies learned that it now lists stop counting as learned.
    /// </summary>
    /// <returns>Whether it was applied.</returns>
    bool Apply(SystemTable table);

    /// <summary>Raised when a frequency is learned or a new system table is applied (the list of frequencies changed).</summary>
    event EventHandler? FrequenciesChanged;

    /// <summary>Raised when a new system table is applied (<see cref="Stations"/> was replaced).</summary>
    event EventHandler? SystemTableChanged;
}
