namespace FlexDecoder.Core.Model;

/// <summary>An HFDL ground station, identified by its HFDL ground-station ID.</summary>
public sealed record GroundStation(int Id, string Name, GeoPosition Position)
{
    /// <summary>
    /// Frequencies the station is assigned (published, kHz), in system-table order: squitters and
    /// performance data refer to them by index into this list.
    /// </summary>
    public IReadOnlyList<double> FrequenciesKhz { get; init; } = [];
}
