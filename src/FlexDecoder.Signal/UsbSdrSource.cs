using Microsoft.Extensions.Logging;

namespace FlexDecoder.Signal;

/// <summary>Receives samples from a USB receiver: interleaved I, Q floats (±1.0 full scale) and how many samples were lost before them.</summary>
public delegate void IqSamplesHandler(ReadOnlySpan<float> interleavedIq, long droppedSamples);

/// <summary>
/// What a USB I/Q receiver whose library calls back with samples has in common (HackRF, bladeRF):
/// opening on a worker, gathering transfers into blocks of about 10 ms, a watchdog that faults
/// the stream when the receiver stops, retuning and stopping under one gate. The app owns the tuning.
/// </summary>
public abstract class UsbSdrSource : SignalSourceBase, ITunableSource
{
    private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferLock = new();
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdog;
    private float[] _buffer = [];
    private int _fill;
    private long _lastSampleTicks;
    private bool _open;

    protected UsbSdrSource(int sampleRate, double centerHz, ILogger logger)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        RequestedSampleRate = sampleRate;
        CenterHz = centerHz;
        Logger = logger;
    }

    protected ILogger Logger { get; }

    /// <summary>The sample rate asked for, samples per second.</summary>
    public int RequestedSampleRate { get; }

    /// <summary>The centre frequency asked for, Hz; follows retunes.</summary>
    public double CenterHz { get; private set; }

    public override SampleKind Kind => SampleKind.Complex;

    /// <summary>The receiver as status messages name it ("HackRF One …5f4f").</summary>
    protected abstract string Label { get; }

    /// <summary>Null when <paramref name="hz"/> can be tuned, else why not.</summary>
    protected abstract string? CheckFrequency(double hz);

    /// <summary>Opens and configures the receiver (on a worker thread); throws a library exception on failure.</summary>
    protected abstract void OpenDevice();

    /// <summary>Starts the receiver calling <see cref="OnSamples"/>.</summary>
    protected abstract void StartDevice();

    protected abstract void SetDeviceFrequency(double hz);

    /// <summary>Why the receiver stopped streaming by itself (unplugged …), or null while it streams.</summary>
    protected abstract string? DeviceStopReason { get; }

    /// <summary>Stops and closes the receiver; may be called when it never opened, or twice.</summary>
    protected abstract void CloseDevice();

    /// <summary>Whether <paramref name="ex"/> is the receiver's library failing (shown, not thrown).</summary>
    protected abstract bool IsDeviceException(Exception ex);

    /// <summary>The status line once streaming.</summary>
    protected virtual string RunningMessage => $"{Label}: streaming at {SampleRate / 1e3:0.###} kHz.";

    /// <summary>Lets a receiver clean up samples (DC removal …) as they are gathered; runs under the buffer lock.</summary>
    protected virtual void Condition(Span<float> iq)
    {
    }

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            if (CheckFrequency(CenterHz) is { } bad)
            {
                SetState(SignalSourceState.Faulted, bad);
                return;
            }

            SetState(SignalSourceState.Starting, $"Opening {Label}…");
            try
            {
                await Task.Run(OpenAndStart, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsDeviceException(ex) || ex is OperationCanceledException)
            {
                Logger.LogWarning(ex, "{Label} did not start", Label);
                Close();
                SetState(SignalSourceState.Faulted, ex is OperationCanceledException ? "Cancelled." : ex.Message);
                return;
            }

            SetState(SignalSourceState.Running, RunningMessage);
            _watchdogCts = new CancellationTokenSource();
            _watchdog = Task.Run(() => WatchdogAsync(_watchdogCts.Token));
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OpenAndStart()
    {
        _open = true;
        OpenDevice();
        lock (_bufferLock)
        {
            // About 10 ms per block.
            _buffer = new float[2 * Math.Max(256, RequestedSampleRate / 100)];
            _fill = 0;
        }

        SetTuning(RequestedSampleRate, CenterHz);
        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        StartDevice();
        Logger.LogInformation("{Label} streaming: {Rate} S/s at {Centre:0.000000} MHz", Label, RequestedSampleRate, CenterHz / 1e6);
    }

    /// <summary>Runs on the library's thread: gathers transfers into blocks of about 10 ms.</summary>
    protected internal void OnSamples(ReadOnlySpan<float> iq, long droppedSamples)
    {
        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        if (droppedSamples > 0)
        {
            CountLostPackets(1);
        }

        lock (_bufferLock)
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            while (!iq.IsEmpty)
            {
                var n = Math.Min(iq.Length, _buffer.Length - _fill) & ~1;
                if (n == 0)
                {
                    return;
                }

                var into = _buffer.AsSpan(_fill, n);
                iq[..n].CopyTo(into);
                Condition(into);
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

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (CheckFrequency(centerHz) is { } bad)
        {
            return bad;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_open || State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            try
            {
                SetDeviceFrequency(centerHz);
            }
            catch (Exception ex) when (IsDeviceException(ex))
            {
                return ex.Message;
            }

            Logger.LogInformation("{Label} retuned: {Old:0.000000} → {New:0.000000} MHz", Label, CenterHz / 1e6, centerHz / 1e6);
            CenterHz = centerHz;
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

    /// <summary>
    /// Records a setting change and, when running, applies it at once under the gate.
    /// Returns null on success (or when not running: it applies at the next start), else why not.
    /// </summary>
    protected async Task<string?> ChangeAsync(Action record, Action apply, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            record();
            if (!_open || State != SignalSourceState.Running)
            {
                return null;
            }

            try
            {
                apply();
                return null;
            }
            catch (Exception ex) when (IsDeviceException(ex))
            {
                return ex.Message;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(WatchdogPeriod);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var stopped = DeviceStopReason;
                var silent = Environment.TickCount64 - Interlocked.Read(ref _lastSampleTicks) > SampleTimeout.TotalMilliseconds;
                if (stopped is null && !silent)
                {
                    continue;
                }

                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (State == SignalSourceState.Running)
                    {
                        var why = stopped ?? $"No samples from the {Label} for 5 seconds (unplugged?).";
                        Logger.LogWarning("{Label}: {Why}", Label, why);
                        Close();
                        SetState(SignalSourceState.Faulted, why);
                    }
                }
                finally
                {
                    _gate.Release();
                }

                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override async Task StopAsync()
    {
        _watchdogCts?.Cancel();
        if (_watchdog is { } watchdog)
        {
            await watchdog.ConfigureAwait(false);
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _watchdogCts?.Dispose();
            _watchdogCts = null;
            _watchdog = null;
            if (State is SignalSourceState.Stopped or SignalSourceState.Faulted)
            {
                Close();
                return;
            }

            SetState(SignalSourceState.Stopping);
            await Task.Run(Close).ConfigureAwait(false);
            SetState(SignalSourceState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Close()
    {
        if (!_open)
        {
            return;
        }

        _open = false;
        try
        {
            CloseDevice();
        }
        catch (Exception ex) when (IsDeviceException(ex))
        {
            Logger.LogDebug(ex, "{Label} close", Label);
        }

        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
