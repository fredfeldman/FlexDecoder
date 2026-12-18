using System.Globalization;

namespace FlexDecoder.Signal.Cat;

/// <summary>
/// CAT control straight over Icom's CI-V protocol (binary frames "FE FE to from command … FD"),
/// without rigctld: the IC-9700 (address A2h) and other Icom radios with a USB or CI-V port.
/// Receive-only: it sends only the reads and the frequency set listed in <see cref="AllowedCommands"/>,
/// so nothing it sends can key the transmitter or start a tuner.
/// </summary>
public sealed class IcomCivClient : IRigControl
{
    /// <summary>The IC-9700's factory CI-V address.</summary>
    public const byte Ic9700Address = 0xA2;

    /// <summary>The controller (PC) address Icom radios expect by default.</summary>
    public const byte ControllerAddress = 0xE0;

    private const byte Preamble = 0xFE;
    private const byte EndOfMessage = 0xFD;
    private const byte Jammer = 0xFC;
    private const byte Ok = 0xFB;
    private const byte Ng = 0xFA;
    private const int MaxFrame = 64;

    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Every command this client may send: reads, the operating frequency set, and nothing else.
    /// The transmit (1C 00), tuner (1C 01), CW keyer (17), voice TX (28) and every other set are left out.
    /// </summary>
    internal static IReadOnlySet<(byte Command, int SubCommand)> AllowedCommands { get; } = new HashSet<(byte, int)>
    {
        (0x03, -1), // read the operating frequency
        (0x04, -1), // read the operating mode
        (0x05, -1), // set the operating frequency
        (0x19, 0x00), // read the transceiver ID
        (0x1A, 0x06), // read the data mode (sent without data, it only reads)
    };

    private readonly Func<ICatBytePort> _openPort;
    private readonly byte _radio;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ICatBytePort? _port;
    private string _name;

    /// <summary>Opens <paramref name="portName"/> at <paramref name="baudRate"/>, talking to the radio at <paramref name="address"/>.</summary>
    public IcomCivClient(string portName, int baudRate, byte address = Ic9700Address)
        : this(() => new SerialCatPort(portName, baudRate), $"{portName} at {baudRate} Bd", address)
    {
    }

    /// <summary>Talks through whatever <paramref name="openPort"/> makes (a stand-in radio in tests).</summary>
    public IcomCivClient(Func<ICatBytePort> openPort, string name, byte address = Ic9700Address)
    {
        _openPort = openPort;
        _name = name;
        _radio = address;
    }

    public string Description => $"Icom CI-V on {_name}";

    /// <summary>The radio's model as its ID answer names it, once connected (null when it has none).</summary>
    public string? Model { get; private set; }

    /// <summary>Models by their factory CI-V address (the ID read answers it); others show the address.</summary>
    internal static string ModelName(byte id) => id switch
    {
        0x88 => "IC-7100",
        0x94 => "IC-7300",
        0x98 => "IC-7610",
        0xA2 => "IC-9700",
        0xA4 => "IC-705",
        0xAC => "IC-905",
        _ => $"ID {id:X2}h",
    };

    /// <summary>Hamlib's names for CI-V mode codes; <paramref name="data"/> is the data-mode setting (PKTUSB …).</summary>
    internal static string ModeName(byte mode, bool data = false) => (mode, data) switch
    {
        (0x00, false) => "LSB",
        (0x00, true) => "PKTLSB",
        (0x01, false) => "USB",
        (0x01, true) => "PKTUSB",
        (0x02, false) => "AM",
        (0x02, true) => "PKTAM",
        (0x03, _) => "CW",
        (0x04, _) => "RTTY",
        (0x05, false) => "FM",
        (0x05, true) => "PKTFM",
        (0x07, _) => "CW-R",
        (0x08, _) => "RTTY-R",
        (0x17, _) => "DV",
        (0x22, _) => "DD",
        _ => $"mode {mode:X2}h",
    };

    /// <summary>Icom's frequency data: BCD, two digits a byte, least significant byte first (5 bytes to 9.99 GHz).</summary>
    internal static byte[] EncodeFrequency(double hz, int bytes = 5)
    {
        var value = (ulong)Math.Round(hz);
        var data = new byte[bytes];
        for (var i = 0; i < bytes; i++)
        {
            var low = value % 10;
            value /= 10;
            var high = value % 10;
            value /= 10;
            data[i] = (byte)((high << 4) | low);
        }

        return value == 0 ? data : throw new ArgumentOutOfRangeException(nameof(hz));
    }

    /// <summary>The frequency in Icom's BCD, or null when a nibble is not a digit.</summary>
    internal static double? DecodeFrequency(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 4 or > 6)
        {
            return null;
        }

        double hz = 0;
        for (var i = data.Length - 1; i >= 0; i--)
        {
            int high = data[i] >> 4, low = data[i] & 0x0F;
            if (high > 9 || low > 9)
            {
                return null;
            }

            hz = (hz * 100) + (high * 10) + low;
        }

        return hz;
    }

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
            port.DiscardInput();
            byte? id = null;
            try
            {
                var answer = Exchange(0x19, 0x00, []);
                id = answer.Length > 0 ? answer[0] : null;
            }
            catch (CatException)
            {
                // Some radios have no ID read; the frequency answer below proves the link.
            }

            Model = id is { } i ? ModelName(i) : null;
            _ = ReadFrequency();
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

    public Task<double> GetFrequencyAsync(CancellationToken ct = default) => RunAsync(ReadFrequency, ct);

    public Task SetFrequencyAsync(double hz, CancellationToken ct = default) => RunAsync(() =>
    {
        if (hz is < 1 or > 9_999_999_999)
        {
            throw new CatException($"{hz / 1e3:0.###} kHz cannot be sent to the radio.");
        }

        try
        {
            Exchange(0x05, -1, EncodeFrequency(hz));
        }
        catch (CatRefusedException)
        {
            throw new CatException(string.Create(CultureInfo.InvariantCulture,
                $"The radio refused {hz / 1e6:0.000###} MHz (out of its bands, or the band the other receiver is on?)."));
        }

        return 0;
    }, ct);

    public Task<string> GetModeAsync(CancellationToken ct = default) => RunAsync(() =>
    {
        var answer = Exchange(0x04, -1, []);
        if (answer.Length == 0)
        {
            throw new CatException("The radio sent no mode.");
        }

        var data = false;
        try
        {
            var dataMode = Exchange(0x1A, 0x06, []);
            data = dataMode.Length > 0 && dataMode[0] != 0;
        }
        catch (CatException)
        {
            // No data-mode read on this radio: the plain mode is enough.
        }

        return ModeName(answer[0], data);
    }, ct);

    private double ReadFrequency()
    {
        var answer = Exchange(0x03, -1, []);
        return DecodeFrequency(answer) is { } hz and > 0
            ? hz
            : throw new CatException($"The radio sent \"{Convert.ToHexString(answer)}\" for the frequency.");
    }

    private ICatBytePort Port => _port ?? throw new CatException($"{Description} is not connected.");

    /// <summary>The bytes of a command frame to the radio. Throws for any command not in <see cref="AllowedCommands"/>.</summary>
    internal static byte[] Frame(byte radio, byte command, int subCommand, ReadOnlySpan<byte> data)
    {
        if (!AllowedCommands.Contains((command, subCommand)))
        {
            throw new NotSupportedException($"CI-V command {command:X2}{(subCommand >= 0 ? $" {subCommand:X2}" : "")}h is not one this receive-only client sends.");
        }

        if (command == 0x1A && data.Length > 0)
        {
            throw new NotSupportedException("CI-V 1A with data is a set; this client only reads it.");
        }

        var frame = new List<byte>(8 + data.Length) { Preamble, Preamble, radio, ControllerAddress, command };
        if (subCommand >= 0)
        {
            frame.Add((byte)subCommand);
        }

        frame.AddRange(data);
        frame.Add(EndOfMessage);
        return [.. frame];
    }

    /// <summary>
    /// Sends a command and returns the data of its answer (after the command and sub-command bytes),
    /// or nothing for an OK. Skips the echo of our own frame, transceive reports and frames for others.
    /// One more try after a silence (a collision on the CI-V bus loses frames).
    /// </summary>
    private byte[] Exchange(byte command, int subCommand, byte[] data)
    {
        var frame = Frame(_radio, command, subCommand, data);
        var name = Convert.ToHexString(frame, 4, frame.Length - 5);
        for (var attempt = 0; ; attempt++)
        {
            Port.DiscardInput();
            Port.Write(frame);
            var deadline = Environment.TickCount64 + (long)AnswerTimeout.TotalMilliseconds;
            while (true)
            {
                byte[]? answer;
                try
                {
                    answer = ReadFrame(deadline);
                }
                catch (TimeoutException) when (attempt == 0)
                {
                    break;
                }
                catch (TimeoutException)
                {
                    throw new CatException(string.Create(CultureInfo.InvariantCulture,
                        $"The radio did not answer CI-V {name}h on {_name} (on, connected, CI-V address {_radio:X2}h, and at this speed?)."));
                }

                // to, from, command …: only answers from our radio to us.
                if (answer is null || answer.Length < 3 || answer[0] != ControllerAddress || answer[1] != _radio)
                {
                    continue;
                }

                var body = answer.AsSpan(2);
                if (body.Length == 1 && body[0] == Ok)
                {
                    return [];
                }

                if (body.Length == 1 && body[0] == Ng)
                {
                    throw new CatRefusedException($"The radio refused CI-V {name}h (not available on it, or out of range).");
                }

                var header = subCommand >= 0 ? 2 : 1;
                if (body.Length >= header && body[0] == command && (subCommand < 0 || body[1] == subCommand))
                {
                    return body[header..].ToArray();
                }

                // A report for something else: skip it.
            }
        }
    }

    /// <summary>The bytes between "FE FE" and "FD" of the next frame, or null for a frame a collision spoilt.</summary>
    private byte[]? ReadFrame(long deadline)
    {
        var port = Port;
        byte Next()
        {
            var left = deadline - Environment.TickCount64;
            return left > 0 ? port.ReadByte(TimeSpan.FromMilliseconds(left)) : throw new TimeoutException();
        }

        while (Next() != Preamble)
        {
        }

        var b = Next();
        while (b == Preamble)
        {
            b = Next();
        }

        var body = new List<byte>();
        while (b != EndOfMessage)
        {
            if (b == Jammer || body.Count >= MaxFrame)
            {
                return null;
            }

            body.Add(b);
            b = Next();
        }

        return [.. body];
    }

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

    /// <summary>The radio answered NG (FA).</summary>
    private sealed class CatRefusedException(string message) : CatException(message);
}
