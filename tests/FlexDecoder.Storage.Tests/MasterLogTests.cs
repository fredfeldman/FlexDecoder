using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Storage.Tests;

public sealed class MasterLogTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));
    private MasterLog _log = null!;

    public Task InitializeAsync()
    {
        _log = new MasterLog(Path.Combine(_dir, "masterlog.db"), NullLogger.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _log.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static LogEntry Entry(string type, double khz, int minute, LogOrigin origin = LogOrigin.Decoded, string summary = "text", double? snr = 10) =>
        new(new DateTimeOffset(2026, 12, 9, 12, minute, 0, TimeSpan.Zero), type, type.ToUpperInvariant(), khz * 1e3, "test", origin, summary, snr);

    [Fact]
    public async Task Groups_each_type_by_frequency_and_keeps_every_entry()
    {
        _log.Add(Entry("rtty", 8421.002, 1, LogOrigin.Identified, "first", 20));
        _log.Add(Entry("rtty", 8420.998, 2, LogOrigin.Decoded, "second", 30));
        _log.Add(Entry("rtty", 10100.8, 3));
        _log.Add(Entry("navtex", 518, 4, summary: "ZCZC"));
        await _log.FlushAsync();

        Assert.Equal(4, _log.Count());
        var types = _log.Types();
        Assert.Equal(["navtex", "rtty"], types.Select(t => t.Type));
        Assert.Equal(3, types[1].Count);
        Assert.Equal(2, types[1].Frequencies);

        var rtty = _log.Frequencies("rtty");
        Assert.Equal(2, rtty.Count);
        var f = rtty.Single(r => r.FrequencyHz < 9e6);
        Assert.Equal(2, f.Count);
        Assert.Equal(1, f.Decoded);
        Assert.Equal(1, f.Identified);
        Assert.Equal(30, f.BestSnrDb);
        Assert.Equal("second", f.LastSummary);
        Assert.Equal(8_421_000, f.FrequencyHz);

        var history = _log.History(new LogQuery("rtty", 8_421_000));
        Assert.Equal(["second", "first"], history.Select(h => h.Summary));
        Assert.Single(_log.History(new LogQuery(Text: "ZCZC")));
    }

    [Fact]
    public async Task An_entry_with_a_known_key_is_added_once()
    {
        var e = Entry("hfdl", 13276, 1, LogOrigin.Imported) with { Key = "k1" };
        var added = 0;
        _log.Committed += (_, n) => added += n;
        _log.Add(e);
        _log.Add(e);
        await _log.FlushAsync();
        _log.Add(e);
        await _log.FlushAsync();
        Assert.Equal(1, _log.Count());
        Assert.Equal(1, added);
    }

    [Fact]
    public void Csv_quotes_text_with_commas()
    {
        var csv = MasterLog.ToCsv([Entry("dsc", 8414.5, 5, summary: "Distress, 366123450")]);
        Assert.Contains("2026-12-09 12:05:00,8414.500,dsc,DSC,Decoded,10.0,test,\"Distress, 366123450\"", csv);
    }

    [Fact]
    public void Reads_hfdl_client_log_decodes()
    {
        var e = HfdlClientHistory.Parse(
            "2026-12-08 09:52:53.480 -06:00 [INF] HFDL_Client.Services.HfdlService: HFDL 13276 kHz: SPDU, CRC OK, 300 bps, 1.8 s interleaver, +1.0 Hz, SNR 9 dB");
        Assert.NotNull(e);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 15, 52, 53, 480, TimeSpan.Zero), e.Time);
        Assert.Equal(13_276_000, e.FrequencyHz);
        Assert.Equal("hfdl", e.Type);
        Assert.Equal(LogOrigin.Imported, e.Origin);
        Assert.Equal(9, e.SnrDb);
        Assert.Equal("SPDU, 300 bps, 1.8 s interleaver, +1.0 Hz, SNR 9 dB", e.Summary);
        Assert.NotNull(e.Key);

        Assert.Null(HfdlClientHistory.Parse("2026-12-08 09:52:53.480 -06:00 [INF] HFDL_Client.Services.HfdlService: HFDL 13276 kHz: MPDU down, CRC failed, 300 bps"));
        Assert.Null(HfdlClientHistory.Parse("2026-12-08 09:52:53.480 -06:00 [INF] Something else"));
    }
}
