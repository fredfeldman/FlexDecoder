using FlexDecoder.Core.Decoding;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Storage.Tests;

public sealed class MessageStoreTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));
    private MessageStore _store = null!;

    private string DbPath => Path.Combine(_dir, "messages.db");

    public Task InitializeAsync()
    {
        _store = new MessageStore(DbPath, NullLogger<MessageStore>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static DecodedMessage Message(string mode, int minute, string summary, double? snr = null) =>
        new(mode, new DateTimeOffset(2026, 12, 8, 12, minute, 0, TimeSpan.Zero), 8_414_500, "Flex DAX IQ 1", summary,
            [new("Format", "Distress"), new("MMSI", "235 012 345")], "ff 00 a5", snr);

    [Fact]
    public async Task Messages_round_trip_with_fields_and_order()
    {
        _store.Add(Message("dsc", 2, "second", 12.5));
        _store.Add(Message("dsc", 1, "first"));
        await _store.FlushAsync();

        var rows = _store.Query(new MessageQuery());

        Assert.Equal(["first", "second"], rows.Select(r => r.Message.Summary));
        var m = rows[1].Message;
        Assert.Equal("dsc", m.ModeId);
        Assert.Equal(8_414_500, m.FrequencyHz);
        Assert.Equal(12.5, m.SnrDb);
        Assert.Equal("ff 00 a5", m.Raw);
        Assert.Equal(new KeyValuePair<string, string>("MMSI", "235 012 345"), m.Fields[1]);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 12, 2, 0, TimeSpan.Zero), m.Time);
        Assert.Null(rows[0].Message.SnrDb);
    }

    [Fact]
    public async Task Query_filters_by_mode_text_time_and_limit()
    {
        for (var i = 0; i < 10; i++)
        {
            _store.Add(Message(i % 2 == 0 ? "navtex" : "dsc", i, $"msg {i}{(i == 7 ? " gale_warning 100%" : "")}"));
        }

        await _store.FlushAsync();

        Assert.Equal(5, _store.Query(new MessageQuery(ModeId: "navtex")).Count);
        Assert.Equal("msg 7 gale_warning 100%", Assert.Single(_store.Query(new MessageQuery(Text: "GALE_warning 100%"))).Message.Summary);
        Assert.Empty(_store.Query(new MessageQuery(Text: "gale%warning")));
        Assert.Equal(3, _store.Query(new MessageQuery(From: Message("x", 3, "").Time, To: Message("x", 6, "").Time)).Count);
        Assert.Equal(["msg 8", "msg 9"], _store.Query(new MessageQuery(Limit: 2)).Select(r => r.Message.Summary));
        Assert.Equal(["dsc", "navtex"], _store.StoredModes());
        Assert.Equal(10, _store.Count());
    }

    [Fact]
    public async Task Old_messages_are_deleted_and_the_file_survives_reopening()
    {
        _store.Add(Message("dsc", 1, "old"));
        _store.Add(Message("dsc", 30, "new"));
        await _store.FlushAsync();

        Assert.Equal(1, _store.CountOlderThan(Message("x", 10, "").Time));
        Assert.Equal(2, _store.CountOlderThan(Message("x", 31, "").Time));
        Assert.Equal(1, _store.DeleteOlderThan(Message("x", 10, "").Time));
        Assert.Equal(0, _store.CountOlderThan(Message("x", 10, "").Time));
        await _store.DisposeAsync();

        _store = new MessageStore(DbPath, NullLogger<MessageStore>.Instance);
        Assert.Equal("new", Assert.Single(_store.Query(new MessageQuery())).Message.Summary);
    }

    [Fact]
    public void Csv_quotes_what_needs_quoting()
    {
        var writer = new StringWriter();

        MessageExport.WriteCsv(writer, [Message("dsc", 1, "Ship \"Anna\", distress", 9.94)]);

        var lines = writer.ToString().TrimEnd().Split(Environment.NewLine);
        Assert.Equal("time_utc,mode,frequency_khz,snr_db,source,summary,fields,raw", lines[0]);
        Assert.Equal("2026-12-08T12:01:00.000Z,dsc,8414.5,9.9,Flex DAX IQ 1,\"Ship \"\"Anna\"\", distress\",Format=Distress; MMSI=235 012 345,ff 00 a5", lines[1]);
    }

    [Fact]
    public void Json_export_has_fields_as_an_object()
    {
        using var stream = new MemoryStream();

        MessageExport.WriteJson(stream, [Message("dsc", 1, "x")]);

        var json = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"MMSI\": \"235 012 345\"", json);
        Assert.Contains("\"frequencyHz\": 8414500", json);
    }
}
