using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Modes.Hfdl;
using Xunit;

namespace FlexDecoder.Modes.Hfdl.Tests;

public sealed class HfdlFrequencyWatcherTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static HfdlReception Squitter(double khz, DateTimeOffset time, int sender, uint mask, int version = BuiltInGroundStationDirectory.BundledSystemTableVersion) =>
        new(time, khz, "test", new HfdlBurstResult(true, null, null, 0, 1, 1, 15, null), 20, TimeSpan.FromSeconds(1),
            new HfdlSquitter(sender, 0, false, false, HfdlChangeNote.None, 0, 0, 0, version,
                [new HfdlGroundStationStatus(sender, true, mask), new HfdlGroundStationStatus(4, true, 0b100), new HfdlGroundStationStatus(0, false, 0)]),
            []);

    [Fact]
    public void A_squitter_marks_its_station_heard_and_its_frequencies_in_use()
    {
        var stations = new BuiltInGroundStationDirectory();
        var watcher = new HfdlFrequencyWatcher(stations);

        // San Francisco (1): bit 2 = 13276 kHz, bit 5 = 8927 kHz. Riverhead (4): bit 2 = 13276 kHz.
        var notes = watcher.Apply(Squitter(13276, T0, 1, 0b100100));

        Assert.Contains(notes, n => n.Evidence == FrequencyEvidence.Heard && n.FrequencyHz == 13_276_000 && n.StationId == 1);
        Assert.Equal([13276, 8927], stations.Activity(1).InUseKhz);
        Assert.Equal([13276], stations.Activity(4).InUseKhz);
        Assert.Equal(T0, stations.Activity(1).LastHeard);
        Assert.Contains(notes, n => n.Evidence == FrequencyEvidence.InUse && n.FrequencyHz == 8_927_000);
    }

    [Fact]
    public void A_station_heard_off_its_list_has_the_frequency_learned()
    {
        var stations = new BuiltInGroundStationDirectory();
        var changed = 0;
        stations.FrequenciesChanged += (_, _) => changed++;
        var watcher = new HfdlFrequencyWatcher(stations);

        var notes = watcher.Apply(Squitter(12_345, T0, 1, 0));

        Assert.Equal([12345], stations.Activity(1).LearnedKhz);
        Assert.Contains(12345, stations.AllFrequenciesKhz);
        Assert.Contains(stations.StationsOn(12345), s => s.Id == 1);
        Assert.Equal(1, changed);
        Assert.Contains("not in system table", Assert.Single(notes, n => n.Evidence == FrequencyEvidence.Heard).Note);
    }

    [Fact]
    public void Masks_from_another_table_version_are_not_applied()
    {
        var stations = new BuiltInGroundStationDirectory();
        var watcher = new HfdlFrequencyWatcher(stations);

        watcher.Apply(Squitter(13276, T0, 1, 0b100, version: 53));

        Assert.Empty(stations.Activity(1).InUseKhz);
        Assert.Equal(53, stations.AnnouncedSystemTableVersion);
        Assert.Equal(T0, stations.Activity(1).LastHeard); // still heard
    }

    [Fact]
    public void The_same_frequency_is_noted_once_per_quiet_period()
    {
        var watcher = new HfdlFrequencyWatcher(new BuiltInGroundStationDirectory());

        Assert.NotEmpty(watcher.Apply(Squitter(13276, T0, 1, 0)));
        Assert.Empty(watcher.Apply(Squitter(13276, T0.AddSeconds(32), 1, 0)));
        Assert.NotEmpty(watcher.Apply(Squitter(13276, T0 + HfdlFrequencyWatcher.Quiet, 1, 0)));
    }

    [Theory]
    [InlineData("CONTACT GANDER RADIO 8891 BACKUP 13306", new[] { 8891.0, 13306 })]
    [InlineData("PRI 5649 SEC 2899 SELCAL ABCD", new[] { 5649.0, 2899 })]
    [InlineData("MONITOR HF 11.336 MHZ", new[] { 11336.0 })]
    [InlineData("SHANWICK FREQ 8864KHZ", new[] { 8864.0 })]
    [InlineData("REQ FL350 ETA 1230Z BA0123 FUEL 5600 WIND 270/45", new double[0])]
    [InlineData("FLIGHT 6600 DELAYED 3000FT", new double[0])]
    [InlineData("CONTACT MONTREAL CENTER 132.45", new double[0])] // VHF
    public void Voice_frequencies_are_found_in_text(string text, double[] expected) =>
        Assert.Equal(expected, VoiceFrequencyFinder.Find(text).Select(v => v.Khz));
}
