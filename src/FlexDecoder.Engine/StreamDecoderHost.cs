using System.Threading.Channels;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;
using FlexDecoder.Signal;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Engine;

/// <summary>
/// Decodes the channels assigned to one stream. Blocks are queued off the stream's fan-out
/// thread; a worker cuts each channel out (NCO + FIR decimator) and hands the baseband to that
/// channel's decoder, which runs on a worker of its own behind a bounded queue. A slow decoder
/// loses its own blocks (counted) and never holds up the stream or the other channels.
/// </summary>
internal sealed class StreamDecoderHost : IAsyncDisposable
{
    // DAX IQ arrives in small packets (≈ 256 pairs); 4096 blocks is several seconds of slack.
    private const int StreamQueueBlocks = 4096;
    private const int ChannelQueueBlocks = 2048;

    private readonly Channel<SampleBlock> _queue = Channel.CreateBounded<SampleBlock>(
        new BoundedChannelOptions(StreamQueueBlocks) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly Action<StreamDecoderHost, StreamTuning> _tuningChanged;
    private readonly Action<DecodeEvent> _emit;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private IReadOnlyList<ChannelDefinition> _wanted = [];
    private Dictionary<int, ChannelRunner> _runners = [];
    private Dictionary<int, ChannelStartFailure> _failures = [];
    private volatile bool _rebuild;
    private StreamTuning _tuning;
    private long _droppedBlocks;
    private readonly StreamClock _clock = new();
    private bool _idleFlushed;

    /// <summary>How long without samples before the channels are told their input has ended.</summary>
    internal static TimeSpan IdleFlushAfter { get; set; } = TimeSpan.FromSeconds(2);

    public StreamDecoderHost(string name, Action<StreamDecoderHost, StreamTuning> tuningChanged, Action<DecodeEvent> emit, ILogger logger)
    {
        Name = name;
        _tuningChanged = tuningChanged;
        _emit = emit;
        _logger = logger;
        _worker = Task.Run(() => RunAsync(_cts.Token));
    }

    public string Name { get; }

    /// <summary>Tuning seen on the last block; default until the first block with a known rate and frequency.</summary>
    public StreamTuning Tuning
    {
        get
        {
            lock (_lock)
            {
                return _tuning;
            }
        }
    }

    /// <summary>Blocks lost because this host fell behind the stream.</summary>
    public long DroppedBlocks => Interlocked.Read(ref _droppedBlocks);

    /// <summary>Queues a block from the stream. Called on the fan-out thread; never blocks.</summary>
    public void Post(SampleBlock block)
    {
        if (!_queue.Writer.TryWrite(block))
        {
            Interlocked.Increment(ref _droppedBlocks);
        }
    }

    /// <summary>Sets the channels this stream should decode; takes effect on the next block.</summary>
    public void SetChannels(IReadOnlyList<ChannelDefinition> channels)
    {
        lock (_lock)
        {
            _wanted = channels;
        }

        _rebuild = true;
    }

    /// <summary>Runners now active, for status.</summary>
    public IReadOnlyList<ChannelRunner> Runners
    {
        get
        {
            lock (_lock)
            {
                return [.. _runners.Values];
            }
        }
    }

    /// <summary>
    /// Channels given to this stream that could not start (the passband does not fit the stream,
    /// the mode refused the rate…), with the reason, so the channel list can say so rather than
    /// "No stream". Tried again on the next retune or channel change.
    /// </summary>
    public IReadOnlyList<ChannelStartFailure> StartFailures
    {
        get
        {
            lock (_lock)
            {
                return [.. _failures.Values];
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var reader = _queue.Reader;
        while (!ct.IsCancellationRequested)
        {
            // Wait for samples; when none come for a while (stream stopped or stalled), let the
            // decoders finish what they have rather than hold it until the stream resumes.
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(IdleFlushAfter);
                try
                {
                    if (!await reader.WaitToReadAsync(idle.Token).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    FlushIdle();
                    continue;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            while (reader.TryRead(out var block))
            {
                try
                {
                    Process(block);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{Stream}: processing a block failed; channels will be rebuilt", Name);
                    _rebuild = true;
                }
            }
        }
    }

    /// <summary>The stream has gone quiet: flush every channel once; the next block starts a new run.</summary>
    internal void FlushIdle()
    {
        if (_idleFlushed || _clock.Origin is null)
        {
            return;
        }

        _idleFlushed = true;
        FlushRunners();
        _clock.Reset();
    }

    private void FlushRunners()
    {
        Dictionary<int, ChannelRunner> runners;
        lock (_lock)
        {
            runners = _runners;
        }

        foreach (var runner in runners.Values)
        {
            runner.Flush();
        }
    }

    internal void Process(SampleBlock block)
    {
        var tuning = new StreamTuning(block.Kind, block.SampleRate, block.CenterFrequencyHz);
        if (!tuning.IsKnown)
        {
            return;
        }

        bool tuningChanged;
        lock (_lock)
        {
            tuningChanged = tuning != _tuning;
            _tuning = tuning;
        }

        if (tuningChanged)
        {
            // The engine reassigns channels across streams and calls SetChannels, which sets _rebuild.
            _tuningChanged(this, tuning);
            _rebuild = true;
        }

        if (_rebuild)
        {
            _rebuild = false;
            Rebuild(tuning);
        }

        Dictionary<int, ChannelRunner> runners;
        lock (_lock)
        {
            runners = _runners;
        }

        if (runners.Count == 0)
        {
            return;
        }

        // Time blocks by counting samples, so decoders can time what they find to the sample.
        // A block that does not follow on (source restarted, samples lost) breaks every channel's run.
        _idleFlushed = false;
        if (!_clock.Follows(block))
        {
            _logger.LogInformation("{Stream}: the sample stream broke; flushing the channels", Name);
            FlushRunners();
            _clock.Reset();
        }

        var before = _clock.Origin is null ? 0 : _clock.Samples;
        _clock.Add(block);
        var start = _clock.TimeOf(TimeSpan.FromSeconds(before / block.SampleRate));

        var iq = block.Kind == SampleKind.Complex ? block.Samples : RealToComplex(block.Samples);
        foreach (var runner in runners.Values)
        {
            runner.Feed(iq, start);
        }
    }

    /// <summary>Real audio as I/Q with Q = 0: the band above the dial frequency stays where it was.</summary>
    private static float[] RealToComplex(float[] real)
    {
        var iq = new float[real.Length * 2];
        for (var i = 0; i < real.Length; i++)
        {
            iq[2 * i] = real[i];
        }

        return iq;
    }

    /// <summary>Stops a runner off the stream's worker: it drains its queue and flushes first, which may take a moment.</summary>
    private void Retire(ChannelRunner? runner)
    {
        if (runner is not null)
        {
            _ = Task.Run(runner.Dispose);
        }
    }

    private void Rebuild(StreamTuning tuning)
    {
        IReadOnlyList<ChannelDefinition> wanted;
        Dictionary<int, ChannelRunner> old;
        lock (_lock)
        {
            wanted = _wanted;
            old = _runners;
        }

        var next = new Dictionary<int, ChannelRunner>();
        var failures = new Dictionary<int, ChannelStartFailure>();
        foreach (var definition in wanted)
        {
            if (definition.Mode is not { } mode)
            {
                continue;
            }

            if (old.Remove(definition.Id, out var existing) && existing.Definition == definition
                && existing.TryRetune(tuning))
            {
                next[definition.Id] = existing;
                continue;
            }

            Retire(existing);
            try
            {
                next[definition.Id] = new ChannelRunner(definition, mode, tuning, Name, _emit, ChannelQueueBlocks, _logger);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Stream}: cannot decode {Mode} on {Khz:0.0} kHz", Name, mode.Id, definition.FrequencyHz / 1e3);
                failures[definition.Id] = new ChannelStartFailure(definition, Name, ChannelStartFailure.Describe(ex));
            }
        }

        foreach (var runner in old.Values)
        {
            Retire(runner);
        }

        lock (_lock)
        {
            _runners = next;
            _failures = failures;
        }

        _logger.LogInformation("{Stream}: decoding {Count} channel(s) in {Rate:0.#} kHz at {Centre:0.000000} MHz: {Channels}",
            Name, next.Count, tuning.SampleRate / 1e3, tuning.CenterFrequencyHz / 1e6,
            string.Join(", ", next.Values.Select(r => $"{r.Definition.ModeId} {r.Definition.FrequencyHz / 1e3:0.0###}")));
    }

    /// <summary>Processes the blocks already queued, then stops every channel (each finishes what it has).</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        if (await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != _worker)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await _worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Dictionary<int, ChannelRunner> runners;
        lock (_lock)
        {
            runners = _runners;
            _runners = [];
            _failures = [];
        }

        await Task.WhenAll(runners.Values.Select(r => Task.Run(r.Dispose))).ConfigureAwait(false);
        _cts.Dispose();
    }
}
