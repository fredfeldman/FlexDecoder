using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Airspy;

/// <summary>Gain settings of an Airspy HF+.</summary>
/// <param name="Agc">HF AGC on (the receiver sets its own gain).</param>
/// <param name="AgcHighThreshold">With AGC on: the higher AGC threshold.</param>
/// <param name="AttenuationDb">With AGC off: attenuator, 0–48 dB in 6 dB steps.</param>
/// <param name="Lna">The front-end LNA (+6 dB).</param>
public sealed record AirspyHfGain(bool Agc = true, bool AgcHighThreshold = false, int AttenuationDb = 0, bool Lna = false)
{
    public static AirspyHfGain Default { get; } = new();
}

/// <summary>
/// I/Q from an Airspy HF+ (Discovery, Dual Port, Ranger) over USB, through Airspy's own library.
/// The app owns the tuning: it sets the centre frequency and can retune it at any time.
/// </summary>
public sealed class AirspyHfSource : SignalSourceBase, ITunableSource
{
    /// <summary>Rates offered before a receiver is opened, samples per second (all HF+ firmware has these).</summary>
    public static IReadOnlyList<int> CommonSampleRates { get; } = [912_000, 768_000, 456_000, 384_000, 256_000, 192_000];

    /// <summary>768 kHz: the widest rate whose whole span is free of the edge roll-off.</summary>
    public const int DefaultSampleRate = 768_000;

    public const double DefaultCenterFrequencyHz = 10_000_000;

    private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);

    private readonly IAirspyHfDriver _driver;
    private readonly ILogger _logger;
    private readonly int _requestedRate;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferLock = new();
    private double _centerHz;
    private AirspyHfGain _gain;
    private IAirspyHfDevice? _device;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdog;
    private float[] _buffer = [];
    private int _fill;
    private long _lastSampleTicks;

    public AirspyHfSource(ulong serial, int sampleRate, double centerHz, AirspyHfGain? gain = null, IAirspyHfDriver? driver = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (!IsTunable(centerHz))
        {
            throw new ArgumentOutOfRangeException(nameof(centerHz), RangeMessage(centerHz));
        }

        Serial = serial;
        _requestedRate = sampleRate;
        _centerHz = centerHz;
        _gain = gain ?? AirspyHfGain.Default;
        _driver = driver ?? AirspyHfNativeDriver.Instance;
        _logger = (ILogger?)loggerFactory?.CreateLogger<AirspyHfSource>() ?? NullLogger.Instance;
    }

    public ulong Serial { get; }

    public override string Name => $"Airspy HF+ {Serial:X16}";

    public override SampleKind Kind => SampleKind.Complex;

    public AirspyHfGain Gain => _gain;

    /// <summary>Firmware of the open receiver, once started.</summary>
    public string? Firmware { get; private set; }

    /// <summary>Rates the open receiver offers, once started.</summary>
    public IReadOnlyList<int> DeviceSampleRates { get; private set; } = [];

    /// <summary>HF+ tuning ranges: 0–31 MHz (HF) and 60–260 MHz (VHF).</summary>
    public static bool IsTunable(double hz) => hz is > 0 and <= 31e6 or >= 60e6 and <= 260e6;

    private static string RangeMessage(double hz) =>
        $"{hz / 1e3:0.###} kHz is outside the Airspy HF+ ranges (0–31 MHz and 60–260 MHz).";

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Opening Airspy HF+ {Serial:X16}…");
            try
            {
                await Task.Run(OpenAndStart, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AirspyHfException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "Airspy HF+ {Serial:X16} did not start", Serial);
                CloseDevice();
                SetState(SignalSourceState.Faulted, ex is OperationCanceledException ? "Cancelled." : ex.Message);
                return;
            }

            SetState(SignalSourceState.Running,
                $"Streaming at {SampleRate / 1000:0.#} kHz{(string.IsNullOrEmpty(Firmware) ? "" : $", firmware {Firmware}")}.");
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
        var device = _driver.Open(Serial);
        _device = device;
        Firmware = device.Firmware;
        DeviceSampleRates = device.SampleRates;
        if (DeviceSampleRates.Count > 0 && !DeviceSampleRates.Contains(_requestedRate))
        {
            throw new AirspyHfException(
                $"This receiver does not offer {_requestedRate / 1000:0.#} kHz. It offers {string.Join(", ", DeviceSampleRates.Select(r => $"{r / 1000:0.#}"))} kHz.");
        }

        device.SetSampleRate(_requestedRate);
        device.SetFrequency(_centerHz);
        ApplyGain(device, _gain);

        // About 10 ms per block: few enough blocks per second at 912 kHz, little delay at 192 kHz.
        lock (_bufferLock)
        {
            _buffer = new float[2 * Math.Max(256, _requestedRate / 100)];
            _fill = 0;
        }

        SetTuning(_requestedRate, _centerHz);
        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        device.Start(OnSamples);
        _logger.LogInformation("Airspy HF+ {Serial:X16} streaming: {Rate} S/s at {Centre:0.000000} MHz, firmware {Firmware}, gain {Gain}",
            Serial, _requestedRate, _centerHz / 1e6, Firmware, _gain);
    }

    private static void ApplyGain(IAirspyHfDevice device, AirspyHfGain gain)
    {
        device.SetAgc(gain.Agc, gain.AgcHighThreshold);
        device.SetAttenuatorSteps(gain.Agc ? 0 : Math.Clamp((int)Math.Round(gain.AttenuationDb / 6.0), 0, 8));
        device.SetLna(gain.Lna);
    }

    /// <summary>Runs on the library's thread: gathers transfers into blocks of about 10 ms.</summary>
    internal void OnSamples(ReadOnlySpan<float> iq, long droppedSamples)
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

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (!IsTunable(centerHz))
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
            catch (AirspyHfException ex)
            {
                return ex.Message;
            }

            _logger.LogInformation("Airspy HF+ retuned: {Old:0.000000} → {New:0.000000} MHz", _centerHz / 1e6, centerHz / 1e6);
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

    /// <summary>Changes the gain settings; applied at once when running, else at the next start. Returns null on success.</summary>
    public async Task<string?> SetGainAsync(AirspyHfGain gain, CancellationToken ct = default)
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
                ApplyGain(device, gain);
                _logger.LogInformation("Airspy HF+ gain: {Gain}", gain);
                return null;
            }
            catch (AirspyHfException ex)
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
                var stopped = _device is { IsStreaming: false };
                var silent = Environment.TickCount64 - Interlocked.Read(ref _lastSampleTicks) > SampleTimeout.TotalMilliseconds;
                if (!stopped && !silent)
                {
                    continue;
                }

                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (State == SignalSourceState.Running)
                    {
                        var why = stopped ? "The receiver stopped streaming (unplugged?)." : "No samples from the receiver for 5 seconds (unplugged?).";
                        _logger.LogWarning("Airspy HF+ {Serial:X16}: {Why}", Serial, why);
                        CloseDevice();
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
        catch (AirspyHfException ex)
        {
            _logger.LogDebug(ex, "Airspy HF+ stop");
        }

        device.Dispose();
        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
