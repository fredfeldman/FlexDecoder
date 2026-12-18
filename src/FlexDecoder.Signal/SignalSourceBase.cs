using System.Diagnostics;
using System.Threading.Channels;

namespace FlexDecoder.Signal;

/// <summary>
/// Common plumbing for sources: state and status, a bounded sample channel that drops the
/// oldest block when full, and running statistics (rate, level, drops).
/// </summary>
public abstract class SignalSourceBase : ISignalSource
{
    private const int ChannelCapacity = 256;

    private readonly Lock _statsLock = new();
    private readonly Stopwatch _rateClock = new();
    private Channel<SampleBlock> _channel = CreateChannel();
    private long _blocks;
    private long _samples;
    private long _dropped;
    private long _lostPackets;
    private long _rateWindowSamples;
    private double _measuredRate;
    private double _levelDbfs = double.NegativeInfinity;
    private DateTimeOffset? _lastBlockAt;

    public abstract string Name { get; }

    public SignalSourceState State { get; private set; } = SignalSourceState.Stopped;

    public string? StatusMessage { get; private set; }

    public abstract SampleKind Kind { get; }

    public double SampleRate { get; private set; }

    public double CenterFrequencyHz { get; private set; }

    public SignalSourceStats Stats
    {
        get
        {
            lock (_statsLock)
            {
                return new SignalSourceStats(_blocks, _samples, _dropped, _lostPackets, _measuredRate, _levelDbfs, _lastBlockAt);
            }
        }
    }

    public ChannelReader<SampleBlock> Samples => _channel.Reader;

    public event EventHandler? StateChanged;

    public abstract Task StartAsync(CancellationToken cancellationToken = default);

    public abstract Task StopAsync();

    public virtual async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    protected void SetState(SignalSourceState state, string? message = null)
    {
        State = state;
        StatusMessage = message;
        if (state == SignalSourceState.Starting)
        {
            ResetForRun();
        }
        else if (state is SignalSourceState.Stopped or SignalSourceState.Faulted)
        {
            _channel.Writer.TryComplete();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    protected void SetStatusMessage(string? message)
    {
        StatusMessage = message;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    protected void SetTuning(double sampleRate, double centerFrequencyHz)
    {
        if (sampleRate == SampleRate && centerFrequencyHz == CenterFrequencyHz)
        {
            return;
        }

        SampleRate = sampleRate;
        CenterFrequencyHz = centerFrequencyHz;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    protected void CountLostPackets(int count)
    {
        lock (_statsLock)
        {
            _lostPackets += count;
        }
    }

    /// <summary>Publishes a block and updates statistics. Safe to call from the receive thread.</summary>
    protected void Publish(float[] samples)
    {
        var block = new SampleBlock(samples, Kind, SampleRate, CenterFrequencyHz, DateTimeOffset.UtcNow);
        var count = block.SampleCount;

        double sumSquares = 0;
        foreach (var s in samples)
        {
            sumSquares += s * s;
        }

        // Mean power per sample (I²+Q² for complex), relative to a full-scale sine/phasor.
        var power = sumSquares / Math.Max(1, count);
        var level = power > 0 ? 10 * Math.Log10(power) : double.NegativeInfinity;

        lock (_statsLock)
        {
            _blocks++;
            _samples += count;
            _lastBlockAt = block.ReceivedAt;
            _levelDbfs = double.IsNegativeInfinity(_levelDbfs) ? level : (0.9 * _levelDbfs) + (0.1 * level);

            _rateWindowSamples += count;
            if (!_rateClock.IsRunning)
            {
                _rateClock.Start();
            }
            else if (_rateClock.Elapsed >= TimeSpan.FromSeconds(2))
            {
                _measuredRate = _rateWindowSamples / _rateClock.Elapsed.TotalSeconds;
                _rateWindowSamples = 0;
                _rateClock.Restart();
            }
        }

        // DropOldest: TryWrite always succeeds; count the evicted block when the channel was full.
        if (_channel.Reader.Count >= ChannelCapacity)
        {
            Interlocked.Increment(ref _dropped);
        }

        _channel.Writer.TryWrite(block);
    }

    private void ResetForRun()
    {
        _channel = CreateChannel();
        lock (_statsLock)
        {
            _blocks = _samples = _dropped = _lostPackets = _rateWindowSamples = 0;
            _measuredRate = 0;
            _levelDbfs = double.NegativeInfinity;
            _lastBlockAt = null;
            _rateClock.Reset();
        }
    }

    private static Channel<SampleBlock> CreateChannel() => Channel.CreateBounded<SampleBlock>(
        new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
        });
}
