using FlexDecoder.Signal.Cat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.SoundCard;

/// <summary>What a sound-card stream records and what it represents.</summary>
/// <param name="DeviceId">Capture endpoint, or null for Windows' default recording device.</param>
/// <param name="DeviceName">Name to show for the device.</param>
/// <param name="Mode">Audio from one channel or both, or I/Q from the two.</param>
/// <param name="FrequencyHz">Audio: the radio's USB dial frequency. I/Q: the centre frequency. With CAT, the radio's dial wins.</param>
/// <param name="Cat">CAT link to tune the radio and read its dial (Hamlib rigctld or Kenwood serial), or null for none.</param>
public sealed record SoundCardOptions(string? DeviceId, string DeviceName, SoundCardMode Mode, double FrequencyHz, CatOptions? Cat = null);

/// <summary>
/// A sound card as a signal source: a receiver's audio output (USB, any radio, any band) or the
/// I/Q of a sound-card SDR such as a SoftRock. With CAT control (Hamlib rigctld) the app tunes the
/// radio and follows its dial; without, the frequency is what the user says it is tuned to, and
/// <see cref="SetFrequencyAsync"/> follows a manual retune.
/// </summary>
public sealed class SoundCardSource : SignalSourceBase, ITunableSource
{
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CatPollInterval = TimeSpan.FromSeconds(1);
    private const int CatFailuresBeforeWarning = 3;

    private readonly ISoundCardDriver _driver;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferLock = new();
    private SoundCardOptions _options;
    private ISoundCardCapture? _capture;
    private Timer? _watchdog;
    private Timer? _catPoll;
    private readonly IRigControl? _rig;
    private int _polling;
    private int _catFailures;
    private long _lastData;
    private float[] _scratch = [];
    private float[] _buffer = [];
    private int _fill;

    public SoundCardSource(SoundCardOptions options, ISoundCardDriver? driver = null, ILoggerFactory? loggerFactory = null, IRigControl? rig = null)
    {
        if (!IsValidFrequency(options.FrequencyHz))
        {
            throw new ArgumentOutOfRangeException(nameof(options), RangeMessage(options.FrequencyHz));
        }

        _options = options;
        _driver = driver ?? WasapiSoundCardDriver.Instance;
        _logger = (ILogger?)loggerFactory?.CreateLogger<SoundCardSource>() ?? NullLogger.Instance;
        _rig = rig ?? options.Cat?.Create();
    }

    /// <summary>True with CAT control: the app can tune the radio.</summary>
    public bool CanRetune => _rig is not null;

    /// <summary>Where the radio is controlled from, or null without CAT.</summary>
    public string? CatDescription => _rig?.Description;

    /// <summary>The radio's mode as CAT reports it (USB, PKTUSB …), once started with CAT.</summary>
    public string? RigMode { get; private set; }

    public SoundCardOptions Options => _options;

    public override string Name => $"Sound card {_options.DeviceName}";

    public override SampleKind Kind => IsIq ? SampleKind.Complex : SampleKind.Real;

    private bool IsIq => SoundCardSamples.PerFrame(_options.Mode) == 2;

    /// <summary>The format Windows delivers, once started.</summary>
    public SoundCardFormat? Format { get; private set; }

    private static bool IsValidFrequency(double hz) => hz is >= 0 and <= 6e9;

    private static string RangeMessage(double hz) => $"{hz / 1e3:0.###} kHz is outside 0 – 6 GHz.";

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Opening {_options.DeviceName}…");
            try
            {
                await Task.Run(OpenAndStart, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SoundCardException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "Sound card {Device} did not start", _options.DeviceName);
                CloseCapture();
                SetState(SignalSourceState.Faulted, ex is OperationCanceledException ? "Cancelled." : ex.Message);
                return;
            }

            SetState(SignalSourceState.Running, $"{_options.DeviceName}: {Format}, {(IsIq ? "I/Q" : "audio")}{CatNote()}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private string CatNote()
    {
        if (_rig is null)
        {
            return "";
        }

        var note = $", tuned by {_rig.Description}";
        return !IsIq && RigMode is { } mode && mode.Contains("LSB", StringComparison.OrdinalIgnoreCase)
            ? note + $" (the radio is in {mode}: decoders expect USB)"
            : note;
    }

    private async Task OpenAndStart()
    {
        if (_rig is not null)
        {
            try
            {
                await _rig.ConnectAsync().ConfigureAwait(false);
                var dial = await _rig.GetFrequencyAsync().ConfigureAwait(false);
                _options = _options with { FrequencyHz = dial };
                RigMode = await GetModeOrNullAsync().ConfigureAwait(false);
            }
            catch (CatException ex)
            {
                throw new SoundCardException($"CAT: {ex.Message}", ex);
            }
        }

        var capture = _driver.Open(_options.DeviceId);
        _capture = capture;
        var format = capture.Format;
        Format = format;
        if (format.SampleRate <= 0 || format.BytesPerFrame <= 0)
        {
            throw new SoundCardException($"{capture.Name} reports no usable format ({format}).");
        }

        if (IsIq && format.Channels < 2)
        {
            throw new SoundCardException($"{capture.Name} is mono: I/Q needs a stereo input.");
        }

        lock (_bufferLock)
        {
            // About 10 ms per block.
            _buffer = new float[SoundCardSamples.PerFrame(_options.Mode) * Math.Max(64, format.SampleRate / 100)];
            _fill = 0;
        }

        SetTuning(format.SampleRate, _options.FrequencyHz);
        capture.DataAvailable += OnData;
        capture.Stopped += OnStopped;
        Interlocked.Exchange(ref _lastData, Environment.TickCount64);
        capture.Start();
        _watchdog = new Timer(_ => CheckForSilence(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        if (_rig is not null)
        {
            _catFailures = 0;
            _catPoll = new Timer(_ => _ = PollDialAsync(), null, CatPollInterval, CatPollInterval);
        }

        _logger.LogInformation("Sound card {Device}: {Format}, {Mode} at {Frequency:0.000000} MHz", capture.Name, format, _options.Mode, _options.FrequencyHz / 1e6);
    }

    private void OnData(ReadOnlyMemory<byte> data)
    {
        Interlocked.Exchange(ref _lastData, Environment.TickCount64);
        if (Format is not { } format)
        {
            return;
        }

        var needed = (data.Length / format.BytesPerFrame) * SoundCardSamples.PerFrame(_options.Mode);
        lock (_bufferLock)
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            if (_scratch.Length < needed)
            {
                _scratch = new float[needed];
            }

            var n = SoundCardSamples.Convert(data.Span, format, _options.Mode, _scratch);
            Gather(_scratch.AsSpan(0, n));
        }
    }

    /// <summary>Called with the buffer lock held.</summary>
    private void Gather(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            var n = Math.Min(samples.Length, _buffer.Length - _fill);
            samples[..n].CopyTo(_buffer.AsSpan(_fill));
            _fill += n;
            samples = samples[n..];
            if (_fill == _buffer.Length)
            {
                Publish(_buffer);
                _buffer = new float[_buffer.Length];
                _fill = 0;
            }
        }
    }

    private void OnStopped(Exception? error)
    {
        if (State == SignalSourceState.Running)
        {
            _ = FaultAsync(error is null
                ? $"{_options.DeviceName} stopped recording (unplugged or disabled?)."
                : $"{_options.DeviceName} stopped recording: {error.Message}");
        }
    }

    private async Task<string?> GetModeOrNullAsync()
    {
        try
        {
            return await _rig!.GetModeAsync().ConfigureAwait(false);
        }
        catch (CatException ex)
        {
            // Some radios cannot report the mode; the frequency is what matters.
            _logger.LogDebug(ex, "CAT mode");
            return null;
        }
    }

    /// <summary>Follows the radio's dial when it is tuned by hand. Skips a beat while a retune holds the gate.</summary>
    internal async Task PollDialAsync()
    {
        if (_rig is null || Interlocked.Exchange(ref _polling, 1) == 1)
        {
            return;
        }

        try
        {
            if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                if (State != SignalSourceState.Running)
                {
                    return;
                }

                double dial;
                try
                {
                    dial = await _rig.GetFrequencyAsync().ConfigureAwait(false);
                }
                catch (CatException ex)
                {
                    if (++_catFailures == CatFailuresBeforeWarning)
                    {
                        _logger.LogWarning(ex, "CAT: {Rig} stopped answering", _rig.Description);
                        SetStatusMessage($"CAT: {ex.Message} The frequency shown may be stale.");
                    }

                    return;
                }

                if (_catFailures >= CatFailuresBeforeWarning)
                {
                    SetStatusMessage($"CAT: {_rig.Description} answering again.");
                }

                _catFailures = 0;
                if (Math.Abs(dial - _options.FrequencyHz) >= 1)
                {
                    _logger.LogInformation("CAT: the radio moved to {Dial:0.000000} MHz", dial / 1e6);
                    MoveTo(dial);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    /// <summary>Labels what follows with <paramref name="hz"/>, dropping a part-filled block from the old frequency. Gate held.</summary>
    private void MoveTo(double hz)
    {
        _options = _options with { FrequencyHz = hz };
        if (State == SignalSourceState.Running)
        {
            lock (_bufferLock)
            {
                _fill = 0;
                SetTuning(SampleRate, hz);
            }
        }
    }

    /// <summary>Tunes the radio over CAT (audio: the USB dial; I/Q: the centre). Returns null on success.</summary>
    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (_rig is null)
        {
            return "No CAT control for this sound card: tune the radio by hand and enter its frequency.";
        }

        if (!IsValidFrequency(centerHz))
        {
            return RangeMessage(centerHz);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            try
            {
                await _rig.SetFrequencyAsync(centerHz, ct).ConfigureAwait(false);
            }
            catch (CatException ex)
            {
                return ex.Message;
            }

            _logger.LogInformation("CAT: tuned {Old:0.000000} → {New:0.000000} MHz", _options.FrequencyHz / 1e6, centerHz / 1e6);
            MoveTo(centerHz);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CheckForSilence()
    {
        if (State == SignalSourceState.Running && Environment.TickCount64 - Interlocked.Read(ref _lastData) > SampleTimeout.TotalMilliseconds)
        {
            _ = FaultAsync($"No audio from {_options.DeviceName} for 5 seconds (unplugged?).");
        }
    }

    private async Task FaultAsync(string why)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return;
            }

            _logger.LogWarning("Sound card {Device}: {Why}", _options.DeviceName, why);
            CloseCapture();
            SetState(SignalSourceState.Faulted, why);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The radio was retuned by hand: labels what follows with <paramref name="frequencyHz"/>
    /// (audio: the USB dial; I/Q: the centre). Returns null on success.
    /// </summary>
    public async Task<string?> SetFrequencyAsync(double frequencyHz, CancellationToken ct = default)
    {
        if (!IsValidFrequency(frequencyHz))
        {
            return RangeMessage(frequencyHz);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            MoveTo(frequencyHz);
            return null;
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
            if (State is SignalSourceState.Stopped or SignalSourceState.Faulted)
            {
                CloseCapture();
                return;
            }

            SetState(SignalSourceState.Stopping);
            await Task.Run(CloseCapture).ConfigureAwait(false);
            SetState(SignalSourceState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CloseCapture()
    {
        Interlocked.Exchange(ref _watchdog, null)?.Dispose();
        Interlocked.Exchange(ref _catPoll, null)?.Dispose();
        if (_rig is not null)
        {
            // Closes the connection only; the next start opens a new one.
            _rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var capture = Interlocked.Exchange(ref _capture, null);
        if (capture is not null)
        {
            capture.DataAvailable -= OnData;
            capture.Stopped -= OnStopped;
            try
            {
                capture.Stop();
            }
            catch (SoundCardException ex)
            {
                _logger.LogDebug(ex, "Sound card stop");
            }

            capture.Dispose();
        }

        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
