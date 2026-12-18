using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Sdrplay;

/// <summary>
/// I/Q from an SDRplay RSP (RSP1, RSP1A, RSP1B, RSP2, RSPduo, RSPdx) through SDRplay's API v3.
/// Zero IF at 2 MS/s, decimated by the API to the rate asked for. The app owns the tuning.
/// </summary>
public sealed class SdrplaySource : SignalSourceBase, ITunableSource
{
    public const double DefaultCenterFrequencyHz = 10_000_000;

    private const float FullScale = 32768f;
    private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);

    private readonly ISdrplayDriver _driver;
    private readonly ILogger _logger;
    private readonly int _requestedRate;
    private readonly SdrplayAntenna _antenna;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferLock = new();
    private double _centerHz;
    private SdrplayGain _gain;
    private ISdrplayDevice? _device;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdog;
    private float[] _buffer = [];
    private int _fill;
    private long _lastSampleTicks;
    private volatile bool _removed;
    private string _runningMessage = "";

    public SdrplaySource(string serial, int sampleRate, double centerHz, SdrplayGain? gain = null, SdrplayAntenna antenna = SdrplayAntenna.Default,
        ISdrplayDriver? driver = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        _ = SdrplayModels.RatePlan(sampleRate);
        if (!SdrplayModels.IsTunable(centerHz))
        {
            throw new ArgumentOutOfRangeException(nameof(centerHz), RangeMessage(centerHz));
        }

        Serial = serial;
        _requestedRate = sampleRate;
        _centerHz = centerHz;
        _gain = gain ?? SdrplayGain.Default;
        _antenna = antenna;
        _driver = driver ?? SdrplayNativeDriver.Instance;
        _logger = (ILogger?)loggerFactory?.CreateLogger<SdrplaySource>() ?? NullLogger.Instance;
    }

    public string Serial { get; }

    /// <summary>The model, once started.</summary>
    public string? Model { get; private set; }

    public override string Name => _antenna == SdrplayAntenna.B ? $"SDRplay {Serial} tuner 2" : $"SDRplay {Serial}";

    public override SampleKind Kind => SampleKind.Complex;

    public SdrplayGain Gain => _gain;

    public SdrplayAntenna Antenna => _antenna;

    /// <summary>Whether the API last reported an ADC overload that is not yet corrected.</summary>
    public bool Overloaded { get; private set; }

    private static string RangeMessage(double hz) => $"{hz / 1e3:0.###} kHz is outside the RSP range (1 kHz – 2 GHz).";

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Opening RSP {Serial}…");
            _removed = false;
            Overloaded = false;
            try
            {
                await Task.Run(OpenAndStart, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SdrplayException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "RSP {Serial} did not start", Serial);
                CloseDevice();
                SetState(SignalSourceState.Faulted, ex is OperationCanceledException ? "Cancelled." : ex.Message);
                return;
            }

            _runningMessage = $"{Model}: streaming at {SampleRate / 1000:0.#} kHz.";
            SetState(SignalSourceState.Running, _runningMessage);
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
        var device = _driver.Open(Serial, _antenna);
        _device = device;
        Model = device.Info.Model;
        lock (_bufferLock)
        {
            // About 10 ms per block.
            _buffer = new float[2 * Math.Max(256, _requestedRate / 100)];
            _fill = 0;
        }

        SetTuning(_requestedRate, _centerHz);
        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        device.Start(new SdrplaySettings(_requestedRate, _centerHz, _gain, _antenna), OnSamples, OnEvent);
        _logger.LogInformation("{Model} {Serial} streaming: {Rate} S/s at {Centre:0.000000} MHz, antenna {Antenna}, gain {Gain}",
            Model, Serial, _requestedRate, _centerHz / 1e6, _antenna, _gain);
    }

    /// <summary>Runs on the API's thread: interleaves, scales and gathers packets into blocks of about 10 ms.</summary>
    internal void OnSamples(ReadOnlySpan<short> i, ReadOnlySpan<short> q, bool rfChanged)
    {
        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        var n = Math.Min(i.Length, q.Length);
        lock (_bufferLock)
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            if (rfChanged)
            {
                // The retune took effect here: what was gathered before it is from the old frequency.
                _fill = 0;
            }

            for (var k = 0; k < n; k++)
            {
                _buffer[_fill++] = i[k] / FullScale;
                _buffer[_fill++] = q[k] / FullScale;
                if (_fill == _buffer.Length)
                {
                    Publish(_buffer);
                    _buffer = new float[_buffer.Length];
                    _fill = 0;
                }
            }
        }
    }

    /// <summary>Runs on the API's thread.</summary>
    internal void OnEvent(SdrplayEventKind kind)
    {
        switch (kind)
        {
            case SdrplayEventKind.OverloadDetected:
                Overloaded = true;
                _logger.LogInformation("RSP {Serial}: ADC overload", Serial);
                SetStatusMessage($"{_runningMessage} Overload: raise the gain reduction or the LNA state.");
                break;
            case SdrplayEventKind.OverloadCorrected:
                Overloaded = false;
                SetStatusMessage(_runningMessage);
                break;
            case SdrplayEventKind.DeviceRemoved:
                // Stopping waits for the API's threads, so it cannot happen on this one.
                _removed = true;
                _ = Task.Run(() => FaultAsync("The RSP was unplugged."));
                break;
        }
    }

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (!SdrplayModels.IsTunable(centerHz))
        {
            return RangeMessage(centerHz);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_device is not { } device || State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            try
            {
                device.SetFrequency(centerHz);
            }
            catch (SdrplayException ex)
            {
                return ex.Message;
            }

            _logger.LogInformation("RSP retuned: {Old:0.000000} → {New:0.000000} MHz", _centerHz / 1e6, centerHz / 1e6);
            _centerHz = centerHz;
            lock (_bufferLock)
            {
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

    /// <summary>Changes the gain; applied at once when running, else at the next start. Returns null on success.</summary>
    public async Task<string?> SetGainAsync(SdrplayGain gain, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _gain = gain;
            if (_device is not { } device || State != SignalSourceState.Running)
            {
                return null;
            }

            try
            {
                device.SetGain(gain);
                _logger.LogInformation("RSP gain: {Gain}", gain);
                return null;
            }
            catch (SdrplayException ex)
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
                if (Environment.TickCount64 - Interlocked.Read(ref _lastSampleTicks) > SampleTimeout.TotalMilliseconds)
                {
                    await FaultAsync("No samples from the RSP for 5 seconds (unplugged, or the SDRplay service stopped?).", ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FaultAsync(string why, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return;
            }

            _logger.LogWarning("RSP {Serial}: {Why}", Serial, why);
            CloseDevice();
            SetState(SignalSourceState.Faulted, why);
        }
        finally
        {
            _gate.Release();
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
                CloseDevice();
                return;
            }

            SetState(SignalSourceState.Stopping);
            await Task.Run(CloseDevice).ConfigureAwait(false);
            SetState(SignalSourceState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CloseDevice()
    {
        var device = Interlocked.Exchange(ref _device, null);
        if (device is null)
        {
            return;
        }

        try
        {
            device.Stop();
        }
        catch (SdrplayException ex)
        {
            _logger.LogDebug(ex, "RSP stop{Removed}", _removed ? " after removal" : "");
        }

        device.Dispose();
        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
