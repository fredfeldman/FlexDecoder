using System.Globalization;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Kiwi;

/// <summary>
/// I/Q from a KiwiSDR over the network: one receiver channel in IQ mode, about 12 kHz wide
/// (20 kHz on Kiwis in their wide mode). Public Kiwis allow guests for a limited time and a few
/// channels at once; the Kiwi's own messages say why it refused or dropped the connection.
/// </summary>
public sealed class KiwiSdrSource : SignalSourceBase, ITunableSource
{
    public const double DefaultCenterFrequencyHz = 10_000_000;
    public const string ClientName = "FlexDecoder";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepalivePeriod = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<IKiwiTransport> _transportFactory;
    private readonly ILogger _logger;
    private readonly string? _password;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IKiwiTransport? _transport;
    private CancellationTokenSource? _runCts;
    private Task? _receiveLoop;
    private Task? _keepaliveLoop;
    private TaskCompletionSource<string?> _ready = new();
    private double _centerHz;
    private bool _agc;
    private int _manualGainDb;
    private double _maxHz = 32e6;
    private long _lastSampleTicks;
    private long _adcOverflows;

    public KiwiSdrSource(string host, int port, double centerHz, string? password = null, bool agc = true, int manualGainDb = 50,
        Func<IKiwiTransport>? transportFactory = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        if (!IsTunable(centerHz, 32e6))
        {
            throw new ArgumentOutOfRangeException(nameof(centerHz), RangeMessage(centerHz, 32e6));
        }

        Host = host;
        Port = port;
        _centerHz = centerHz;
        _password = password;
        _agc = agc;
        _manualGainDb = manualGainDb;
        _transportFactory = transportFactory ?? (() => new WebSocketKiwiTransport());
        _logger = (ILogger?)loggerFactory?.CreateLogger<KiwiSdrSource>() ?? NullLogger.Instance;
    }

    public string Host { get; }

    public int Port { get; }

    public override string Name => $"KiwiSDR {Host}:{Port}";

    public override SampleKind Kind => SampleKind.Complex;

    public bool Agc => _agc;

    public int ManualGainDb => _manualGainDb;

    /// <summary>Signal strength the Kiwi last reported, dBm.</summary>
    public double RssiDbm { get; private set; } = double.NaN;

    /// <summary>Frames the Kiwi flagged with an ADC overflow.</summary>
    public long AdcOverflows => Interlocked.Read(ref _adcOverflows);

    /// <summary>The Kiwi's top frequency (30 or 32 MHz), once it has said.</summary>
    public double MaxFrequencyHz => _maxHz;

    private static bool IsTunable(double hz, double maxHz) => hz > 0 && hz <= maxHz;

    private static string RangeMessage(double hz, double maxHz) =>
        $"{hz / 1e3:0.###} kHz is outside this KiwiSDR's range (0–{maxHz / 1e6:0.#} MHz).";

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Connecting to {Host}:{Port}…");
            _ready = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _adcOverflows, 0);
            RssiDbm = double.NaN;
            string? failure;
            try
            {
                failure = await ConnectAndSetUpAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or UriFormatException)
            {
                failure = ex is OperationCanceledException
                    ? cancellationToken.IsCancellationRequested ? "Cancelled." : $"{Host}:{Port} did not answer in time."
                    : $"Could not connect to {Host}:{Port}: {ex.Message}";
            }

            if (failure is not null)
            {
                _logger.LogWarning("KiwiSDR {Host}:{Port} did not start: {Why}", Host, Port, failure);
                await CloseConnectionAsync().ConfigureAwait(false);
                SetState(SignalSourceState.Faulted, failure);
                return;
            }

            SetState(SignalSourceState.Running, RunningMessage());
            _keepaliveLoop = Task.Run(() => KeepaliveLoopAsync(_runCts!.Token));
        }
        finally
        {
            _gate.Release();
        }
    }

    private string RunningMessage() =>
        $"Streaming {SampleRate / 1000:0.###} kHz I/Q{(_password is null ? "" : " (with password)")}.";

    /// <summary>Connects, authenticates and waits until the Kiwi has sent its sample rate. Returns null on success, else why not.</summary>
    private async Task<string?> ConnectAndSetUpAsync(CancellationToken ct)
    {
        _runCts = new CancellationTokenSource();
        _transport = _transportFactory();
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(ConnectTimeout);
            await _transport.ConnectAsync(KiwiProtocol.SoundUri(Host, Port, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), connectCts.Token).ConfigureAwait(false);
        }

        await _transport.SendAsync(KiwiProtocol.Auth(_password), ct).ConfigureAwait(false);
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_transport, _runCts.Token));
        var done = await Task.WhenAny(_ready.Task, Task.Delay(SetupTimeout, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return done == _ready.Task ? await _ready.Task.ConfigureAwait(false) : $"{Host}:{Port} connected but sent no sample rate.";
    }

    private async Task ReceiveLoopAsync(IKiwiTransport transport, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var message = await transport.ReceiveAsync(ct).ConfigureAwait(false);
                if (message is null)
                {
                    Fail(_ready.Task.IsCompleted
                        ? "The KiwiSDR closed the connection (guest time limit reached, or kicked by its owner?)."
                        : "The KiwiSDR closed the connection.");
                    return;
                }

                await HandleAsync(KiwiProtocol.Parse(message), transport, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested)
            {
                Fail($"Connection to the KiwiSDR lost: {ex.Message}");
            }
        }
    }

    internal async Task HandleAsync(KiwiFrame frame, IKiwiTransport transport, CancellationToken ct)
    {
        switch (frame)
        {
            case KiwiSound sound:
                Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
                RssiDbm = sound.RssiDbm;
                if (sound.AdcOverflow)
                {
                    Interlocked.Increment(ref _adcOverflows);
                }

                if (sound.Samples.Length > 0 && SampleRate > 0)
                {
                    Publish(sound.Samples);
                }

                break;
            case KiwiMessage msg:
                foreach (var (name, value) in msg.Parameters)
                {
                    await HandleParameterAsync(name, value, transport, ct).ConfigureAwait(false);
                }

                break;
        }
    }

    private async Task HandleParameterAsync(string name, string? value, IKiwiTransport transport, CancellationToken ct)
    {
        switch (name)
        {
            case "audio_rate" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var audioRate):
                await transport.SendAsync(KiwiProtocol.AudioRateOk(audioRate), ct).ConfigureAwait(false);
                break;
            case "sample_rate" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate > 0:
                _logger.LogInformation("KiwiSDR {Host}:{Port}: sample rate {Rate} S/s", Host, Port, rate);
                SetTuning(rate, _centerHz);
                Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
                foreach (var command in new[]
                {
                    KiwiProtocol.Squelch,
                    KiwiProtocol.GenAttn,
                    KiwiProtocol.Gen,
                    KiwiProtocol.Ident(ClientName),
                    KiwiProtocol.IqMode(_centerHz, KiwiProtocol.HalfWidthFor(rate)),
                    KiwiProtocol.Agc(_agc, _manualGainDb),
                    KiwiProtocol.Compression,
                    KiwiProtocol.Keepalive,
                })
                {
                    await transport.SendAsync(command, ct).ConfigureAwait(false);
                }

                _ready.TrySetResult(null);
                break;
            case "bandwidth" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bandwidth) && bandwidth > 0:
                _maxHz = bandwidth;
                break;
            case "too_busy":
                Fail($"All {value ?? "the"} channels of this KiwiSDR are in use. Try again later, or another receiver.");
                break;
            case "badp" when value is "1" or "2" or "3" or "4":
                Fail("This KiwiSDR needs a password, or the password is wrong.");
                break;
            case "badp" when value is "5" or "6" or "7":
                Fail($"This KiwiSDR refused the connection (badp={value}): it may allow only local or registered users.");
                break;
            case "down":
                Fail("This KiwiSDR is down (being updated or restarted). Try again later.");
                break;
            case "redirect":
                Fail($"This KiwiSDR has moved to {Uri.UnescapeDataString(value ?? "")}.");
                break;
            case "inactivity_timeout":
                _logger.LogInformation("KiwiSDR {Host}:{Port}: inactivity timeout {Minutes} min", Host, Port, value);
                break;
        }
    }

    /// <summary>Before set-up finishes, fails the start; afterwards, faults the running stream.</summary>
    private void Fail(string why)
    {
        if (!_ready.TrySetResult(why))
        {
            _ = Task.Run(() => FaultAsync(why));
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

            _logger.LogWarning("KiwiSDR {Host}:{Port}: {Why}", Host, Port, why);
            await CloseConnectionAsync().ConfigureAwait(false);
            SetState(SignalSourceState.Faulted, why);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task KeepaliveLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(KeepalivePeriod);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (Environment.TickCount64 - Interlocked.Read(ref _lastSampleTicks) > SampleTimeout.TotalMilliseconds)
                {
                    _ = Task.Run(() => FaultAsync("No samples from the KiwiSDR for 10 seconds."));
                    return;
                }

                try
                {
                    if (_transport is { } transport)
                    {
                        await transport.SendAsync(KiwiProtocol.Keepalive, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // The receive loop notices a dead connection and reports it.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (!IsTunable(centerHz, _maxHz))
        {
            return RangeMessage(centerHz, _maxHz);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_transport is not { } transport || State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            try
            {
                await transport.SendAsync(KiwiProtocol.IqMode(centerHz, KiwiProtocol.HalfWidthFor(SampleRate)), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                return $"Could not retune: {ex.Message}";
            }

            _logger.LogInformation("KiwiSDR retuned: {Old:0.000} → {New:0.000} kHz", _centerHz / 1e3, centerHz / 1e3);
            _centerHz = centerHz;
            SetTuning(SampleRate, centerHz);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>AGC on, or a fixed gain (dB) with it off; sent at once when running. Returns null on success.</summary>
    public async Task<string?> SetAgcAsync(bool agc, int manualGainDb, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _agc = agc;
            _manualGainDb = manualGainDb;
            if (_transport is not { } transport || State != SignalSourceState.Running)
            {
                return null;
            }

            try
            {
                await transport.SendAsync(KiwiProtocol.Agc(agc, manualGainDb), ct).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                return $"Could not set the gain: {ex.Message}";
            }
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
                await CloseConnectionAsync().ConfigureAwait(false);
                return;
            }

            SetState(SignalSourceState.Stopping);
            await CloseConnectionAsync().ConfigureAwait(false);
            SetState(SignalSourceState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CloseConnectionAsync()
    {
        _runCts?.Cancel();
        foreach (var loop in new[] { _receiveLoop, _keepaliveLoop })
        {
            if (loop is not null)
            {
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }
        }

        _receiveLoop = _keepaliveLoop = null;
        if (Interlocked.Exchange(ref _transport, null) is { } transport)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        _runCts?.Dispose();
        _runCts = null;
    }
}
