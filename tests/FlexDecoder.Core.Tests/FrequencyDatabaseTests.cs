using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Core.Tests;

public sealed class FrequencyDatabaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private FrequencyDatabase Create() =>
        new(new BuiltInGroundStationDirectory(), new JsonSettingsService(SettingsPath, NullLogger<JsonSettingsService>.Instance));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Bundled_wefax_schedule_is_on_bundled_wefax_frequencies()
    {
        var wefax = Create().All.Where(f => f.ModeId == "wefax").ToList();
        var schedule = WefaxSettings.NewDefaultSchedule();

        Assert.Equal(360, schedule.Count);
        Assert.All(schedule, e =>
        {
            Assert.Matches(@"^([01]\d|2[0-3]):[0-5]\d$", e.UtcTime);
            Assert.False(string.IsNullOrWhiteSpace(e.Title));
            Assert.Contains(wefax, f => f.FrequencyHz == e.FrequencyKhz * 1e3 && f.Name == e.Station);
        });
        Assert.Contains(schedule, e => e.Station == "NOAA Point Reyes (NMC)" && e.UtcTime == "01:40" && e.Title == "TEST PATTERN");
        Assert.NotSame(schedule[0], WefaxSettings.NewDefaultSchedule()[0]);
    }

    [Fact]
    public void Bundled_list_has_maritime_weather_and_hfdl_entries()
    {
        var all = Create().All;

        Assert.Contains(all, f => f.ModeId == "navtex" && f.FrequencyHz == 518_000 && f.Category == ModeCategory.Maritime);
        Assert.Contains(all, f => f.ModeId == "dsc" && f.FrequencyHz == 8_414_500);
        Assert.Contains(all, f => f.ModeId == "wefax" && f.FrequencyHz == 7_880_000);
        var hfdl = Assert.Single(all, f => f.ModeId == "hfdl" && f.FrequencyHz == 13_276_000);
        Assert.Equal(13_277_440, hfdl.CentreHz);
        Assert.Contains("San Francisco", hfdl.Name);
        Assert.Equal(all.OrderBy(f => f.FrequencyHz), all);
    }

    [Fact]
    public void Bundled_list_has_sitorb_and_stanag4285_entries()
    {
        var all = Create().All;

        var sitor = Assert.Single(all, f => f.ModeId == "sitorb" && f.FrequencyHz == 8_416_500);
        Assert.Equal(8_416_500, sitor.CentreHz);
        Assert.Equal(ModeCategory.Maritime, sitor.Category);
        var stanag = Assert.Single(all, f => f.ModeId == "stanag4285" && f.FrequencyHz == 6_406_000);
        Assert.Equal(6_407_800, stanag.CentreHz);
        Assert.Equal(ModeCategory.Military, stanag.Category);
        Assert.DoesNotContain(all, f => f.ModeId == "time" && f.Name.Contains("CHU"));
    }

    [Fact]
    public void Between_selects_by_signal_centre()
    {
        var db = Create();

        var found = db.Between(14_109_000, 14_111_000);

        // ALE on 14109 kHz dial is centred 1625 Hz higher.
        Assert.Contains(found, f => f.ModeId == "ale" && f.FrequencyHz == 14_109_000);
        Assert.DoesNotContain(db.Between(14_105_000, 14_109_500), f => f.ModeId == "ale" && f.FrequencyHz == 14_109_000);
    }

    [Fact]
    public void Bookmarks_are_saved_and_can_be_removed()
    {
        var db = Create();
        var changes = 0;
        db.Changed += (_, _) => changes++;
        var mark = new KnownFrequency(9_999_000, "carrier", "Test beacon", ModeCategory.Test, 0, 500);

        db.AddBookmark(mark);

        var reloaded = Create();
        var saved = Assert.Single(reloaded.All, f => f.IsBookmark);
        Assert.Equal("Test beacon", saved.Name);

        Assert.True(reloaded.RemoveBookmark(saved));
        Assert.DoesNotContain(Create().All, f => f.IsBookmark);
        Assert.False(reloaded.RemoveBookmark(reloaded.All.First()));
        Assert.Equal(1, changes);
    }
}
