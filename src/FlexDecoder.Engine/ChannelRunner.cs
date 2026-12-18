using System.Threading.Channels;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Engine;

/// <summary>
/// One channel inside a stream: its extractor (run on the stream's worker) and its decoder
/// (run on a worker of its own, fed through a bounded queue).
/// </summary>
internal sealed class ChannelRunner : IDisposable
{
    private readonly IDecoderMode _mode;
    private readonly Channel<(float[]? Iq, DateTimeOffset Time)> _queue; // null Iq: flush
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger _logger;
    private readonly Task _worker;
    private ChannelExtractor _extractor;
    private StreamTuning _tuning;
    private IChannelDecoder? _decoder;
    private long _dropped;
    private volatile string? _error;

    /// <exception cref="ArgumentOutOfRangeException">The channel does not fit in the stream.</exception>
    public ChannelRunner(ChannelDefinition definition, IDecoderMode mode, StreamTuning tuning, string streamName,
        Action<DecodeEvent> emit, int queueBlocks, ILogger logger)
    {
        Definition = definition;
        StreamName = streamName;
        _mode = mode;
        _logger = logger;
        _tuning = tuning;
        _extractor = CreateExtractor(tuning);
        BasebandRate = _extractor.OutputRate;
        _queue = Channel.CreateBounded<(float[]?, DateTimeOffset)>(
            new BoundedChannelOptions(queueBlocks) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });

        var context = new ChannelContext(definition.FrequencyHz, BasebandRate, streamName, e =>
        {
            try
            {
                emit(e);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handling an event from {Mode} on {Khz:0.0} kHz failed", _mode.Id, Definition.FrequencyHz / 1e3);
            }
        });
        _decoder = mode.CreateDecoder(context);
        _worker = Task.Run(() => RunAsync(_cts.Token));
    }

    public ChannelDefinition Definition { get; }

    public string StreamName { get; }

    public double BasebandRate { get; }

    public long DroppedBlocks => Interlocked.Read(ref _dropped);

    public string? Error => _error;

    public ChannelDecoderStats Stats => _decoder?.Stats ?? ChannelDecoderStats.Empty;

    private ChannelExtractor CreateExtractor(StreamTuning tuning)
    {
        var spec = _mode.Channel;
        return new ChannelExtractor(tuning.SampleRate, tuning.CenterFrequencyHz, Definition.FrequencyHz,
            spec.SignalOffsetHz, spec.PassbandHalfWidthHz, spec.TargetRate);
    }

    /// <summary>
    /// Follows a retune of the stream without restarting the decoder, when only the centre moved
    /// and the channel still fits. Returns false when the runner must be replaced.
    /// </summary>
    public bool TryRetune(StreamTuning tuning)
    {
        if (tuning == _tuning)
        {
            return _error is null;
        }

        if (_error is not null || tuning.Kind != _tuning.Kind || tuning.SampleRate != _tuning.SampleRate)
        {
            return false;
        }

        try
        {
            var extractor = CreateExtractor(tuning);

            // The new extractor starts from nothing, so the decoder's run of samples breaks here.
            Flush();
            _extractor = extractor;
            _tuning = tuning;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>Extracts the channel from a wideband block and queues it for the decoder. Called on the stream's worker.</summary>
    public void Feed(float[] wideband, DateTimeOffset time)
    {
        if (_error is not null)
        {
            return;
        }

        var baseband = _extractor.Process(wideband);
        if (baseband.Length > 0 && !_queue.Writer.TryWrite((baseband, time)))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>Tells the decoder its input has ended or broken, in order with the samples already queued.</summary>
    public void Flush()
    {
        if (_error is null)
        {
            _queue.Writer.TryWrite((null, default));
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (iq, time) in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (iq is null)
                    {
                        _decoder?.Flush();
                    }
                    else
                    {
                        _decoder?.Process(iq, time);
                    }
                }
                catch (Exception ex)
                {
                    _error = ex.Message;
                    _logger.LogError(ex, "{Mode} decoder on {Khz:0.0} kHz failed; it stops until the channel is rebuilt",
                        _mode.Id, Definition.FrequencyHz / 1e3);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Lets the decoder finish what is queued and what is in progress (it is flushed), then stops it.</summary>
    public void Dispose()
    {
        Flush();
        _queue.Writer.TryComplete();
        try
        {
            if (!_worker.Wait(TimeSpan.FromSeconds(5)))
            {
                _cts.Cancel();
                _worker.Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (AggregateException)
        {
        }

        _decoder?.Dispose();
        _decoder = null;
        _cts.Dispose();
    }
}
