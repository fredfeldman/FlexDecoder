using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FlexDecoder.Storage.Tests;

public sealed class FrequencyDirectoryTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fdfreq-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*"))
        {
            File.Delete(f);
        }
    }

    [Fact]
    public async Task Known_frequencies_get_their_last_heard_and_unknown_ones_are_found()
    {
        await using var log = new MasterLog(_path, NullLogger.Instance);
        // HFDL decodes are logged on the dial frequency; NAVTEX on the signal centre.
        log.Add(new LogEntry(T0, "hfdl", "HFDL", 13_276_000, "s", LogOrigin.Decoded, "squitter", 10));
        log.Add(new LogEntry(T0.AddHours(1), "hfdl", "HFDL", 13_276_000, "s", LogOrigin.Decoded, "squitter", 12));
        log.Add(new LogEntry(T0, "rtty", "RTTY", 10_100_800, "s", LogOrigin.Decoded, "text", 20));
        log.Note(new FrequencyNote(T0.AddHours(2), "hfdl", 13_276_000, "HFDL San Francisco", FrequencyEvidence.Heard, "squitter from San Francisco", 1));
        log.Note(new FrequencyNote(T0.AddHours(3), "hfdl", 13_276_000, "HFDL San Francisco", FrequencyEvidence.InUse, "in use", 1));
        log.Note(new FrequencyNote(T0.AddHours(3), "hfvoice", 8_891_000, "HF voice 8891", FrequencyEvidence.Mentioned, "CONTACT GANDER RADIO 8891"));
        await log.FlushAsync();

        KnownFrequency[] known =
        [
            new(13_276_000, "hfdl", "HFDL San Francisco", ModeCategory.Aviation, 1440, 2400),
            new(518_000, "navtex", "NAVTEX", ModeCategory.Maritime, 0, 300),
        ];
        var records = FrequencyDirectory.Build(known, log.Frequencies(), log.NotedFrequencies());

        var hfdl = Assert.Single(records, r => r.Type == "hfdl");
        Assert.Equal(T0.AddHours(2), hfdl.LastHeard);
        Assert.Equal(T0, hfdl.FirstHeard);
        Assert.Equal(3, hfdl.Heard);
        Assert.Equal(T0.AddHours(3), hfdl.LastReported);
        Assert.Equal(FrequencyOrigin.Bundled, hfdl.Origin);

        var navtex = Assert.Single(records, r => r.Type == "navtex");
        Assert.Null(navtex.LastHeard);

        Assert.Equal(FrequencyOrigin.Found, Assert.Single(records, r => r.Type == "rtty").Origin);
        var voice = Assert.Single(records, r => r.Type == "hfvoice");
        Assert.Null(voice.LastHeard);
        Assert.Equal(T0.AddHours(3), voice.LastReported);
        Assert.Contains("13276.0,hfdl", FrequencyDirectory.ToCsv(records));
    }

    [Fact]
    public async Task Notes_keep_first_last_and_count()
    {
        await using var log = new MasterLog(_path, NullLogger.Instance);
        log.Note(new FrequencyNote(T0.AddHours(1), "hfdl", 8_927_000, "A", FrequencyEvidence.Heard, "late"));
        log.Note(new FrequencyNote(T0, "hfdl", 8_927_000, "B", FrequencyEvidence.Heard, "early", 1));
        await log.FlushAsync();

        var n = Assert.Single(log.NotedFrequencies());
        Assert.Equal(T0, n.First);
        Assert.Equal(T0.AddHours(1), n.Last);
        Assert.Equal(2, n.Count);
        Assert.Equal("late", n.Note);
        Assert.Equal(1, n.StationId);
    }
}
