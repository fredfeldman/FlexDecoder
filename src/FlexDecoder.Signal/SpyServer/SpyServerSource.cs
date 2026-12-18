using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.SpyServer;

/// <summary>What a SpyServer stream connects to and asks for.</summary>
/// <param name="Host">Server name or address.</param>
/// <param name="Port">TCP port (5555 unless the owner chose another).</param>
/// <param name="CenterHz">Centre frequency.</param>
/// <param name="MaxSampleRate">The widest I/Q rate wanted (0: the widest the server allows); the server's rates halve from its device's.</param>
/// <param name="GainIndex">The receiver's gain step, sent only when this client controls the receiver; null leaves it alone.</param>
public sealed record SpyServerOptions(string Host, int Port, double CenterHz, int MaxSampleRate = 0, int? GainIndex = null);

/// <summary>
/// I/Q from a SpyServer over the network: an Airspy HF+, Airspy R2/Mini or RTL-SDR shared by its
/// owner (public ones are listed at airspy.com/directory). The first client controls the receiver
/// and can tune it anywhere; later clients tune within the span the first one set. Up to the
/// device's full rate, as the owner allows, so many channels can be decoded from one connection.
/// </summary>
public sealed class SpyServerSource : SignalSourceBase, ITunableSource
{
    public const string ClientName = "FlexDecoder";
    public const double DefaultCenterFrequencyHz = 10_000_000;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _bufferLock = new();
    private SpyServerOptions _options;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _runCts;
    private Task? _receiveLoop;
    private Task? _watchdog;
    private TaskCompletionSource<SpyServerDeviceInfo> _deviceInfo = new();
    private TaskCompletionSource<SpyServerClientSync> _firstSync = new();
    private volatile SpyServerClientSync? _sync;
    private float[] _buffer = [];
    private int _fill;
    private float[] _converted = [];
    private int _format = SpyServerProtocol.FormatInt16;
    private long _lastSampleTicks;
    private uint? _lastSequence;

    public SpyServerSource(SpyServerOptions options, ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Port);
        if (options.CenterHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The centre frequency must be above 0 Hz.");
        }

        _options = options;
        _logger = (ILogger?)loggerFactory?.CreateLogger<SpyServerSource>() ?? NullLogger.Instance;
    }

    public SpyServerOptions Options => _options;

    public override string Name => $"SpyServer {_options.Host}:{_options.Port}";

    public override SampleKind Kind => SampleKind.Complex;

    /// <summary>The server's receiver, once connected.</summary>
    public SpyServerDeviceInfo? Device { get; private set; }

    /// <summary>Whether this client controls the receiver (it was first), once connected.</summary>
    public bool CanControl => _sync?.CanControl ?? false;

    /// <summary>Where this client may tune, Hz, once connected.</summary>
    public (long Minimum, long Maximum)? TuningRange => _sync is { } s ? (s.MinimumIqCenterFrequency, s.MaximumIqCenterFrequency) : null;

    /// <summary>The sample format in use, once streaming.</summary>
    public string FormatName => SpyServerProtocol.FormatName(_format);

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Connecting to {_options.Host}:{_options.Port}…");
            try
            {
                await ConnectAndStartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SpyServerException or SocketException or IOException or OperationCanceledException or TimeoutException)
            {
                _logger.LogWarning(ex, "SpyServer {Host}:{Port} did not start", _options.Host, _options.Port);
                await CloseAsync().ConfigureAwait(false);
                SetState(SignalSourceState.Faulted, ex switch
                {
                    OperationCanceledException when cancellationToken.IsCancellationRequested => "Cancelled.",
                    SocketException s => $"Could not connect to {_options.Host}:{_options.Port}: {s.Message}",
                    OperationCanceledException or TimeoutException => $"{_options.Host}:{_options.Port} did not answer in time.",
                    _ => ex.Message,
                });
                return;
            }

            SetState(SignalSourceState.Running, StatusLine());
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConnectAndStartAsync(CancellationToken ct)
    {
        _deviceInfo = new TaskCompletionSource<SpyServerDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _firstSync = new TaskCompletionSource<SpyServerClientSync>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sync = null;
        _lastSequence = null;

        var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        _client = client;
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(ConnectTimeout);
            await client.ConnectAsync(_options.Host, _options.Port, connect.Token).ConfigureAwait(false);
        }

        _stream = client.GetStream();
        _runCts = new CancellationTokenSource();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_stream, _runCts.Token));
        await WriteAsync(SpyServerProtocol.Hello(ClientName), ct).ConfigureAwait(false);

        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(SetupTimeout);
        var device = await _deviceInfo.Task.WaitAsync(setup.Token).ConfigureAwait(false);
        var sync = await _firstSync.Task.WaitAsync(setup.Token).ConfigureAwait(false);
        Device = device;
        if (device.DeviceType == 0)
        {
            throw new SpyServerException($"{_options.Host} has no receiver ready (busy, or its device is unplugged).");
        }

        if (SpyServerProtocol.ChooseRate(device, _options.MaxSampleRate) is not var (decimation, rate))
        {
            throw new SpyServerException($"{_options.Host} offers no I/Q rate to this client.");
        }

        if (CheckFrequency(_options.CenterHz, sync) is { } bad)
        {
            throw new SpyServerException(bad);
        }

        _format = device.ForcedIqFormat is >= SpyServerProtocol.FormatUInt8 and <= SpyServerProtocol.FormatFloat ? device.ForcedIqFormat : SpyServerProtocol.FormatInt16;
        lock (_bufferLock)
        {
            // About 10 ms per block.
            _buffer = new float[2 * Math.Max(256, rate / 100)];
            _fill = 0;
            SetTuning(rate, _options.CenterHz);
        }

        await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingStreamingMode, SpyServerProtocol.StreamModeIqOnly), ct).ConfigureAwait(false);
        await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingIqFormat, (uint)_format), ct).ConfigureAwait(false);
        await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingIqDecimation, (uint)decimation), ct).ConfigureAwait(false);
        await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingIqFrequency, (uint)Math.Round(_options.CenterHz)), ct).ConfigureAwait(false);
        if (sync.CanControl && _options.GainIndex is { } gain)
        {
            await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingGain, (uint)Math.Clamp(gain, 0, device.MaximumGainIndex)), ct).ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingStreamingEnabled, 1), ct).ConfigureAwait(false);
        _watchdog = Task.Run(() => WatchdogAsync(_runCts.Token));
        _logger.LogInformation("SpyServer {Host}:{Port}: {Device} {Serial:X8}, {Rate} S/s (decimation {Decimation}), {Format}, {Control}",
            _options.Host, _options.Port, device.DeviceName, device.Serial, rate, decimation, FormatName, sync.CanControl ? "in control" : "shared");
    }

    private string StatusLine()
    {
        var control = CanControl ? "in control of the receiver"
            : TuningRange is var (lo, hi) ? $"sharing the receiver: tune within {lo / 1e3:0.###}–{hi / 1e3:0.###} kHz"
            : "sharing the receiver";
        return $"{Device?.DeviceName}: {SampleRate / 1e3:0.###} kHz, {FormatName}, {control}.";
    }

    /// <summary>Null when <paramref name="hz"/> can be tuned, else why not.</summary>
    private string? CheckFrequency(double hz, SpyServerClientSync? sync)
    {
        if (Device is { } d && d.MaximumFrequency > d.MinimumFrequency && (hz < d.MinimumFrequency || hz > d.MaximumFrequency))
        {
            return $"{hz / 1e3:0.###} kHz is outside the {d.DeviceName}'s range ({d.MinimumFrequency / 1e3:0.###}–{d.MaximumFrequency / 1e3:0.###} kHz).";
        }

        if (sync is { CanControl: false } s && s.MaximumIqCenterFrequency > s.MinimumIqCenterFrequency
            && (hz < s.MinimumIqCenterFrequency || hz > s.MaximumIqCenterFrequency))
        {
            return $"Another client controls this receiver: tune within {s.MinimumIqCenterFrequency / 1e3:0.###}–{s.MaximumIqCenterFrequency / 1e3:0.###} kHz.";
        }

        return null;
    }

    private async Task WriteAsync(byte[] command, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stream is not { } stream)
            {
                throw new SpyServerException("Not connected.");
            }

            await stream.WriteAsync(command, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[SpyServerProtocol.MessageHeaderLength];
        var body = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                var h = SpyServerProtocol.ReadHeader(header);
                if (h.BodyLength > SpyServerProtocol.MaxBodyLength)
                {
                    throw new SpyServerException($"The server sent a message of {h.BodyLength:N0} bytes: not a SpyServer?");
                }

                if (h.Protocol >> 16 != SpyServerProtocol.ProtocolVersion >> 16)
                {
                    throw new SpyServerException($"The server speaks protocol {h.Protocol >> 24}.{(h.Protocol >> 16) & 0xFF}, not 2.0: not a SpyServer, or a version this client does not know.");
                }

                if (body.Length < h.BodyLength)
                {
                    body = new byte[h.BodyLength];
                }

                await stream.ReadExactlyAsync(body.AsMemory(0, h.BodyLength), ct).ConfigureAwait(false);
                Handle(h, body.AsSpan(0, h.BodyLength));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var why = ex switch
            {
                EndOfStreamException => $"{_options.Host} closed the connection (full, a time limit, or the owner stopped it).",
                SpyServerException => ex.Message,
                _ => $"The connection to {_options.Host} failed: {ex.Message}",
            };
            _deviceInfo.TrySetException(new SpyServerException(why));
            _firstSync.TrySetException(new SpyServerException(why));
            Fail(why);
        }
        catch (Exception)
        {
            // Stopping closed the connection under the read.
        }
    }

    private void Handle(SpyServerProtocol.MessageHeader h, ReadOnlySpan<byte> body)
    {
        switch (h.Type)
        {
            case SpyServerProtocol.MessageDeviceInfo:
                _deviceInfo.TrySetResult(SpyServerProtocol.ReadDeviceInfo(body));
                break;
            case SpyServerProtocol.MessageClientSync:
                var sync = SpyServerProtocol.ReadClientSync(body);
                var wasControlling = _sync?.CanControl;
                _sync = sync;
                if (!_firstSync.TrySetResult(sync) && wasControlling != sync.CanControl && State == SignalSourceState.Running)
                {
                    SetStatusMessage(StatusLine());
                }

                break;
            case SpyServerProtocol.MessageUInt8Iq:
            case SpyServerProtocol.MessageInt16Iq:
            case SpyServerProtocol.MessageInt24Iq:
            case SpyServerProtocol.MessageFloatIq:
                OnIq(h, body);
                break;
        }
    }

    private void OnIq(SpyServerProtocol.MessageHeader h, ReadOnlySpan<byte> body)
    {
        Interlocked.Exchange(ref _lastSampleTicks, Environment.TickCount64);
        if (_lastSequence is { } last && h.Sequence != unchecked(last + 1))
        {
            CountLostPackets(1);
        }

        _lastSequence = h.Sequence;
        var format = h.Type - SpyServerProtocol.MessageUInt8Iq + SpyServerProtocol.FormatUInt8;
        var pairs = body.Length / Math.Max(1, SpyServerProtocol.BytesPerPair(format));
        if (_converted.Length < 2 * pairs)
        {
            _converted = new float[2 * pairs];
        }

        var n = SpyServerProtocol.ConvertIq(body, format, _converted);
        ReadOnlySpan<float> iq = _converted.AsSpan(0, n);
        lock (_bufferLock)
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            while (!iq.IsEmpty)
            {
                var take = Math.Min(iq.Length, _buffer.Length - _fill);
                iq[..take].CopyTo(_buffer.AsSpan(_fill));
                _fill += take;
                iq = iq[take..];
                if (_fill == _buffer.Length)
                {
                    Publish(_buffer);
                    _buffer = new float[_buffer.Length];
                    _fill = 0;
                }
            }
        }
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (Environment.TickCount64 - Interlocked.Read(ref _lastSampleTicks) > SampleTimeout.TotalMilliseconds)
                {
                    Fail($"No samples from {_options.Host} for 10 seconds.");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Fail(string why) => _ = Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return;
            }

            _logger.LogWarning("SpyServer {Host}:{Port}: {Why}", _options.Host, _options.Port, why);
            await CloseAsync().ConfigureAwait(false);
            SetState(SignalSourceState.Faulted, why);
        }
        finally
        {
            _gate.Release();
        }
    });

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (centerHz <= 0)
        {
            return "The centre frequency must be above 0 Hz.";
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            if (CheckFrequency(centerHz, _sync) is { } bad)
            {
                return bad;
            }

            try
            {
                await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingIqFrequency, (uint)Math.Round(centerHz)), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or SpyServerException)
            {
                return $"Could not retune: {ex.Message}";
            }

            _logger.LogInformation("SpyServer retuned: {Old:0.000000} → {New:0.000000} MHz", _options.CenterHz / 1e6, centerHz / 1e6);
            _options = _options with { CenterHz = centerHz };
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

    /// <summary>Changes the receiver's gain step (only when this client controls it). Returns null on success, else why not.</summary>
    public async Task<string?> SetGainAsync(int? gainIndex, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _options = _options with { GainIndex = gainIndex };
            if (State != SignalSourceState.Running || gainIndex is not { } gain || Device is not { } device)
            {
                return null;
            }

            if (!CanControl)
            {
                return $"Another client controls the receiver on {_options.Host}: the gain stays as it is.";
            }

            try
            {
                await WriteAsync(SpyServerProtocol.SetSetting(SpyServerProtocol.SettingGain, (uint)Math.Clamp(gain, 0, device.MaximumGainIndex)), ct).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is IOException or SocketException or SpyServerException)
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
                await CloseAsync().ConfigureAwait(false);
                return;
            }

            SetState(SignalSourceState.Stopping);
            await CloseAsync().ConfigureAwait(false);
            SetState(SignalSourceState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CloseAsync()
    {
        _runCts?.Cancel();
        _client?.Dispose();
        foreach (var task in new[] { _receiveLoop, _watchdog })
        {
            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
                {
                }
            }
        }

        _runCts?.Dispose();
        _runCts = null;
        _receiveLoop = null;
        _watchdog = null;
        _client = null;
        _stream = null;
        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
