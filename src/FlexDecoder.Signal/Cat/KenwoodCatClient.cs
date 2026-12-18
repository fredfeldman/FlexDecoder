using System.Globalization;
using System.IO.Ports;
using System.Text;

namespace FlexDecoder.Signal.Cat;

/// <summary>A byte link to a radio's CAT port: a serial port in the app, a stand-in radio in tests.</summary>
public interface ICatPort : IDisposable
{
    string Name { get; }

    void Open();

    void Write(string text);

    /// <summary>Reads up to and including <paramref name="terminator"/>; throws <see cref="TimeoutException"/> after <paramref name="timeout"/>.</summary>
    string ReadUntil(char terminator, TimeSpan timeout);

    /// <summary>Throws away anything the radio sent unasked.</summary>
    void DiscardInput();
}

/// <summary>A binary byte link to a radio's CAT port (Icom CI-V): a serial port in the app, a stand-in radio in tests.</summary>
public interface ICatBytePort : IDisposable
{
    string Name { get; }

    void Open();

    void Write(ReadOnlySpan<byte> bytes);

    /// <summary>Reads one byte; throws <see cref="TimeoutException"/> after <paramref name="timeout"/>.</summary>
    byte ReadByte(TimeSpan timeout);

    /// <summary>Throws away anything the radio sent unasked.</summary>
    void DiscardInput();
}

/// <summary>A serial (or USB virtual COM) port, 8N1, no handshake, with RTS and DTR held low.</summary>
public sealed class SerialCatPort(string portName, int baudRate) : ICatPort, ICatBytePort
{
    private SerialPort? _port;

    public string Name => $"{portName} at {baudRate} Bd";

    /// <summary>The serial ports Windows has now.</summary>
    public static IReadOnlyList<string> PortNames()
    {
        try
        {
            return [.. SerialPort.GetPortNames().Distinct().OrderBy(n => n.Length).ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    public void Open()
    {
        // RTS and DTR low: many radios and interfaces key the transmitter (or a CW key) on them.
        var port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            RtsEnable = false,
            DtrEnable = false,
            Encoding = Encoding.ASCII,
            WriteTimeout = 1000,
        };
        try
        {
            port.Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            port.Dispose();
            throw new CatException(ex is UnauthorizedAccessException
                ? $"{portName} is in use by another program."
                : $"{portName} could not be opened: {ex.Message}", ex);
        }

        _port = port;
    }

    public void Write(string text) => Port.Write(text);

    public string ReadUntil(char terminator, TimeSpan timeout)
    {
        var port = Port;
        var text = new StringBuilder();
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            var left = deadline - Environment.TickCount64;
            if (left <= 0)
            {
                throw new TimeoutException();
            }

            port.ReadTimeout = (int)Math.Max(1, left);
            var c = (char)port.ReadChar();
            text.Append(c);
            if (c == terminator)
            {
                return text.ToString();
            }
        }
    }

    public void Write(ReadOnlySpan<byte> bytes) => Port.Write(bytes.ToArray(), 0, bytes.Length);

    public byte ReadByte(TimeSpan timeout)
    {
        var port = Port;
        port.ReadTimeout = (int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
        var b = port.ReadByte();
        return b >= 0 ? (byte)b : throw new IOException("The port closed.");
    }

    public void DiscardInput()
    {
        if (_port is { IsOpen: true } port)
        {
            port.DiscardInBuffer();
        }
    }

    private SerialPort Port => _port ?? throw new InvalidOperationException("The port is not open.");

    public void Dispose()
    {
        _port?.Dispose();
        _port = null;
    }
}

/// <summary>
/// CAT control straight over the Kenwood command set ("FA;" → "FA00014070000;"), without rigctld:
/// Kenwood TS-480/590/890/990/2000, Elecraft K2/K3/K4/KX2/KX3, FlexRadio's CAT ports, QRP Labs
/// QDX/QMX/QCX and other radios that copy it.
/// </summary>
public sealed class KenwoodCatClient : IRigControl
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(1);

    /// <summary>A set and its read-back may differ by a tuning step.</summary>
    private const double SetTolerance = 50;

    private readonly Func<ICatPort> _openPort;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ICatPort? _port;
    private string _name;

    /// <summary>Opens <paramref name="portName"/> at <paramref name="baudRate"/>.</summary>
    public KenwoodCatClient(string portName, int baudRate)
        : this(() => new SerialCatPort(portName, baudRate), $"{portName} at {baudRate} Bd")
    {
    }

    /// <summary>Talks through whatever <paramref name="openPort"/> makes (a stand-in radio in tests).</summary>
    public KenwoodCatClient(Func<ICatPort> openPort, string name)
    {
        _openPort = openPort;
        _name = name;
    }

    public string Description => $"Kenwood CAT on {_name}";

    /// <summary>The radio's model as its ID answer names it, once connected (null when it has none).</summary>
    public string? Model { get; private set; }

    /// <summary>Models by their "ID" answer; others show the number.</summary>
    internal static string ModelName(string id) => id switch
    {
        "017" => "Elecraft K2/K3/K4/KX",
        "019" => "TS-2000",
        "020" => "TS-480 (or a radio copying it)",
        "021" => "TS-590S",
        "022" => "TS-990S",
        "023" => "TS-590SG",
        "024" => "TS-890S",
        "904" => "FlexRadio",
        _ => $"ID {id}",
    };

    /// <summary>Hamlib's names for Kenwood's MD values.</summary>
    internal static string ModeName(string md) => md switch
    {
        "1" => "LSB",
        "2" => "USB",
        "3" => "CW",
        "4" => "FM",
        "5" => "AM",
        "6" => "FSK",
        "7" => "CW-R",
        "9" => "FSK-R",
        _ => $"mode {md}",
    };

    public Task ConnectAsync(CancellationToken ct = default) => RunAsync(() =>
    {
        ConnectCore();
        return 0;
    }, ct, connectFirst: false);

    private void ConnectCore()
    {
        _port?.Dispose();
        _port = null;
        var port = _openPort();
        try
        {
            port.Open();
            _port = port;

            // Unasked reports (auto information) would mix with the answers.
            port.Write("AI0;");
            Thread.Sleep(50);
            port.DiscardInput();
            string? id = null;
            try
            {
                id = Query("ID");
            }
            catch (CatException)
            {
                // Some copies have no ID; the frequency answer below proves the link.
            }

            Model = id is { Length: > 0 } ? ModelName(id) : null;
            _ = ParseFrequency(Query("FA"));
            if (Model is not null)
            {
                _name = $"{port.Name}, {Model}";
            }
        }
        catch
        {
            port.Dispose();
            _port = null;
            throw;
        }
    }

    public Task<double> GetFrequencyAsync(CancellationToken ct = default) => RunAsync(() => ParseFrequency(Query("FA")), ct);

    public Task SetFrequencyAsync(double hz, CancellationToken ct = default) => RunAsync(() =>
    {
        if (hz is < 1 or > 99_999_999_999)
        {
            throw new CatException($"{hz / 1e3:0.###} kHz cannot be sent to the radio.");
        }

        // Set commands have no answer: read the frequency back to see it took.
        Port.Write(string.Create(CultureInfo.InvariantCulture, $"FA{Math.Round(hz):00000000000};"));
        var now = ParseFrequency(Query("FA"));
        return Math.Abs(now - hz) <= SetTolerance
            ? 0
            : throw new CatException($"The radio stayed at {now / 1e3:0.###} kHz (out of its range, or VFO A is not in use?).");
    }, ct);

    public Task<string> GetModeAsync(CancellationToken ct = default) => RunAsync(() => ModeName(Query("MD")), ct);

    private ICatPort Port => _port ?? throw new CatException($"{Description} is not connected.");

    /// <summary>Sends "<paramref name="command"/>;" and returns what follows the command in its answer, skipping unasked reports.</summary>
    private string Query(string command)
    {
        for (var attempt = 0; ; attempt++)
        {
            Port.Write(command + ";");
            var deadline = Environment.TickCount64 + (long)AnswerTimeout.TotalMilliseconds;
            while (true)
            {
                var left = TimeSpan.FromMilliseconds(Math.Max(1, deadline - Environment.TickCount64));
                string answer;
                try
                {
                    answer = Port.ReadUntil(';', left).Trim();
                }
                catch (TimeoutException)
                {
                    throw new CatException($"The radio did not answer \"{command};\" on {_name} (on, connected, and at this speed?).");
                }

                if (answer == "?;" && attempt == 0)
                {
                    // Busy, or not understood: one more try after a pause.
                    Thread.Sleep(100);
                    break;
                }

                if (answer is "?;" or "E;" or "O;")
                {
                    throw new CatException($"The radio refused \"{command};\" ({(answer == "?;" ? "not understood, or busy" : "communication error")}).");
                }

                if (answer.StartsWith(command, StringComparison.Ordinal))
                {
                    return answer[command.Length..^1];
                }

                // An unasked report (a turn of the dial with auto information on): skip it.
            }
        }
    }

    private double ParseFrequency(string digits) =>
        digits.Length > 0 && digits.All(char.IsAsciiDigit) && double.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var hz) && hz > 0
            ? hz
            : throw new CatException($"The radio sent \"FA{digits};\" for the frequency.");

    /// <summary>Runs on the thread pool, one exchange at a time; a lost port is reopened once.</summary>
    private async Task<T> RunAsync<T>(Func<T> exchange, CancellationToken ct, bool connectFirst = true)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (_port is null && connectFirst)
                        {
                            ConnectCore();
                        }

                        return exchange();
                    }
                    catch (Exception ex) when (attempt == 0 && ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        // Unplugged and back (a USB serial port): reopen once.
                        _port?.Dispose();
                        _port = null;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        _port?.Dispose();
                        _port = null;
                        throw new CatException($"Lost {Description}: {ex.Message}", ex);
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            _port?.Dispose();
            _port = null;
        }
        finally
        {
            _lock.Release();
        }
    }
}
