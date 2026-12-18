using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Engine;

/// <summary>
/// Runs decoders on channels. Holds the channel list (saved in settings), the installed modes,
/// and one <see cref="StreamDecoderHost"/> per running stream. Each enabled channel is decoded by
/// the first stream (in the order they were attached) that covers it, so overlapping
/// panadapters do not decode the same channel twice.
/// </summary>
public sealed class DecoderEngine : IAsyncDisposable
{
    private readonly ISettingsService _settings;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<DecoderEngine> _logger;
    private readonly Dictionary<string, IDecoderMode> _modes;
    private readonly Lock _lock = new();
    private readonly List<StreamDecoderHost> _hosts = [];
    private readonly Dictionary<int, StreamDecoderHost> _owners = [];
    private List<ChannelDefinition> _channels = [];
    private List<ChannelDefinition> _auto = [];
    private readonly Dictionary<(string ModeId, double FrequencyHz), int> _autoIds = [];
    private int _nextId = 1;

    public DecoderEngine(IEnumerable<IDecoderMode> modes, ISettingsService settings, ILoggerFactory loggerFactory)
    {
        _settings = settings;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<DecoderEngine>();
        _modes = [];
        foreach (var mode in modes)
        {
            if (!_modes.TryAdd(mode.Id, mode))
            {
                _logger.LogWarning("Two modes have the ID {Id}; ignoring {Name}", mode.Id, mode.DisplayName);
            }
        }

        Modes = [.. _modes.Values.OrderBy(m => m.Category).ThenBy(m => m.DisplayName)];
        _channels = [.. settings.Current.Channels.Select(c => Define(c.ModeId, c.FrequencyHz, c.Enabled))];
        foreach (var auto in _modes.Values.OfType<IAutoChannelMode>())
        {
            auto.AutoChannelsChanged += (_, _) =>
            {
                lock (_lock)
                {
                    RebuildAutoLocked();
                }

                Reassign();
            };
        }

        RebuildAutoLocked();
    }

    /// <summary>
    /// The channels modes bring themselves, less any the user has added with the same mode and
    /// frequency. IDs stay the same for a mode and frequency, so a running channel survives a refresh.
    /// </summary>
    private void RebuildAutoLocked()
    {
        var user = _channels.Select(c => (c.ModeId, c.FrequencyHz)).ToHashSet();
        var auto = new List<ChannelDefinition>();
        foreach (var mode in _modes.Values.OfType<IAutoChannelMode>())
        {
            foreach (var hz in mode.AutoChannelFrequencies.Distinct())
            {
                var key = (mode.Id, hz);
                if (user.Contains(key))
                {
                    continue;
                }

                if (!_autoIds.TryGetValue(key, out var id))
                {
                    id = _nextId++;
                    _autoIds[key] = id;
                }

                auto.Add(new ChannelDefinition(id, mode.Id, hz, true, mode, Auto: true));
            }
        }

        _auto = auto;
    }

    /// <summary>Installed modes, by category then name.</summary>
    public IReadOnlyList<IDecoderMode> Modes { get; }

    public IDecoderMode? FindMode(string id) => _modes.GetValueOrDefault(id);

    /// <summary>Raised for every event any decoder reports, on that decoder's thread.</summary>
    public event EventHandler<DecodeEvent>? EventReceived;

    /// <summary>Raised when channels are added, removed or change state.</summary>
    public event EventHandler? ChannelsChanged;

    /// <summary>Starts decoding a stream: every block it publishes goes to the channels it covers. Dispose the result to stop.</summary>
    public IAsyncDisposable Attach(ISignalSource source, SampleFanOut fanOut)
    {
        var host = new StreamDecoderHost(source.Name, OnTuningChanged, Emit, _loggerFactory.CreateLogger<StreamDecoderHost>());
        lock (_lock)
        {
            _hosts.Add(host);
        }

        var subscription = fanOut.Subscribe(host.Post);
        _logger.LogInformation("Decoding stream {Stream}", source.Name);
        return new Attachment(this, host, subscription);
    }

    /// <summary>Adds a channel and saves it. Returns its ID.</summary>
    public int AddChannel(string modeId, double frequencyHz)
    {
        ChannelDefinition definition;
        lock (_lock)
        {
            definition = Define(modeId, frequencyHz, enabled: true);
            _channels = [.. _channels, definition];
            SaveLocked();
            RebuildAutoLocked();
        }

        _logger.LogInformation("Channel added: {Mode} on {Khz:0.0###} kHz", modeId, frequencyHz / 1e3);
        Reassign();
        return definition.Id;
    }

    public void RemoveChannel(int id)
    {
        lock (_lock)
        {
            _channels = [.. _channels.Where(c => c.Id != id)];
            SaveLocked();
            RebuildAutoLocked();
        }

        Reassign();
    }

    public void SetEnabled(int id, bool enabled)
    {
        lock (_lock)
        {
            _channels = [.. _channels.Select(c => c.Id == id ? c with { Enabled = enabled } : c)];
            SaveLocked();
        }

        Reassign();
    }

    /// <summary>The channel list with what each channel is doing now.</summary>
    /// <remarks>Channels a mode brings itself are listed only while a stream is decoding them.</remarks>
    public IReadOnlyList<ChannelStatus> GetChannelStatuses()
    {
        List<ChannelDefinition> channels;
        List<StreamDecoderHost> hosts;
        lock (_lock)
        {
            channels = _channels;
            hosts = [.. _hosts];
        }

        var runners = hosts.SelectMany(h => h.Runners).ToDictionary(r => r.Definition.Id);
        var failures = hosts.SelectMany(h => h.StartFailures)
            .Where(f => !runners.ContainsKey(f.Definition.Id))
            .GroupBy(f => f.Definition.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var autoRunning = runners.Values.Where(r => r.Definition.Auto).Select(r => r.Definition)
            .Concat(failures.Values.Where(f => f.Definition.Auto).Select(f => f.Definition));
        return [.. channels.Concat(autoRunning).Select(c =>
        {
            var name = c.Mode?.DisplayName ?? c.ModeId;
            if (c.Mode is null)
            {
                return new ChannelStatus(c.Id, c.ModeId, name, c.FrequencyHz, c.Enabled, ChannelState.UnknownMode, null, 0, ChannelDecoderStats.Empty, 0, null);
            }

            if (!c.Enabled)
            {
                return new ChannelStatus(c.Id, c.ModeId, name, c.FrequencyHz, false, ChannelState.Disabled, null, 0, ChannelDecoderStats.Empty, 0, null);
            }

            if (!runners.TryGetValue(c.Id, out var r))
            {
                // A stream covers it but its decoder could not start: say why, not "No stream".
                return failures.TryGetValue(c.Id, out var failure)
                    ? new ChannelStatus(c.Id, c.ModeId, name, c.FrequencyHz, true, ChannelState.Failed, failure.Stream, 0, ChannelDecoderStats.Empty, 0, failure.Error, c.Auto)
                    : new ChannelStatus(c.Id, c.ModeId, name, c.FrequencyHz, true, ChannelState.NotCovered, null, 0, ChannelDecoderStats.Empty, 0, null);
            }

            return new ChannelStatus(c.Id, c.ModeId, name, c.FrequencyHz, true,
                r.Error is null ? ChannelState.Running : ChannelState.Failed,
                r.StreamName, r.BasebandRate, r.Stats, r.DroppedBlocks, r.Error, c.Auto);
        }).OrderBy(s => s.FrequencyHz)];
    }

    private ChannelDefinition Define(string modeId, double frequencyHz, bool enabled)
    {
        var mode = _modes.GetValueOrDefault(modeId);
        if (mode is null)
        {
            _logger.LogWarning("Channel {Khz:0.0} kHz uses mode {Mode}, which is not installed", frequencyHz / 1e3, modeId);
        }

        return new ChannelDefinition(_nextId++, modeId, frequencyHz, enabled, mode);
    }

    private void SaveLocked()
    {
        _settings.Current.Channels = [.. _channels.Select(c => new ChannelSettings { ModeId = c.ModeId, FrequencyHz = c.FrequencyHz, Enabled = c.Enabled })];
        _settings.Save();
    }

    private void Emit(DecodeEvent e) => EventReceived?.Invoke(this, e);

    private void OnTuningChanged(StreamDecoderHost host, StreamTuning tuning)
    {
        _logger.LogInformation("{Stream}: {Rate:0.#} kHz {Kind} at {Centre:0.000000} MHz",
            host.Name, tuning.SampleRate / 1e3, tuning.Kind, tuning.CenterFrequencyHz / 1e6);
        Reassign();
    }

    /// <summary>
    /// Gives each enabled channel to a stream that covers it, and tells every stream its channels.
    /// A channel stays with the stream decoding it while that stream still covers it; otherwise it
    /// goes to the first stream (in attach order) that does.
    /// </summary>
    private void Reassign()
    {
        Dictionary<StreamDecoderHost, List<ChannelDefinition>> assigned;
        lock (_lock)
        {
            var hosts = _hosts;
            assigned = hosts.ToDictionary(h => h, _ => new List<ChannelDefinition>());
            var owners = new Dictionary<int, StreamDecoderHost>();
            foreach (var channel in _channels.Concat(_auto))
            {
                if (!channel.Enabled || channel.Mode is not { } mode)
                {
                    continue;
                }

                var (low, high) = (mode.Channel.LowHz(channel.FrequencyHz), mode.Channel.HighHz(channel.FrequencyHz));
                var host = _owners.TryGetValue(channel.Id, out var owner) && hosts.Contains(owner) && owner.Tuning.Covers(low, high)
                    ? owner
                    : hosts.FirstOrDefault(h => h.Tuning.Covers(low, high));
                if (host is not null)
                {
                    assigned[host].Add(channel);
                    owners[channel.Id] = host;
                }
            }

            _owners.Clear();
            foreach (var (id, host) in owners)
            {
                _owners[id] = host;
            }

            // Tell the streams while still holding the lock, so two reassignments cannot interleave.
            foreach (var (host, list) in assigned)
            {
                host.SetChannels(list);
            }
        }

        ChannelsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task DetachAsync(StreamDecoderHost host, IDisposable subscription)
    {
        subscription.Dispose();
        lock (_lock)
        {
            _hosts.Remove(host);
        }

        await host.DisposeAsync().ConfigureAwait(false);
        _logger.LogInformation("Stopped decoding stream {Stream}", host.Name);
        Reassign();
    }

    public async ValueTask DisposeAsync()
    {
        List<StreamDecoderHost> hosts;
        lock (_lock)
        {
            hosts = [.. _hosts];
            _hosts.Clear();
        }

        foreach (var host in hosts)
        {
            await host.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Attachment(DecoderEngine engine, StreamDecoderHost host, IDisposable subscription) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await engine.DetachAsync(host, subscription).ConfigureAwait(false);
            }
        }
    }
}
