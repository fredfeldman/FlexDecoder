using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using FlexDecoder.Core.Frequencies;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Storage;

/// <summary>How a signal got into the master log.</summary>
public enum LogOrigin
{
    /// <summary>A decoder printed a message.</summary>
    Decoded,

    /// <summary>The signal identifier named it (and maybe confirmed it with a trial decode).</summary>
    Identified,

    /// <summary>Brought in from another program's history (e.g. HFDL Client).</summary>
    Imported,
}

/// <summary>One signal heard: what, where, when.</summary>
/// <param name="Type">Mode id for decoded signals ("hfdl", "rtty"), or the signature id of an identify-only type ("stanag4285").</param>
/// <param name="Name">Display name of the type.</param>
/// <param name="Key">Optional unique key: an entry with a key already in the log is skipped (imports).</param>
public sealed record LogEntry(DateTimeOffset Time, string Type, string Name, double FrequencyHz, string Source, LogOrigin Origin,
    string Summary, double? SnrDb, string? Key = null);

/// <summary>A type heard on a frequency, over all time.</summary>
public sealed record LogFrequency(string Type, string Name, double FrequencyHz, DateTimeOffset First, DateTimeOffset Last, long Count,
    double? BestSnrDb, long Decoded, long Identified, long Imported, string LastSummary);

/// <summary>A type in the log, with how much of it there is.</summary>
public sealed record LogType(string Type, string Name, long Count, long Frequencies, DateTimeOffset Last);

/// <summary>What to read back from the history; null filters match everything.</summary>
/// <summary>A frequency noted on the air: when first and last, how often, and the latest word on it.</summary>
public sealed record NotedFrequency(string Type, double FrequencyHz, string Name, FrequencyEvidence Evidence, int? StationId,
    string Note, DateTimeOffset First, DateTimeOffset Last, long Count);

public sealed record LogQuery(string? Type = null, double? FrequencyHz = null, string? Text = null, DateTimeOffset? From = null, int Limit = 5000);

/// <summary>
/// The master log: every signal decoded, identified or imported, of every type, kept for good
/// (no retention). Frequencies group within 100 Hz. Writes are queued and committed in batches
/// by a background writer, as in <see cref="MessageStore"/>.
/// </summary>
public sealed class MasterLog : IAsyncDisposable
{
    /// <summary>Entries of one type within this of each other are the same frequency.</summary>
    public const double FrequencyBinHz = 100;

    private const int BatchSize = 1000;

    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly Channel<(object? Item, TaskCompletionSource? Flushed)> _queue =
        Channel.CreateUnbounded<(object?, TaskCompletionSource?)>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Task _writer;

    public MasterLog(string path, ILogger logger)
    {
        _logger = logger;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Cache = SqliteCacheMode.Shared, Pooling = true }.ToString();
        CreateSchema();
        _writer = Task.Run(WriteLoopAsync);
    }

    public string Path { get; }

    /// <summary>Raised on the writer's thread after entries are committed, with how many were new.</summary>
    public event EventHandler<int>? Committed;

    /// <summary>Queues an entry. Never blocks.</summary>
    public void Add(LogEntry entry) => _queue.Writer.TryWrite((entry, null));

    /// <summary>Queues a note about a frequency (kept per type, 100 Hz bin and evidence: first, last, count). Never blocks.</summary>
    public void Note(FrequencyNote note) => _queue.Writer.TryWrite((note, null));

    /// <summary>Every frequency noted on the air, by frequency.</summary>
    public IReadOnlyList<NotedFrequency> NotedFrequencies()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, freq_hz, name, evidence, station, note, first_ms, last_ms, count FROM frequencies ORDER BY freq_hz";
        using var reader = command.ExecuteReader();
        var list = new List<NotedFrequency>();
        while (reader.Read())
        {
            list.Add(new NotedFrequency(reader.GetString(0), reader.GetDouble(1), reader.GetString(2), (FrequencyEvidence)reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.GetString(5),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)), reader.GetInt64(8)));
        }

        return list;
    }

    /// <summary>Completes once everything queued before the call is committed.</summary>
    public Task FlushAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _queue.Writer.TryWrite((null, done)) ? done.Task : Task.CompletedTask;
    }

    /// <summary>Every type in the log, most recently heard first.</summary>
    public IReadOnlyList<LogType> Types()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT type, (SELECT name FROM heard h2 WHERE h2.type = h.type ORDER BY time_ms DESC LIMIT 1),
                   COUNT(*), COUNT(DISTINCT bin), MAX(time_ms)
            FROM heard h GROUP BY type ORDER BY MAX(time_ms) DESC
            """;
        var types = new List<LogType>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            types.Add(new LogType(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
        }

        return types;
    }

    /// <summary>The frequencies each type has been heard on, most recently heard first.</summary>
    public IReadOnlyList<LogFrequency> Frequencies(string? type = null, string? text = null, int limit = 5000)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var where = Where(command, new LogQuery(type, null, text));
        command.CommandText = $"""
            SELECT type, MAX(name), AVG(freq_hz), MIN(time_ms), MAX(time_ms), COUNT(*), MAX(snr),
                   SUM(origin = 0), SUM(origin = 1), SUM(origin = 2),
                   (SELECT summary FROM heard h2 WHERE h2.type = h.type AND h2.bin = h.bin ORDER BY time_ms DESC LIMIT 1)
            FROM heard h {where}
            GROUP BY type, bin ORDER BY MAX(time_ms) DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        var rows = new List<LogFrequency>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new LogFrequency(reader.GetString(0), reader.GetString(1), Math.Round(reader.GetDouble(2)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetDouble(6),
                reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.IsDBNull(10) ? "" : reader.GetString(10)));
        }

        return rows;
    }

    /// <summary>The history: entries matching the query, newest first.</summary>
    public IReadOnlyList<LogEntry> History(LogQuery query)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var where = Where(command, query);
        command.CommandText = $"""
            SELECT time_ms, type, name, freq_hz, source, origin, summary, snr, key FROM heard {where}
            ORDER BY time_ms DESC, id DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(1, query.Limit));
        var rows = new List<LogEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new LogEntry(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), reader.GetString(1), reader.GetString(2),
                reader.GetDouble(3), reader.GetString(4), (LogOrigin)reader.GetInt32(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetDouble(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return rows;
    }

    public long Count()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM heard";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>The bin a frequency falls in (100 Hz steps).</summary>
    public static long Bin(double frequencyHz) => (long)Math.Round(frequencyHz / FrequencyBinHz);

    private static string Where(SqliteCommand command, LogQuery query)
    {
        var where = new List<string>();
        if (query.Type is not null)
        {
            where.Add("type = $type");
            command.Parameters.AddWithValue("$type", query.Type);
        }

        if (query.FrequencyHz is { } hz)
        {
            where.Add("bin = $bin");
            command.Parameters.AddWithValue("$bin", Bin(hz));
        }

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            where.Add("(summary LIKE $text ESCAPE '\\' OR name LIKE $text ESCAPE '\\' OR source LIKE $text ESCAPE '\\' OR CAST(freq_hz / 1000 AS TEXT) LIKE $text ESCAPE '\\')");
            command.Parameters.AddWithValue("$text", "%" + EscapeLike(query.Text.Trim()) + "%");
        }

        if (query.From is { } from)
        {
            where.Add("time_ms >= $from");
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
        }

        return where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
    }

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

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
            CREATE TABLE IF NOT EXISTS heard (
                id      INTEGER PRIMARY KEY,
                time_ms INTEGER NOT NULL,
                type    TEXT NOT NULL,
                name    TEXT NOT NULL,
                freq_hz REAL NOT NULL,
                bin     INTEGER NOT NULL,
                source  TEXT NOT NULL,
                origin  INTEGER NOT NULL,
                summary TEXT NOT NULL,
                snr     REAL,
                key     TEXT UNIQUE
            );
            CREATE INDEX IF NOT EXISTS heard_time ON heard (time_ms);
            CREATE INDEX IF NOT EXISTS heard_type_bin ON heard (type, bin, time_ms);
            CREATE TABLE IF NOT EXISTS frequencies (
                type     TEXT NOT NULL,
                bin      INTEGER NOT NULL,
                evidence INTEGER NOT NULL,
                freq_hz  REAL NOT NULL,
                name     TEXT NOT NULL,
                station  INTEGER,
                note     TEXT NOT NULL,
                first_ms INTEGER NOT NULL,
                last_ms  INTEGER NOT NULL,
                count    INTEGER NOT NULL,
                PRIMARY KEY (type, bin, evidence)
            );
            """;
        command.ExecuteNonQuery();
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<LogEntry>();
        var notes = new List<FrequencyNote>();
        var flushes = new List<TaskCompletionSource>();
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var drained = false;
            while (batch.Count < BatchSize)
            {
                if (!_queue.Reader.TryRead(out var item))
                {
                    drained = true;
                    break;
                }

                if (item.Item is LogEntry entry)
                {
                    batch.Add(entry);
                }
                else if (item.Item is FrequencyNote note)
                {
                    notes.Add(note);
                }

                if (item.Flushed is not null)
                {
                    flushes.Add(item.Flushed);
                }
            }

            if (notes.Count > 0)
            {
                try
                {
                    Upsert(notes);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not write {Count} frequency notes to {Path}", notes.Count, Path);
                }

                notes.Clear();
            }

            if (batch.Count > 0)
            {
                try
                {
                    var added = Insert(batch);
                    if (added > 0)
                    {
                        Committed?.Invoke(this, added);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not write {Count} entries to the master log {Path}", batch.Count, Path);
                }

                batch.Clear();
            }

            // Only once the queue is drained, so a flush covers everything queued before it.
            if (drained)
            {
                foreach (var flush in flushes)
                {
                    flush.TrySetResult();
                }

                flushes.Clear();
            }
        }

        foreach (var flush in flushes)
        {
            flush.TrySetResult();
        }
    }

    private void Upsert(List<FrequencyNote> notes)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO frequencies (type, bin, evidence, freq_hz, name, station, note, first_ms, last_ms, count)
            VALUES ($type, $bin, $evidence, $freq, $name, $station, $note, $time, $time, 1)
            ON CONFLICT (type, bin, evidence) DO UPDATE SET
                first_ms = min(first_ms, excluded.first_ms),
                count    = count + 1,
                name     = CASE WHEN excluded.last_ms >= last_ms THEN excluded.name ELSE name END,
                note     = CASE WHEN excluded.last_ms >= last_ms THEN excluded.note ELSE note END,
                station  = coalesce(excluded.station, station),
                last_ms  = max(last_ms, excluded.last_ms)
            """;
        var type = command.Parameters.Add("$type", SqliteType.Text);
        var bin = command.Parameters.Add("$bin", SqliteType.Integer);
        var evidence = command.Parameters.Add("$evidence", SqliteType.Integer);
        var freq = command.Parameters.Add("$freq", SqliteType.Real);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var station = command.Parameters.Add("$station", SqliteType.Integer);
        var note = command.Parameters.Add("$note", SqliteType.Text);
        var time = command.Parameters.Add("$time", SqliteType.Integer);
        foreach (var n in notes)
        {
            type.Value = n.Type;
            bin.Value = Bin(n.FrequencyHz);
            evidence.Value = (int)n.Evidence;
            freq.Value = n.FrequencyHz;
            name.Value = n.Name;
            station.Value = (object?)n.StationId ?? DBNull.Value;
            note.Value = n.Note;
            time.Value = n.Time.ToUnixTimeMilliseconds();
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private int Insert(List<LogEntry> batch)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO heard (time_ms, type, name, freq_hz, bin, source, origin, summary, snr, key)
            VALUES ($time, $type, $name, $freq, $bin, $source, $origin, $summary, $snr, $key)
            """;
        var time = command.Parameters.Add("$time", SqliteType.Integer);
        var type = command.Parameters.Add("$type", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var freq = command.Parameters.Add("$freq", SqliteType.Real);
        var bin = command.Parameters.Add("$bin", SqliteType.Integer);
        var source = command.Parameters.Add("$source", SqliteType.Text);
        var origin = command.Parameters.Add("$origin", SqliteType.Integer);
        var summary = command.Parameters.Add("$summary", SqliteType.Text);
        var snr = command.Parameters.Add("$snr", SqliteType.Real);
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var added = 0;
        foreach (var e in batch)
        {
            time.Value = e.Time.ToUnixTimeMilliseconds();
            type.Value = e.Type;
            name.Value = e.Name;
            freq.Value = e.FrequencyHz;
            bin.Value = Bin(e.FrequencyHz);
            source.Value = e.Source;
            origin.Value = (int)e.Origin;
            summary.Value = e.Summary;
            snr.Value = e.SnrDb is { } s && double.IsFinite(s) ? s : DBNull.Value;
            key.Value = (object?)e.Key ?? DBNull.Value;
            added += command.ExecuteNonQuery();
        }

        transaction.Commit();
        return added;
    }

    /// <summary>The history as CSV (UTC times, kHz).</summary>
    public static string ToCsv(IEnumerable<LogEntry> entries)
    {
        var text = new System.Text.StringBuilder("utc,khz,type,name,origin,snr_db,source,summary\n");
        foreach (var e in entries)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{e.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss},{e.FrequencyHz / 1e3:0.000},{Csv(e.Type)},{Csv(e.Name)},{e.Origin},{e.SnrDb:0.0},{Csv(e.Source)},{Csv(e.Summary)}\n");
        }

        return text.ToString();
    }

    private static string Csv(string s) => s.IndexOfAny([',', '"', '\n', '\r']) < 0 ? s : "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }
}
