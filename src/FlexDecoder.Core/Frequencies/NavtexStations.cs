using System.Text.Json;

namespace FlexDecoder.Core.Frequencies;

/// <summary>A NAVTEX transmitter from the bundled list (<c>Data/navtex-stations.json</c>).</summary>
/// <param name="Navarea">NAVAREA number, 1–16.</param>
/// <param name="Khz">Transmit frequency: 518, 490, 424 or 4209.5 kHz.</param>
/// <param name="Id">B1 identity letter, A–X.</param>
/// <param name="Country">Operator, as the source gives it (mostly ITU country symbols).</param>
/// <param name="Lat">Antenna latitude, degrees; null when the source gives no position.</param>
/// <param name="Lon">Antenna longitude, degrees.</param>
/// <param name="Times">Transmission times as listed (UTC).</param>
/// <param name="Active">Whether the source marks it active; null when it does not say.</param>
public sealed record NavtexStation(int Navarea, double Khz, string Id, string Name, string Country, double? Lat, double? Lon, string Times, bool? Active);

/// <summary>A station a B1 letter is taken to be, and how far it is from the receiver.</summary>
public sealed record NavtexStationMatch(NavtexStation Station, double DistanceNm)
{
    /// <summary>For display, e.g. "Niton (GBR), 140 NM".</summary>
    public string Label => $"{Station.Name} ({Station.Country}), {DistanceNm:0} NM{(Station.Active == false ? ", listed inactive" : "")}";
}

/// <summary>
/// The bundled NAVTEX transmitters. B1 letters are reused in every NAVAREA, so a letter names a
/// station only together with where it was heard: the nearest transmitter with that letter on that
/// frequency.
/// </summary>
public static class NavtexStations
{
    private const string ResourceName = "FlexDecoder.Core.Data.navtex-stations.json";

    private const double EarthRadiusNm = 3440.065;

    private static readonly Lazy<IReadOnlyList<NavtexStation>> Bundled = new(Load);

    public static IReadOnlyList<NavtexStation> All => Bundled.Value;

    /// <summary>
    /// The nearest station sending <paramref name="id"/> on <paramref name="khz"/> (within 0.5 kHz) to the
    /// receiver at <paramref name="lat"/>, <paramref name="lon"/>. A station the source marks inactive is
    /// still taken when it is nearest (its <see cref="NavtexStationMatch.Label"/> says so): the list's
    /// status lags, and a far active station is the less likely sender. Null when none is listed.
    /// </summary>
    public static NavtexStationMatch? Nearest(char id, double khz, double lat, double lon) =>
        All
            .Where(s => s.Id[0] == char.ToUpperInvariant(id) && Math.Abs(s.Khz - khz) < 0.5 && s.Lat is not null && s.Lon is not null)
            .Select(s => new NavtexStationMatch(s, DistanceNm(lat, lon, s.Lat!.Value, s.Lon!.Value)))
            .MinBy(m => m.DistanceNm);

    /// <summary>Great-circle distance in nautical miles.</summary>
    public static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
    {
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = (Math.Sin(dLat / 2) * Math.Sin(dLat / 2))
            + (Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2));
        return 2 * EarthRadiusNm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static IReadOnlyList<NavtexStation> Load()
    {
        using var stream = typeof(NavtexStations).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        var file = JsonSerializer.Deserialize<FileModel>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is empty.");
        return file.Stations;
    }

    private sealed record FileModel(List<NavtexStation> Stations);
}
