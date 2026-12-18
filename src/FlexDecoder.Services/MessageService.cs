using System.IO;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;
using FlexDecoder.Engine;
using FlexDecoder.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Services;

/// <summary>
/// Stores every decoded message from the engine in the SQLite history, passes every event on
/// to the UI, and deletes messages older than the retention setting at startup and daily.
/// </summary>
public sealed class MessageService(DecoderEngine engine, ISettingsService settings, MasterLog masterLog, ILoggerFactory loggerFactory,
    ILogger<MessageService> logger)
    : BackgroundService
{
    private MessageStore? _store;

    public string DatabasePath { get; } = Path.Combine(AppPaths.Root, "messages.db");

    /// <summary>The history; null until the service has started.</summary>
    public MessageStore? Store => _store;

    /// <summary>Raised on the decoder's thread for every event (messages and status).</summary>
    public event EventHandler<DecodeEvent>? EventReceived;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _store = new MessageStore(DatabasePath, loggerFactory.CreateLogger<MessageStore>());
        var store = _store;
        if (masterLog.Count() == 0)
        {
            var before = DateTimeOffset.UtcNow;
            _ = Task.Run(() => SeedMasterLog(store, before), cancellationToken);
        }

        engine.EventReceived += OnEvent;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        engine.EventReceived -= OnEvent;
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_store is not null)
        {
            await _store.DisposeAsync().ConfigureAwait(false);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ApplyRetention();
                await Task.Delay(TimeSpan.FromDays(1), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>How many stored messages are older than <paramref name="days"/> days; 0 when days is 0.</summary>
    public long CountOlderThan(int days) =>
        days <= 0 || _store is null ? 0 : _store.CountOlderThan(DateTimeOffset.UtcNow.AddDays(-days));

    /// <summary>Deletes messages older than the retention setting; returns how many (0 on failure).</summary>
    public int ApplyRetention()
    {
        var days = settings.Current.Storage.RetentionDays;
        if (days <= 0 || _store is null)
        {
            return 0;
        }

        try
        {
            var deleted = _store.DeleteOlderThan(DateTimeOffset.UtcNow.AddDays(-days));
            if (deleted > 0)
            {
                logger.LogInformation("Deleted {Count} message(s) older than {Days} days", deleted, days);
            }

            return deleted;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not apply message retention");
            return 0;
        }
    }

    private LogEntry ToLogEntry(DecodedMessage m, string? key = null) =>
        new(m.Time, m.ModeId, engine.FindMode(m.ModeId)?.DisplayName ?? m.ModeId.ToUpperInvariant(), m.FrequencyHz, m.Source,
            LogOrigin.Decoded, m.Summary, m.SnrDb, key);

    /// <summary>
    /// The first time the master log is opened, fills it with the message history already stored
    /// (each message once: keyed by its row id), so it starts with everything decoded so far.
    /// </summary>
    private void SeedMasterLog(MessageStore store, DateTimeOffset before)
    {
        try
        {
            var messages = store.Query(new MessageQuery(To: before, Limit: int.MaxValue));
            foreach (var m in messages)
            {
                masterLog.Add(ToLogEntry(m.Message, $"msg:{m.Id}"));
            }

            logger.LogInformation("Master log started with {Count} stored message(s)", messages.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not seed the master log from the message history");
        }
    }

    private void OnEvent(object? sender, DecodeEvent e)
    {
        // Simulated decodes are shown live but not kept: they were never on the air.
        if (e is DecodedMessage message && !SimulatedStream.Is(message.Source))
        {
            _store?.Add(message);
            masterLog.Add(ToLogEntry(message));
        }

        EventReceived?.Invoke(this, e);
    }
}
