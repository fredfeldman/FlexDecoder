using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace FlexDecoder.Signal.Cat;

/// <summary>CAT control failed: the radio or its control program did not answer, or refused.</summary>
public class CatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Tunes a radio and reads its dial.</summary>
public interface IRigControl : IAsyncDisposable
{
    /// <summary>Where the radio is controlled from, for messages ("rigctld at localhost:4532").</summary>
    string Description { get; }

    Task ConnectAsync(CancellationToken ct = default);

    Task<double> GetFrequencyAsync(CancellationToken ct = default);

    Task SetFrequencyAsync(double hz, CancellationToken ct = default);

    /// <summary>The radio's mode as Hamlib names it (USB, LSB, CW, PKTUSB …).</summary>
    Task<string> GetModeAsync(CancellationToken ct = default);
}

/// <summary>
/// CAT control through Hamlib's rigctld, over its plain-text TCP protocol: rigctld talks to the
/// radio (hundreds of models, serial or USB) and this talks to rigctld, so no driver DLL is needed.
/// Start it with e.g. <c>rigctld -m 3073 -r COM5</c> (the model number from <c>rigctl -l</c>).
/// </summary>
public sealed class RigctldClient : IRigControl
{
    public const int DefaultPort = 4532;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly string _host;
    private readonly int _port;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TcpClient? _client;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public RigctldClient(string host, int port = DefaultPort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _host = host;
        _port = port;
    }

    public string Description => $"rigctld at {_host}:{_port}";

    /// <summary>Parses "host", "host:port" or ":port" (localhost). False for anything else.</summary>
    public static bool TryParseAddress(string? text, out string host, out int port)
    {
        host = "localhost";
        port = DefaultPort;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var colon = text.LastIndexOf(':');
        if (colon >= 0 && text.IndexOf(':') == colon)
        {
            if (!int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                return false;
            }

            text = text[..colon];
        }

        if (text.Length > 0)
        {
            if (text.Any(c => char.IsWhiteSpace(c) || c == '/'))
            {
                return false;
            }

            host = text;
        }

        return true;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ConnectCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        Close();
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            await client.ConnectAsync(_host, _port, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new CatException($"No answer from {Description}: is rigctld running? ({ex.Message})", ex);
        }

        var stream = client.GetStream();
        _client = client;
        _reader = new StreamReader(stream, Encoding.ASCII);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
    }

    public async Task<double> GetFrequencyAsync(CancellationToken ct = default)
    {
        var lines = await CommandAsync("f", 1, ct).ConfigureAwait(false);
        return double.TryParse(lines[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) && hz > 0
            ? hz
            : throw new CatException($"{Description} sent \"{lines[0]}\" for the frequency.");
    }

    public Task SetFrequencyAsync(double hz, CancellationToken ct = default) =>
        CommandAsync(string.Create(CultureInfo.InvariantCulture, $"F {Math.Round(hz):0}"), 0, ct);

    public async Task<string> GetModeAsync(CancellationToken ct = default)
    {
        // "m" answers the mode and the passband, a line each.
        var lines = await CommandAsync("m", 2, ct).ConfigureAwait(false);
        return lines[0];
    }

    /// <summary>
    /// Sends <paramref name="command"/> and reads <paramref name="answerLines"/> lines, or for a set
    /// command (0 lines) its "RPRT 0". An error ("RPRT -n") throws. Reconnects once if the link dropped.
    /// </summary>
    private async Task<string[]> CommandAsync(string command, int answerLines, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (_writer is null)
                    {
                        await ConnectCoreAsync(ct).ConfigureAwait(false);
                    }

                    return await ExchangeAsync(command, answerLines, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt == 0 && ex is IOException or SocketException or ObjectDisposedException)
                {
                    // rigctld restarted or dropped the link: one fresh connection, then give up.
                    Close();
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    Close();
                    throw new CatException($"Lost {Description}: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string[]> ExchangeAsync(string command, int answerLines, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        await _writer!.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
        var lines = new string[answerLines];
        for (var i = 0; i < Math.Max(1, answerLines); i++)
        {
            string? line;
            try
            {
                line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Close();
                throw new CatException($"{Description} did not answer \"{command}\" (is the radio on and connected?).");
            }

            if (line is null)
            {
                throw new IOException("rigctld closed the connection.");
            }

            line = line.Trim();
            if (line.StartsWith("RPRT ", StringComparison.Ordinal))
            {
                var code = line[5..];
                if (code == "0" && answerLines == 0)
                {
                    return lines;
                }

                throw new CatException($"{Description} refused \"{command}\": {ErrorName(code)}.");
            }

            if (answerLines == 0)
            {
                throw new CatException($"{Description} sent \"{line}\" to \"{command}\".");
            }

            lines[i] = line;
        }

        return lines;
    }

    /// <summary>Hamlib's error codes (rig_errcode_e), negated in RPRT.</summary>
    internal static string ErrorName(string code) => code switch
    {
        "-1" => "invalid parameter",
        "-2" => "invalid configuration",
        "-3" => "out of memory",
        "-4" => "not implemented for this radio",
        "-5" => "the radio did not answer in time",
        "-6" => "input/output error with the radio",
        "-7" => "internal Hamlib error",
        "-8" => "protocol error with the radio",
        "-9" => "the radio rejected the command",
        "-11" => "not available on this radio",
        "-12" => "the target VFO is not reachable",
        "-13" => "argument out of range",
        _ => $"error {code}",
    };

    private void Close()
    {
        _reader?.Dispose();
        _writer?.Dispose();
        _client?.Dispose();
        _reader = null;
        _writer = null;
        _client = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            Close();
        }
        finally
        {
            _lock.Release();
        }
    }
}
