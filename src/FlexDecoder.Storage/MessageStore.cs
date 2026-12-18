using System.Text.Json;
using System.Threading.Channels;
using FlexDecoder.Core.Decoding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Storage;

/// <summary>A message as stored, with its row ID.</summary>
public sealed record StoredMessage(long Id, DecodedMessage Message);

/// <summary>What to read back. Null filters match everything.</summary>
/// <param name="ModeId">Only this mode.</param>
/// <param name="Text">Substring of the summary, fields or raw content (case-insensitive for ASCII).</param>
/// <param name="From">Received at or after.</param>
/// <param name="To">Received before.</param>
/// <param name="Limit">Most rows returned; the newest are kept.</param>
public sealed record MessageQuery(string? ModeId = null, string? Text = null, DateTimeOffset? From = null, DateTimeOffset? To = null, int Limit = 5000);

/// <summary>
/// Keeps decoded messages in a SQLite file. Writes are queued and committed in batches by a
/// background writer, so decoders never wait on the disk; reads use their own connections.
/// </summary>
public sealed class MessageStore : IAsyncDisposable
{
    private const int BatchSize = 500;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _connectionString;
    private readonly ILogger<MessageStore> _logger;
    private readonly Channel<(DecodedMessage? Message, TaskCompletionSource? Flushed)> _queue =
        Channel.CreateUnbounded<(DecodedMessage?, TaskCompletionSource?)>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Task _writer;

    public MessageStore(string path, ILogger<MessageStore> logger)
    {
        _logger = logger;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Cache = SqliteCacheMode.Shared, Pooling = true }.ToString();
        CreateSchema();
        _writer = Task.Run(WriteLoopAsync);
    }

    public string Path { get; }

    /// <summary>Raised after messages are committed, with how many.</summary>
    public event EventHandler<int>? Committed;

    /// <summary>Queues a message to be written. Never blocks.</summary>
    public void Add(DecodedMessage message) => _queue.Writer.TryWrite((message, null));

    /// <summary>Completes once everything queued before the call is committed.</summary>
    public Task FlushAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _queue.Writer.TryWrite((null, done)) ? done.Task : Task.CompletedTask;
    }

    public IReadOnlyList<StoredMessage> Query(MessageQuery query)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var where = new List<string>();
        if (query.ModeId is not null)
        {
            where.Add("mode = $mode");
            command.Parameters.AddWithValue("$mode", query.ModeId);
        }

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            where.Add("(summary LIKE $text ESCAPE '\\' OR fields LIKE $text ESCAPE '\\' OR raw LIKE $text ESCAPE '\\')");
            command.Parameters.AddWithValue("$text", "%" + EscapeLike(query.Text.Trim()) + "%");
        }

        if (query.From is { } from)
        {
            where.Add("time_ms >= $from");
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
        }

        if (query.To is { } to)
        {
            where.Add("time_ms < $to");
            command.Parameters.AddWithValue("$to", to.ToUnixTimeMilliseconds());
        }

        command.CommandText =
            "SELECT id, time_ms, mode, freq_hz, source, summary, fields, raw, snr FROM messages" +
            (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") +
            " ORDER BY time_ms DESC, id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Max(1, query.Limit));

        var rows = new List<StoredMessage>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var fields = JsonSerializer.Deserialize<List<string[]>>(reader.GetString(6), JsonOptions) ?? [];
            rows.Add(new StoredMessage(reader.GetInt64(0), new DecodedMessage(
                reader.GetString(2),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                reader.GetDouble(3),
                reader.GetString(4),
                reader.GetString(5),
                [.. fields.Where(f => f.Length == 2).Select(f => new KeyValuePair<string, string>(f[0], f[1]))],
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetDouble(8))));
        }

        rows.Reverse(); // oldest first
        return rows;
    }

    /// <summary>Modes that have stored messages.</summary>
    public IReadOnlyList<string> StoredModes()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT mode FROM messages ORDER BY mode";
        var modes = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            modes.Add(reader.GetString(0));
        }

        return modes;
    }

    public long Count()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>How many messages were received before <paramref name="cutoff"/>.</summary>
    public long CountOlderThan(DateTimeOffset cutoff)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE time_ms < $cutoff";
        command.Parameters.AddWithValue("$cutoff", cutoff.ToUnixTimeMilliseconds());
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Deletes messages received before <paramref name="cutoff"/>; returns how many.</summary>
    public int DeleteOlderThan(DateTimeOffset cutoff)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM messages WHERE time_ms < $cutoff";
        command.Parameters.AddWithValue("$cutoff", cutoff.ToUnixTimeMilliseconds());
        return command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private void CreateSchema()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS messages (
                id      INTEGER PRIMARY KEY,
                time_ms INTEGER NOT NULL,
                mode    TEXT NOT NULL,
                freq_hz REAL NOT NULL,
                source  TEXT NOT NULL,
                summary TEXT NOT NULL,
                fields  TEXT NOT NULL,
                raw     TEXT,
                snr     REAL
            );
            CREATE INDEX IF NOT EXISTS messages_time ON messages (time_ms);
            CREATE INDEX IF NOT EXISTS messages_mode_time ON messages (mode, time_ms);
            """;
        command.ExecuteNonQuery();
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<DecodedMessage>();
        var flushes = new List<TaskCompletionSource>();
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (batch.Count < BatchSize && _queue.Reader.TryRead(out var item))
            {
                if (item.Message is not null)
                {
                    batch.Add(item.Message);
                }

                if (item.Flushed is not null)
                {
                    flushes.Add(item.Flushed);
                }
            }

            if (batch.Count > 0)
            {
                try
                {
                    Insert(batch);
                    Committed?.Invoke(this, batch.Count);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not store {Count} message(s) in {Path}", batch.Count, Path);
                }

                batch.Clear();
            }

            foreach (var flush in flushes)
            {
                flush.TrySetResult();
            }

            flushes.Clear();
        }
    }

    private void Insert(List<DecodedMessage> batch)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (time_ms, mode, freq_hz, source, summary, fields, raw, snr)
            VALUES ($time, $mode, $freq, $source, $summary, $fields, $raw, $snr)
            """;
        var time = command.Parameters.Add("$time", SqliteType.Integer);
        var mode = command.Parameters.Add("$mode", SqliteType.Text);
        var freq = command.Parameters.Add("$freq", SqliteType.Real);
        var source = command.Parameters.Add("$source", SqliteType.Text);
        var summary = command.Parameters.Add("$summary", SqliteType.Text);
        var fields = command.Parameters.Add("$fields", SqliteType.Text);
        var raw = command.Parameters.Add("$raw", SqliteType.Text);
        var snr = command.Parameters.Add("$snr", SqliteType.Real);
        foreach (var m in batch)
        {
            time.Value = m.Time.ToUnixTimeMilliseconds();
            mode.Value = m.ModeId;
            freq.Value = m.FrequencyHz;
            source.Value = m.Source;
            summary.Value = m.Summary;
            fields.Value = JsonSerializer.Serialize(m.Fields.Select(f => new[] { f.Key, f.Value }), JsonOptions);
            raw.Value = (object?)m.Raw ?? DBNull.Value;
            snr.Value = m.SnrDb is { } s && double.IsFinite(s) ? s : DBNull.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
        SqliteConnection.ClearAllPools();
    }
}
