namespace FlexDecoder.Signal;

/// <summary>
/// Reads one source's samples and hands every block to each subscriber in turn (recorder,
/// decoder, spectrum display…). A source's channel has a single reader; this is it.
/// Subscribers run on the fan-out's thread and must be quick or hand work off. A subscriber
/// that throws is reported through <see cref="SubscriberFailed"/> and does not stop the others.
/// </summary>
public sealed class SampleFanOut
{
    private readonly Lock _lock = new();
    private Action<SampleBlock>[] _subscribers = [];

    /// <summary>Raised on the fan-out's thread when a subscriber throws; the block still reaches the rest.</summary>
    public event Action<Exception>? SubscriberFailed;

    /// <summary>Adds a subscriber; dispose the result to remove it.</summary>
    public IDisposable Subscribe(Action<SampleBlock> subscriber)
    {
        lock (_lock)
        {
            _subscribers = [.. _subscribers, subscriber];
        }

        return new Subscription(this, subscriber);
    }

    /// <summary>Pumps the source until its channel completes or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(ISignalSource source, CancellationToken ct)
    {
        var reader = source.Samples;
        try
        {
            await foreach (var block in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                foreach (var subscriber in Volatile.Read(ref _subscribers))
                {
                    try
                    {
                        subscriber(block);
                    }
                    catch (Exception ex)
                    {
                        SubscriberFailed?.Invoke(ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Unsubscribe(Action<SampleBlock> subscriber)
    {
        lock (_lock)
        {
            _subscribers = [.. _subscribers.Where(s => s != subscriber)];
        }
    }

    private sealed class Subscription(SampleFanOut owner, Action<SampleBlock> subscriber) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unsubscribe(subscriber);
            }
        }
    }
}
