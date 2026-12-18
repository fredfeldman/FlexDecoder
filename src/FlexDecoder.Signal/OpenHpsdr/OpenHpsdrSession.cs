using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.OpenHpsdr;

/// <summary>
/// One OpenHPSDR connection to a radio (Protocol 1 or 2, as its discovery reply says), carrying
/// up to four receivers at one sample rate. Each receiver is its own <see cref="OpenHpsdrSource"/> (its own stream on the Receiver
/// page); the connection starts when the first of them starts and stops when the last one stops.
/// A thread reads the I/Q packets. Protocol 1: paced by them, it sends the control packets the
/// radio expects (with silent transmit audio). Protocol 2: a timer resends the high-priority
/// packet every 100 ms, the receiver packet every 200 ms and the general packet every 800 ms, as
/// Thetis and piHPSDR do. MOX is never set.
/// </summary>
public sealed class OpenHpsdrSession
{
    private static readonly TimeSpan FirstDataTimeout = TimeSpan.FromSeconds(3);
    private const long SilenceTimeoutMs = 3000;
    private const long OverloadShownMs = 1000;

    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _controlLock = new();
    private readonly double[] _frequencies;
    private readonly OpenHpsdrSource?[] _attached;
    private readonly byte[] _hostPacket = new byte[OpenHpsdrProtocol.PacketLength];
    private OpenHpsdrGain _gain;
    private Socket? _socket;
    private Thread? _reader;
    private volatile bool _stopReading;
    private int _generation;
    private uint _txSequence;
    private int _controlIndex;
    private TaskCompletionSource? _firstData;
    private long _adcOverloads;
    private long _lastOverloadTicks = long.MinValue / 2;
    private Timer? _keepAlive;
    private int _keepAliveTick;
    private uint _generalSequence;
    private uint _receiverSequence;
    private uint _highPrioritySequence;

    public OpenHpsdrSession(OpenHpsdrRadioInfo radio, int sampleRate, IReadOnlyList<double> frequencies, OpenHpsdrGain? gain = null, ILoggerFactory? loggerFactory = null)
    {
        if (!radio.SampleRates.Contains(sampleRate))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), $"The {radio.BoardName} takes {string.Join(", ", radio.SampleRates.Select(r => r / 1000))} kHz, not {sampleRate / 1000.0:0.###}.");
        }

        if (frequencies.Count < 1 || frequencies.Count > radio.MaxReceivers)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencies), $"The {radio.BoardName} takes 1 to {radio.MaxReceivers} receivers here, not {frequencies.Count}.");
        }

        Radio = radio;
        SampleRate = sampleRate;
        _gain = gain ?? OpenHpsdrGain.Default;
        _logger = (ILogger?)loggerFactory?.CreateLogger<OpenHpsdrSession>() ?? NullLogger.Instance;
        _frequencies = [.. frequencies];
        foreach (var hz in _frequencies)
        {
            if (!IsTunable(hz))
            {
                throw new ArgumentOutOfRangeException(nameof(frequencies), RangeMessage(hz));
            }
        }

        _attached = new OpenHpsdrSource?[_frequencies.Length];
        Sources = [.. _frequencies.Select((hz, i) => new OpenHpsdrSource(this, i, hz))];
    }

    public OpenHpsdrRadioInfo Radio { get; }

    public int SampleRate { get; }

    public int ReceiverCount => _frequencies.Length;

    /// <summary>One source per receiver, in order.</summary>
    public IReadOnlyList<OpenHpsdrSource> Sources { get; }

    public OpenHpsdrGain Gain => _gain;

    /// <summary>Packets in which the radio flagged an ADC overload.</summary>
    public long AdcOverloads => Interlocked.Read(ref _adcOverloads);

    /// <summary>Whether the ADC overloaded in the last second.</summary>
    public bool Overloaded => Environment.TickCount64 - Interlocked.Read(ref _lastOverloadTicks) < OverloadShownMs;

    public bool IsRunning => _socket is not null;

    private bool IsProtocol2 => Radio.Protocol == 2;

    private System.Net.IPEndPoint RadioPort(int offset) => new(Radio.Address.Address, Radio.Address.Port + offset);

    public bool IsTunable(double hz) => hz >= 10e3 && hz <= Radio.MaxFrequencyHz;

    public string RangeMessage(double hz) => $"{hz / 1e3:0.###} kHz is outside the {Radio.BoardName}'s range (10 kHz – {Radio.MaxFrequencyHz / 1e6:0.###} MHz).";

    internal async Task AttachAsync(OpenHpsdrSource source, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_socket is null)
            {
                await StartCoreAsync(ct).ConfigureAwait(false);
            }

            Volatile.Write(ref _attached[source.Index], source);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task DetachAsync(OpenHpsdrSource source)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_attached[source.Index] == source)
            {
                Volatile.Write(ref _attached[source.Index], null);
            }

            if (_socket is not null && _attached.All(a => a is null))
            {
                StopCore();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal void SetFrequency(int receiver, double hz)
    {
        lock (_controlLock)
        {
            _frequencies[receiver] = hz;
        }
    }

    /// <summary>Changes the front-end gain for every receiver; sent with the next control packets.</summary>
    public void SetGain(OpenHpsdrGain gain)
    {
        lock (_controlLock)
        {
            _gain = gain;
        }

        _logger.LogInformation("{Radio} gain: {Gain}", Radio.BoardName, gain);
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            ReceiveBufferSize = 4 << 20,
            ReceiveTimeout = 500,
        };
        try
        {
            socket.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
            OpenHpsdrSockets.IgnoreConnectionResets(socket);
            _socket = socket;
            _stopReading = false;
            _txSequence = 0;
            _controlIndex = 0;
            _firstData = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            if (IsProtocol2)
            {
                // General, receivers, then high priority with the run bit, as Thetis and piHPSDR start.
                _generalSequence = _receiverSequence = _highPrioritySequence = 0;
                _keepAliveTick = 0;
                socket.SendTo(OpenHpsdrProtocol2.General(_generalSequence++), RadioPort(OpenHpsdrProtocol2.GeneralOffset));
                SendReceiverSpecific(socket);
                SendHighPriority(socket, run: true);
                _keepAlive = new Timer(_ => KeepAlive(socket), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
            }
            else
            {
                // Every register once before starting, so the radio comes up at the right rate and frequencies.
                for (var k = 0; k < (ControlCount + 1) / 2; k++)
                {
                    SendHostPacket(socket);
                }

                socket.SendTo(OpenHpsdrProtocol.StartStop(true), Radio.Address);
            }
        }
        catch (SocketException ex)
        {
            CloseSocket(socket);
            throw new OpenHpsdrException($"Could not reach the {Radio.BoardName} at {Radio.Address.Address}: {ex.Message}", ex);
        }

        var generation = ++_generation;
        _reader = new Thread(() => ReadLoop(socket, generation)) { IsBackground = true, Name = $"OpenHPSDR {Radio.Address.Address}" };
        _reader.Start();

        var first = _firstData.Task;
        if (await Task.WhenAny(first, Task.Delay(FirstDataTimeout, ct)).ConfigureAwait(false) != first)
        {
            StopCore();
            ct.ThrowIfCancellationRequested();
            throw new OpenHpsdrException(
                $"The {Radio.BoardName} at {Radio.Address.Address} sent no samples. Is another program using it, or is a firewall blocking UDP from it?");
        }

        _logger.LogInformation("{Radio} streaming: {Receivers} receiver(s) at {Rate} S/s", Radio.Description, ReceiverCount, SampleRate);
    }

    private void StopCore()
    {
        if (_socket is not { } socket)
        {
            return;
        }

        _stopReading = true;
        _generation++;
        if (_keepAlive is { } keepAlive)
        {
            // Wait for a tick in progress, so the run bit is not set again after it is cleared.
            using var done = new ManualResetEvent(false);
            keepAlive.Dispose(done);
            done.WaitOne(TimeSpan.FromSeconds(1));
            _keepAlive = null;
        }

        try
        {
            if (IsProtocol2)
            {
                SendHighPriority(socket, run: false);
            }
            else
            {
                socket.SendTo(OpenHpsdrProtocol.StartStop(false), Radio.Address);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "OpenHPSDR stop");
        }

        if (_reader is { } reader && reader != Thread.CurrentThread)
        {
            reader.Join(TimeSpan.FromSeconds(2));
        }

        _reader = null;
        CloseSocket(socket);
        _socket = null;
        _logger.LogInformation("{Radio} stopped", Radio.Description);
    }

    private static void CloseSocket(Socket socket)
    {
        try
        {
            socket.Dispose();
        }
        catch (SocketException)
        {
        }
    }

    /// <summary>Config, transmit frequency, each receiver's frequency, gain.</summary>
    private int ControlCount => 3 + _frequencies.Length;

    private byte[] Control(int index)
    {
        // Called under _controlLock.
        var n = _frequencies.Length;
        return index switch
        {
            0 => OpenHpsdrProtocol.ConfigControl(SampleRate, n),
            1 => OpenHpsdrProtocol.FrequencyControl(OpenHpsdrProtocol.AddressTxFrequency, _frequencies[0]),
            _ when index - 2 < n => OpenHpsdrProtocol.FrequencyControl((byte)(OpenHpsdrProtocol.AddressRx1Frequency + (2 * (index - 2))), _frequencies[index - 2]),
            _ => OpenHpsdrProtocol.GainControl(Radio.IsHermesLite, _gain),
        };
    }

    /// <summary>Sends the next two control registers in turn, with silent transmit audio.</summary>
    private void SendHostPacket(Socket socket)
    {
        lock (_controlLock)
        {
            var count = ControlCount;
            var first = Control(_controlIndex);
            var second = Control((_controlIndex + 1) % count);
            _controlIndex = (_controlIndex + 2) % count;
            OpenHpsdrProtocol.WriteHostPacket(_hostPacket, _txSequence++, first, second);
            socket.SendTo(_hostPacket, Radio.Address);
        }
    }

    private void SendReceiverSpecific(Socket socket)
    {
        var adcs = Radio.BoardId is 4 or 5 or 10 ? 2 : 1;
        socket.SendTo(OpenHpsdrProtocol2.ReceiverSpecific(_receiverSequence++, adcs, Radio.FirstDdc, _frequencies.Length, SampleRate),
            RadioPort(OpenHpsdrProtocol2.ReceiverSpecificOffset));
    }

    private void SendHighPriority(Socket socket, bool run)
    {
        byte[] packet;
        lock (_controlLock)
        {
            packet = OpenHpsdrProtocol2.HighPriority(_highPrioritySequence++, run, Radio.FirstDdc, _frequencies, _gain.AttenuationDb);
        }

        socket.SendTo(packet, RadioPort(OpenHpsdrProtocol2.HighPriorityOffset));
    }

    /// <summary>Protocol 2, every 100 ms: high priority each tick, receivers every other, general every eighth.</summary>
    private void KeepAlive(Socket socket)
    {
        if (_stopReading)
        {
            return;
        }

        try
        {
            var tick = ++_keepAliveTick;
            if (tick % 8 == 0)
            {
                socket.SendTo(OpenHpsdrProtocol2.General(_generalSequence++), RadioPort(OpenHpsdrProtocol2.GeneralOffset));
            }

            if (tick % 2 == 0)
            {
                SendReceiverSpecific(socket);
            }

            SendHighPriority(socket, run: true);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "OpenHPSDR keep-alive");
        }
    }

    private void ReadLoop(Socket socket, int generation)
    {
        if (IsProtocol2)
        {
            ReadLoop2(socket, generation);
            return;
        }

        var n = _frequencies.Length;
        var packet = new byte[2048];
        var iq = Enumerable.Range(0, n).Select(_ => new float[4 * OpenHpsdrProtocol.SamplesPerFrame(n)]).ToArray();
        var lastData = Environment.TickCount64;
        long? lastSequence = null;
        double txCredit = 0;
        try
        {
            while (!_stopReading)
            {
                int length;
                try
                {
                    length = socket.Receive(packet);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
                {
                    if (Environment.TickCount64 - lastData > SilenceTimeoutMs && _firstData is { Task.IsCompleted: true })
                    {
                        Fail(generation, $"The {Radio.BoardName} stopped sending samples (switched off, unplugged, or taken by another program?).");
                        return;
                    }

                    continue;
                }

                if (!OpenHpsdrProtocol.IsIqPacket(packet.AsSpan(0, length), out var sequence))
                {
                    continue;
                }

                lastData = Environment.TickCount64;
                _firstData?.TrySetResult();
                if (lastSequence is { } last)
                {
                    var lost = unchecked(sequence - (uint)last - 1);
                    if (lost is > 0 and < 100_000)
                    {
                        foreach (var source in _attached)
                        {
                            source?.CountLost((int)lost);
                        }
                    }
                }

                lastSequence = sequence;
                var pairs = OpenHpsdrProtocol.UnpackIq(packet, n, iq, out var overload);
                if (overload)
                {
                    Interlocked.Increment(ref _adcOverloads);
                    Interlocked.Exchange(ref _lastOverloadTicks, Environment.TickCount64);
                }

                for (var r = 0; r < n; r++)
                {
                    Volatile.Read(ref _attached[r])?.OnSamples(iq[r].AsSpan(0, 2 * pairs));
                }

                // The radio's transmit side runs at 48 kHz: send as many packets as it consumes.
                txCredit += pairs * 48_000.0 / SampleRate;
                while (txCredit >= OpenHpsdrProtocol.TxSamplesPerPacket)
                {
                    SendHostPacket(socket);
                    txCredit -= OpenHpsdrProtocol.TxSamplesPerPacket;
                }
            }
        }
        catch (Exception ex) when (!_stopReading)
        {
            // Anything thrown on this thread would end the app: fault the receivers instead.
            Fail(generation, $"The connection to the {Radio.BoardName} failed: {ex.Message}");
        }
        catch (Exception)
        {
            // Stopping closed the socket under the read.
        }
    }

    /// <summary>Protocol 2: each receiver's I/Q comes from its DDC's own port, the overload flag from the status port.</summary>
    private void ReadLoop2(Socket socket, int generation)
    {
        var n = _frequencies.Length;
        var packet = new byte[2048];
        var iq = new float[2 * 512];
        var lastData = Environment.TickCount64;
        var lastSequence = new long?[n];
        var firstPort = Radio.Address.Port + OpenHpsdrProtocol2.FirstDdcFromOffset + Radio.FirstDdc;
        var statusPort = Radio.Address.Port + OpenHpsdrProtocol2.StatusFromOffset;
        System.Net.EndPoint from = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
        try
        {
            while (!_stopReading)
            {
                int length;
                try
                {
                    length = socket.ReceiveFrom(packet, ref from);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
                {
                    if (Environment.TickCount64 - lastData > SilenceTimeoutMs && _firstData is { Task.IsCompleted: true })
                    {
                        Fail(generation, $"The {Radio.BoardName} stopped sending samples (switched off, unplugged, or taken by another program?).");
                        return;
                    }

                    continue;
                }

                if (from is not System.Net.IPEndPoint sender || !sender.Address.Equals(Radio.Address.Address))
                {
                    continue;
                }

                if (sender.Port == statusPort)
                {
                    if (OpenHpsdrProtocol2.StatusOverload(packet.AsSpan(0, length)))
                    {
                        Interlocked.Increment(ref _adcOverloads);
                        Interlocked.Exchange(ref _lastOverloadTicks, Environment.TickCount64);
                    }

                    continue;
                }

                var r = sender.Port - firstPort;
                if (r < 0 || r >= n)
                {
                    continue;
                }

                var pairs = OpenHpsdrProtocol2.UnpackIq(packet.AsSpan(0, length), iq, out var sequence);
                if (pairs == 0)
                {
                    continue;
                }

                lastData = Environment.TickCount64;
                _firstData?.TrySetResult();
                if (lastSequence[r] is { } last)
                {
                    var lost = unchecked(sequence - (uint)last - 1);
                    if (lost is > 0 and < 100_000)
                    {
                        Volatile.Read(ref _attached[r])?.CountLost((int)lost);
                    }
                }

                lastSequence[r] = sequence;
                Volatile.Read(ref _attached[r])?.OnSamples(iq.AsSpan(0, 2 * pairs));
            }
        }
        catch (Exception ex) when (!_stopReading)
        {
            Fail(generation, $"The connection to the {Radio.BoardName} failed: {ex.Message}");
        }
        catch (Exception)
        {
            // Stopping closed the socket under the read.
        }
    }

    /// <summary>From the read thread: stopping joins that thread, so it happens on another.</summary>
    private void Fail(int generation, string why) => _ = Task.Run(() => FaultAsync(generation, why));

    private async Task FaultAsync(int generation, string why)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != _generation || _socket is null)
            {
                return;
            }

            _logger.LogWarning("{Radio}: {Why}", Radio.Description, why);
            var sources = _attached.OfType<OpenHpsdrSource>().ToList();
            Array.Clear(_attached);
            StopCore();
            foreach (var source in sources)
            {
                source.OnSessionFailed(why);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
