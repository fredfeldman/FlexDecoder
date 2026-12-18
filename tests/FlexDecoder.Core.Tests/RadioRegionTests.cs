using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Core.Tests;

public sealed class RadioRegionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private JsonSettingsService Settings() => new(SettingsPath, NullLogger<JsonSettingsService>.Instance);

    private FrequencyDatabase Create() => new(new BuiltInGroundStationDirectory(), Settings());

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("US", RadioRegion.Americas)]
    [InlineData("ca", RadioRegion.Americas)]
    [InlineData("BR", RadioRegion.Americas)]
    [InlineData("GL", RadioRegion.Americas)]
    [InlineData("DE", RadioRegion.EuropeAfrica)]
    [InlineData("ZA", RadioRegion.EuropeAfrica)]
    [InlineData("RU", RadioRegion.EuropeAfrica)]
    [InlineData("MN", RadioRegion.EuropeAfrica)]
    [InlineData("SA", RadioRegion.EuropeAfrica)]
    [InlineData("IR", RadioRegion.AsiaPacific)]
    [InlineData("JP", RadioRegion.AsiaPacific)]
    [InlineData("AU", RadioRegion.AsiaPacific)]
    [InlineData("NZ", RadioRegion.AsiaPacific)]
    [InlineData("GU", RadioRegion.AsiaPacific)]
    [InlineData("ZZ", RadioRegion.All)]
    [InlineData("IV", RadioRegion.All)]
    [InlineData("", RadioRegion.All)]
    [InlineData("001", RadioRegion.All)]
    [InlineData(null, RadioRegion.All)]
    public void Countries_map_to_their_itu_region(string? iso2, RadioRegion region) =>
        Assert.Equal(region, RadioRegions.FromCountry(iso2));

    [Fact]
    public void A_chosen_region_wins_over_windows()
    {
        Assert.Equal(RadioRegion.AsiaPacific, RadioRegions.Resolve(RadioRegion.AsiaPacific));
        Assert.Equal(RadioRegions.FromWindows, RadioRegions.Resolve(null));
    }

    [Fact]
    public void The_region_is_saved_as_text_and_defaults_to_windows()
    {
        var settings = Settings();
        Assert.Null(settings.Current.Region);
        settings.Current.Region = RadioRegion.EuropeAfrica;
        settings.Save();
        Assert.Contains("\"EuropeAfrica\"", File.ReadAllText(SettingsPath));
        Assert.Equal(RadioRegion.EuropeAfrica, Settings().Current.Region);
    }

    [Fact]
    public void Entries_name_their_regions_or_inherit_their_groups()
    {
        var all = Create().All;
        Assert.Equal([RadioRegion.Americas, RadioRegion.AsiaPacific], all.Single(f => f.ModeId == "aprs" && f.FrequencyHz == 144_390_000).Regions);
        Assert.Equal([RadioRegion.EuropeAfrica], all.Single(f => f.ModeId == "aprs" && f.FrequencyHz == 144_800_000).Regions);
        Assert.Null(all.Single(f => f.ModeId == "aprs" && f.FrequencyHz == 145_825_000).Regions);
        Assert.All(all.Where(f => f.ModeId == "same"), f => Assert.Equal([RadioRegion.Americas], f.Regions));
        Assert.All(all.Where(f => f.ModeId is "ais" or "dsc-vhf" or "vdl2" or "hfdl" or "navtex" or "wefax" or "ft8"),
            f => Assert.Null(f.Regions));
    }

    private static List<double> Khz(IFrequencyDatabase db, string mode, RadioRegion region) =>
        [.. db.AutoChannels(mode, region).Select(hz => hz / 1e3)];

    [Fact]
    public void Aprs_channels_by_region()
    {
        var db = Create();
        Assert.Equal([144390, 144930, 145570, 145825], Khz(db, "aprs", RadioRegion.Americas));
        Assert.Equal([144800, 145825], Khz(db, "aprs", RadioRegion.EuropeAfrica));
        Assert.Equal([144390, 144575, 144640, 144660, 145175, 145825], Khz(db, "aprs", RadioRegion.AsiaPacific));
        Assert.Equal(9, Khz(db, "aprs", RadioRegion.All).Count);
    }

    [Fact]
    public void Acars_channels_by_region()
    {
        var db = Create();
        var americas = Khz(db, "acars-vhf", RadioRegion.Americas);
        Assert.Contains(131550, americas);
        Assert.Contains(129125, americas);
        Assert.DoesNotContain(131725, americas);
        Assert.Equal([131525, 131550, 131725, 131825], Khz(db, "acars-vhf", RadioRegion.EuropeAfrica));
        Assert.Equal([131550], Khz(db, "acars-vhf", RadioRegion.AsiaPacific));
    }

    [Fact]
    public void Pager_channels_by_region()
    {
        var db = Create();
        Assert.Equal([439987.5], Khz(db, "pocsag", RadioRegion.Americas));
        Assert.Equal([148337.5, 439987.5, 450325, 450375], Khz(db, "pocsag", RadioRegion.AsiaPacific));
        var europe = Khz(db, "pocsag", RadioRegion.EuropeAfrica);
        Assert.Equal(15, europe.Count);
        Assert.Contains(466075, europe);
        Assert.DoesNotContain(450325, europe);
    }

    [Fact]
    public void Noaa_weather_radio_only_in_the_americas()
    {
        var db = Create();
        Assert.Equal(7, Khz(db, "same", RadioRegion.Americas).Count);
        Assert.Empty(Khz(db, "same", RadioRegion.EuropeAfrica));
        Assert.Empty(Khz(db, "same", RadioRegion.AsiaPacific));
        Assert.Equal(7, Khz(db, "same", RadioRegion.All).Count);
    }

    [Fact]
    public void Worldwide_channels_in_every_region()
    {
        var db = Create();
        foreach (var region in Enum.GetValues<RadioRegion>())
        {
            Assert.Equal([156775, 156825, 161975, 162025], Khz(db, "ais", region));
            Assert.Equal(Khz(db, "wefax", RadioRegion.All), Khz(db, "wefax", region));
        }
    }

    [Fact]
    public void Bookmarks_have_no_region_and_are_used_everywhere()
    {
        var db = Create();
        db.AddBookmark(new KnownFrequency(162_400_000, "same", "My NWR", ModeCategory.Weather, 0, 16_000, IsBookmark: true));
        Assert.Contains(162_400_000, db.AutoChannels("same", RadioRegion.EuropeAfrica));
    }

    [Fact]
    public void Wefax_auto_channels_are_signal_centres()
    {
        var db = Create();
        var centres = db.AutoChannels("wefax", RadioRegion.All, centres: true);
        Assert.Equal([.. db.All.Where(f => f.ModeId == "wefax").Select(f => f.CentreHz).Distinct().Order()], centres);
    }
}
