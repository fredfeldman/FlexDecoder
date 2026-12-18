using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;

namespace FlexDecoder.Core.Tests;

public sealed class GroundStationAndPositionTests
{
    [Fact]
    public void Built_in_table_loads_with_unique_ids()
    {
        var directory = new BuiltInGroundStationDirectory();

        Assert.NotEmpty(directory.Stations);
        Assert.Equal(directory.Stations.Count, directory.Stations.Select(s => s.Id).Distinct().Count());
        Assert.All(directory.Stations, s => Assert.False(string.IsNullOrWhiteSpace(s.Name)));
    }

    [Fact]
    public void Find_returns_station_or_null()
    {
        var directory = new BuiltInGroundStationDirectory();
        var first = directory.Stations[0];

        Assert.Same(first, directory.Find(first.Id));
        Assert.Null(directory.Find(-1));
    }

    [Theory]
    [InlineData(51.4712, -0.4543, "51.47° N, 0.45° W")]
    [InlineData(-33.9, 151.2, "33.90° S, 151.20° E")]
    [InlineData(0, 0, "0.00° N, 0.00° E")]
    public void Position_formats_with_hemispheres(double lat, double lon, string expected)
    {
        Assert.Equal(expected, new GeoPosition(lat, lon).ToString());
    }

    [Theory]
    [InlineData(91, 0)]
    [InlineData(-91, 0)]
    [InlineData(0, 181)]
    [InlineData(0, -181)]
    [InlineData(double.NaN, 0)]
    public void Position_rejects_out_of_range_values(double lat, double lon)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoPosition(lat, lon));
    }
}
