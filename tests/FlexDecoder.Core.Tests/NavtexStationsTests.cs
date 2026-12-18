using FlexDecoder.Core.Frequencies;

namespace FlexDecoder.Core.Tests;

public sealed class NavtexStationsTests
{
    [Fact]
    public void Bundled_list_covers_every_navtex_frequency()
    {
        var all = NavtexStations.All;

        Assert.True(all.Count > 200);
        Assert.Equal([424, 490, 518, 4209.5], all.Select(s => s.Khz).Distinct().Order());
        Assert.All(all, s => Assert.Matches("^[A-X]$", s.Id));
        Assert.All(all.Where(s => s.Lat is not null), s =>
        {
            Assert.InRange(s.Lat!.Value, -90, 90);
            Assert.InRange(s.Lon!.Value, -180, 180);
        });
    }

    [Theory]
    [InlineData('E', 518, 50.7, -1.3, "Niton")] // Isle of Wight
    [InlineData('E', 518, 40.7, -74.0, "Charleston")] // New York: NAVAREA IV, not Niton, though listed inactive
    [InlineData('F', 518, 40.7, -74.0, "Boston")]
    [InlineData('e', 490, 64.1, -21.9, "Saudanes")] // Reykjavik, national service
    public void A_letter_is_the_nearest_station_using_it_on_that_frequency(char id, double khz, double lat, double lon, string name)
    {
        var match = NavtexStations.Nearest(id, khz, lat, lon);

        Assert.NotNull(match);
        Assert.Equal(name, match.Station.Name);
        Assert.Contains($"{name} (", match.Label);
        Assert.Equal(match.Station.Active == false, match.Label.EndsWith("listed inactive", StringComparison.Ordinal));
    }

    [Fact]
    public void No_station_is_named_for_an_unlisted_letter_or_frequency() =>
        Assert.Null(NavtexStations.Nearest('E', 600, 50.7, -1.3));

    [Fact]
    public void Distance_is_great_circle_nautical_miles() =>
        Assert.InRange(NavtexStations.DistanceNm(0, 0, 0, 1), 59.9, 60.2);
}
