using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Signal.Flex;

/// <summary>
/// Connection to a FlexRadio's SmartSDR TCP API (port 4992). Sends <c>C&lt;seq&gt;|command</c>
/// lines and matches each <c>R&lt;seq&gt;|...</c> reply to its command; status and message
/// lines are raised as events.
/// </summary>
public sealed class FlexApiClient(ILogger<FlexApiClient> logger) : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<uint, TaskCompletionSource<FlexReply>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpClient? _tcp;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;
    private Task? _readLoop;
    private int _sequence;
    private bool _disconnectRaised;

    public string? RadioVersion { get; private set; }

    public uint? Handle { get; private set; }

    public bool IsConnected => _tcp?.Connected == true && _readLoop is { IsCompleted: false };

    /// <summary>Status line: the handle it concerns and the status text.</summary>
    public event EventHandler<(uint Handle, string Text)>? StatusReceived;

    public event EventHandler<(uint Number, string Text)>? MessageReceived;

    /// <summary>Raised once when the connection ends, with the reason (null after a normal disconnect).</summary>
    public event EventHandler<string?>? Disconnected;

    public async Task ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (_tcp is not null)
        {
            throw new InvalidOperationException("Already connected.");
        }

        _tcp = new TcpClient { NoDelay = true };
        await _tcp.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);

        var stream = _tcp.GetStream();
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        _cts = new CancellationTokenSource();
        _readLoop = Task.Run(() => ReadLoopAsync(new StreamReader(stream, Encoding.UTF8), _cts.Token));

        // The radio greets with a V (version) line and an H (handle) line.
        var done = await Task.WhenAny(_handshake.Task, Task.Delay(HandshakeTimeout, cancellationToken)).ConfigureAwait(false);
        if (done != _handshake.Task)
        {
            await DisconnectAsync().ConfigureAwait(false);
            throw new TimeoutException($"No SmartSDR API greeting from {host}:{port}.");
        }

        logger.LogInformation("Connected to FlexRadio API at {Host}:{Port}: version {Version}, handle {Handle:X8}",
            host, port, RadioVersion, Handle);
    }

    /// <summary>Sends a command and waits for its reply.</summary>
    public async Task<FlexReply> SendCommandAsync(string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (_writer is null || !IsConnected)
        {
            throw new InvalidOperationException("Not connected to the radio.");
        }

        var seq = (uint)Interlocked.Increment(ref _sequence);
        var tcs = new TaskCompletionSource<FlexReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;

        try
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _writer.WriteLineAsync($"C{seq}|{command}".AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            logger.LogDebug("→ C{Seq}|{Command}", seq, command);
            var reply = await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            logger.LogDebug("← R{Seq} {Reply}", seq, reply);
            return reply;
        }
        finally
        {
            _pending.TryRemove(seq, out _);
        }
    }

    public async Task DisconnectAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        _tcp?.Dispose();
        if (_readLoop is not null)
        {
            try
            {
                await _readLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        _tcp = null;
        _writer = null;
        _readLoop = null;
        _cts?.Dispose();
        _cts = null;
        RaiseDisconnected(null);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken ct)
    {
        string? reason = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    reason = "The radio closed the connection.";
                    break;
                }

                HandleLine(line);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            reason = ct.IsCancellationRequested ? null : $"Connection lost: {ex.Message}";
        }

        foreach (var (_, tcs) in _pending)
        {
            tcs.TrySetException(new IOException(reason ?? "Disconnected from the radio."));
        }

        _handshake.TrySetException(new IOException(reason ?? "Disconnected before the radio greeted."));
        if (reason is not null)
        {
            logger.LogWarning("FlexRadio API: {Reason}", reason);
            RaiseDisconnected(reason);
        }
    }

    private void HandleLine(string raw)
    {
        var line = FlexApiLine.Parse(raw.TrimEnd('\r'));
        switch (line.Kind)
        {
            case FlexApiLineKind.Version:
                RadioVersion = line.Text;
                break;

            case FlexApiLineKind.Handle:
                Handle = line.Number;
                _handshake.TrySetResult();
                break;

            case FlexApiLineKind.Reply:
                if (_pending.TryGetValue(line.Number, out var tcs))
                {
                    tcs.TrySetResult(new FlexReply(line.Code, line.Text));
                }

                break;

            case FlexApiLineKind.Status:
                logger.LogDebug("S {Handle:X8} {Text}", line.Number, line.Text);
                StatusReceived?.Invoke(this, (line.Number, line.Text));
                break;

            case FlexApiLineKind.Message:
                logger.LogInformation("FlexRadio message {Number:X8}: {Text}", line.Number, line.Text);
                MessageReceived?.Invoke(this, (line.Number, line.Text));
                break;

            default:
                logger.LogDebug("Unrecognised API line: {Line}", raw);
                break;
        }
    }

    private void RaiseDisconnected(string? reason)
    {
        if (_disconnectRaised)
        {
            return;
        }

        _disconnectRaised = true;
        Disconnected?.Invoke(this, reason);
    }
}
