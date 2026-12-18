using System.Net.Sockets;

namespace FlexDecoder.Signal.OpenHpsdr;

/// <summary>
/// One receiver of an OpenHPSDR radio (Hermes-Lite 2, Hermes, ANAN) as a stream of I/Q. Made by
/// <see cref="OpenHpsdrSession"/>, which carries all the radio's receivers over one connection.
/// The app owns the tuning: each receiver retunes on its own.
/// </summary>
public sealed class OpenHpsdrSource : SignalSourceBase, ITunableSource
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferLock = new();
    private float[] _buffer = [];
    private int _fill;
    private double _centerHz;

    internal OpenHpsdrSource(OpenHpsdrSession session, int index, double centerHz)
    {
        Session = session;
        Index = index;
        _centerHz = centerHz;
    }

    public OpenHpsdrSession Session { get; }

    /// <summary>The receiver's place in the radio, from 0.</summary>
    public int Index { get; }

    public override string Name => $"{Session.Radio.BoardName} {Session.Radio.Address.Address} RX{Index + 1}";

    public override SampleKind Kind => SampleKind.Complex;

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Connecting to the {Session.Radio.Description}…");
            lock (_bufferLock)
            {
                // About 10 ms per block.
                _buffer = new float[2 * Math.Max(256, Session.SampleRate / 100)];
                _fill = 0;
                SetTuning(Session.SampleRate, _centerHz);
            }

            try
            {
                await Session.AttachAsync(this, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OpenHpsdrException or SocketException or OperationCanceledException)
            {
                ClearBuffer();
                SetState(SignalSourceState.Faulted, ex is OperationCanceledException ? "Cancelled." : ex.Message);
                return;
            }

            SetState(SignalSourceState.Running,
                $"Receiver {Index + 1} of {Session.ReceiverCount} at {Session.SampleRate / 1e3:0} kHz, firmware {Session.Radio.CodeVersion / 10.0:0.0}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public override async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var running = State is not (SignalSourceState.Stopped or SignalSourceState.Faulted);
            if (running)
            {
                SetState(SignalSourceState.Stopping);
            }

            await Session.DetachAsync(this).ConfigureAwait(false);
            ClearBuffer();
            if (running)
            {
                SetState(SignalSourceState.Stopped);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>From the session's read thread: gathers I/Q into blocks of about 10 ms.</summary>
    internal void OnSamples(ReadOnlySpan<float> iq)
    {
        lock (_bufferLock)
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            while (!iq.IsEmpty)
            {
                var n = Math.Min(iq.Length, _buffer.Length - _fill);
                iq[..n].CopyTo(_buffer.AsSpan(_fill));
                _fill += n;
                iq = iq[n..];
                if (_fill == _buffer.Length)
                {
                    Publish(_buffer);
                    _buffer = new float[_buffer.Length];
                    _fill = 0;
                }
            }
        }
    }

    internal void CountLost(int packets) => CountLostPackets(packets);

    /// <summary>The connection failed: fault this receiver (on another thread; the session holds its own lock).</summary>
    internal void OnSessionFailed(string why) => _ = Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                ClearBuffer();
                SetState(SignalSourceState.Faulted, why);
            }
        }
        finally
        {
            _gate.Release();
        }
    });

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (!Session.IsTunable(centerHz))
        {
            return Session.RangeMessage(centerHz);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            Session.SetFrequency(Index, centerHz);
            _centerHz = centerHz;
            lock (_bufferLock)
            {
                // A part-filled block holds samples from the old frequency: drop it.
                _fill = 0;
                SetTuning(SampleRate, centerHz);
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ClearBuffer()
    {
        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
