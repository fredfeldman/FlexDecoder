using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using FlexDecoder.Signal.Vita;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Signal.Flex;

/// <summary>
/// Receive audio from a FlexRadio slice over DAX (one channel, 24 kHz), for when a single
/// channel is enough or every DAX IQ channel is taken. The user gives a slice a DAX channel in
/// SmartSDR; this source asks the radio for that channel's audio stream. Audio is real samples
/// and its <see cref="ISignalSource.CenterFrequencyHz"/> is the slice's dial frequency, so with the
/// slice in USB (or DIGU), audio frequency f is RF dial + f.
/// </summary>
/// <remarks>
/// Packet formats as FlexLib handles them: class 0x03E3 carries float32 stereo (left, right) at
/// 24 kHz; 0x0123 carries int16 mono ("reduced bandwidth"). Only the left channel is used.
/// Not yet checked against a radio; it logs what it sees, as the DAX IQ source does.
/// </remarks>
public sealed class FlexDaxAudioSource : SignalSourceBase, ITunableSource
{
    /// <summary>DAX audio rate, samples per second.</summary>
    public const int DaxAudioRate = 24_000;

    private const ushort FloatStereoClass = 0x03E3;
    private const ushort Int16MonoClass = 0x0123;

    private readonly string _host;
    private readonly int _apiPort;
    private readonly int _daxChannel;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<FlexDaxAudioSource> _logger;
    private readonly IqPayloadDecoder _floatDecoder = new();
    private readonly Lock _slicesLock = new();
    private readonly Dictionary<uint, (int Dax, double RfMhz, string? Mode)> _slices = [];
    private FlexApiClient? _api;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private uint? _streamId;
    private uint? _sliceIndex;
    private int? _lastPacketCount;
    private bool _firstPacketLogged;

    public FlexDaxAudioSource(string host, int apiPort, int daxChannel, ILoggerFactory loggerFactory)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(daxChannel, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(daxChannel, 8);
        _host = host;
        _apiPort = apiPort;
        _daxChannel = daxChannel;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<FlexDaxAudioSource>();
    }

    public override string Name => $"FlexRadio {_host} DAX audio {_daxChannel}";

    public override SampleKind Kind => SampleKind.Real;

    public uint? StreamId => _streamId;

    /// <summary>The slice whose audio this is, once known.</summary>
    public uint? SliceIndex => _sliceIndex;

    /// <summary>The slice's demodulation mode (e.g. USB, DIGU), once known.</summary>
    public string? SliceMode
    {
        get
        {
            lock (_slicesLock)
            {
                return _sliceIndex is { } s && _slices.TryGetValue(s, out var slice) ? slice.Mode : null;
            }
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (State is SignalSourceState.Running or SignalSourceState.Starting)
        {
            return;
        }

        SetState(SignalSourceState.Starting, $"Connecting to {_host}…");
        _streamId = null;
        _sliceIndex = null;
        _lastPacketCount = null;
        _firstPacketLogged = false;
        lock (_slicesLock)
        {
            _slices.Clear();
        }

        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            _udp.Client.ReceiveBufferSize = 1024 * 1024;
            var udpPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

            _api = new FlexApiClient(_loggerFactory.CreateLogger<FlexApiClient>());
            _api.StatusReceived += (_, s) => OnStatus(s.Text);
            _api.Disconnected += (_, reason) =>
            {
                if (reason is not null && State == SignalSourceState.Running)
                {
                    SetState(SignalSourceState.Faulted, reason);
                }
            };
            await _api.ConnectAsync(_host, _apiPort, cancellationToken).ConfigureAwait(false);
            await CommandAsync($"client udpport {udpPort}", required: true, cancellationToken).ConfigureAwait(false);
            await CommandAsync("sub slice all", required: false, cancellationToken).ConfigureAwait(false);

            var reply = await CommandAsync($"stream create type=dax_rx dax_channel={_daxChannel}", required: true, cancellationToken)
                .ConfigureAwait(false);
            _streamId = FlexApiLine.ParseLeadingHexId(reply.Message);
            _logger.LogInformation("DAX audio stream on channel {Channel}: stream ID {StreamId}",
                _daxChannel, _streamId is { } id ? $"0x{id:X8}" : "not in reply");

            // Slice status arrives right after "sub slice all"; give it a moment.
            for (var i = 0; i < 15 && _sliceIndex is null; i++)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            SetTuning(DaxAudioRate, CenterFrequencyHz);
            _cts = new CancellationTokenSource();
            _receiveLoop = Task.Run(() => ReceiveLoopAsync(_udp, _cts.Token));
            SetState(SignalSourceState.Running, SliceProblem() ?? $"Waiting for DAX audio on UDP {udpPort}…");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not start FlexRadio DAX audio source");
            await CleanUpAsync().ConfigureAwait(false);
            SetState(SignalSourceState.Faulted, ex.Message);
        }
    }

    public override async Task StopAsync()
    {
        if (State is SignalSourceState.Stopped or SignalSourceState.Stopping)
        {
            return;
        }

        SetState(SignalSourceState.Stopping);
        await CleanUpAsync().ConfigureAwait(false);
        SetState(SignalSourceState.Stopped);
    }

    /// <summary>Tunes the slice to a new dial frequency ("slice tune"). Returns null on success, else why it failed.</summary>
    public async Task<string?> RetuneAsync(double dialHz, CancellationToken ct = default)
    {
        if (_api is not { IsConnected: true } api || State != SignalSourceState.Running)
        {
            return "The stream is not running.";
        }

        if (_sliceIndex is not { } slice)
        {
            return $"No slice is known for DAX {_daxChannel} yet.";
        }

        var mhz = (dialHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture);
        var reply = await api.SendCommandAsync($"slice tune {slice} {mhz}", cancellationToken: ct).ConfigureAwait(false);
        _logger.LogInformation("Retune: 'slice tune {Slice} {Mhz}' → {Reply}", slice, mhz, reply);
        if (!reply.IsSuccess)
        {
            return $"The radio refused to tune the slice ({reply}).";
        }

        // The client that asked may not get the slice's status back, so take the new dial frequency now.
        SetTuning(DaxAudioRate, dialHz);
        return null;
    }

    private string? SliceProblem()
    {
        if (_sliceIndex is null)
        {
            return $"No slice has DAX channel {_daxChannel}. Choose DAX {_daxChannel} on a slice in SmartSDR.";
        }

        var mode = SliceMode;
        return mode is not null && !mode.Equals("USB", StringComparison.OrdinalIgnoreCase) && !mode.Equals("DIGU", StringComparison.OrdinalIgnoreCase)
            ? $"The slice is in {mode}; decoders expect USB or DIGU, so frequencies will be wrong."
            : null;
    }

    internal void OnStatus(string text)
    {
        // "slice 0 in_use=1 RF_frequency=14.074000 mode=DIGU dax=1": the index is decimal, so it is part of the object words.
        var status = FlexStatus.Parse(text);
        var words = status.Object.Split(' ');
        if (words.Length != 2 || !words[0].Equals("slice", StringComparison.OrdinalIgnoreCase)
            || !uint.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            return;
        }

        bool ours;
        double rfMhz;
        lock (_slicesLock)
        {
            if (text.Contains("in_use=0", StringComparison.OrdinalIgnoreCase))
            {
                _slices.Remove(index);
            }
            else
            {
                var known = _slices.TryGetValue(index, out var s) ? s : (Dax: 0, RfMhz: 0.0, Mode: (string?)null);
                _slices[index] = (status.GetInt("dax") ?? known.Dax, status.GetDouble("RF_frequency") ?? known.RfMhz,
                    status.Fields.TryGetValue("mode", out var mode) ? mode : known.Mode);
            }

            if (_slices.TryGetValue(index, out var slice) && slice.Dax == _daxChannel)
            {
                _sliceIndex = index;
            }
            else if (_sliceIndex == index)
            {
                _sliceIndex = null; // our DAX channel moved to another slice
            }

            ours = _sliceIndex == index;
            rfMhz = ours ? _slices[index].RfMhz : 0;
        }

        if (ours && rfMhz > 0)
        {
            if (CenterFrequencyHz > 0 && Math.Abs((rfMhz * 1e6) - CenterFrequencyHz) > 0.5)
            {
                _logger.LogInformation("Slice retuned: {Old:0.000000} → {New:0.000000} MHz", CenterFrequencyHz / 1e6, rfMhz);
            }

            SetTuning(DaxAudioRate, rfMhz * 1e6);
        }

        if (State == SignalSourceState.Running && ours)
        {
            SetStatusMessage(SliceProblem());
        }
    }

    /// <summary>Audio samples from one DAX packet's payload: the left channel of float stereo, or int16 mono. Null when not audio.</summary>
    internal float[]? DecodePayload(ushort? packetClass, ReadOnlySpan<byte> payload)
    {
        if (packetClass == Int16MonoClass)
        {
            var mono = new float[payload.Length / 2];
            for (var i = 0; i < mono.Length; i++)
            {
                mono[i] = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(i * 2, 2)) / 32768f;
            }

            return mono;
        }

        var stereo = _floatDecoder.Decode(payload);
        if (stereo is null)
        {
            return null;
        }

        var left = new float[stereo.Length / 2];
        for (var i = 0; i < left.Length; i++)
        {
            left[i] = stereo[2 * i];
        }

        return left;
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                _logger.LogDebug(ex, "DAX audio receive error");
                continue;
            }

            if (!Vita49Packet.TryParse(result.Buffer, out var packet) || !packet.IsData)
            {
                continue;
            }

            if (_streamId is { } wanted && packet.StreamId is { } sid && sid != wanted)
            {
                continue;
            }

            if (!_firstPacketLogged)
            {
                _firstPacketLogged = true;
                _logger.LogInformation("First DAX audio packet: stream 0x{Stream:X8}, class 0x{Info:X4}/0x{Pkt:X4}, payload {Bytes} bytes",
                    packet.StreamId ?? 0, packet.InformationClassCode ?? 0, packet.PacketClassCode ?? 0, packet.Payload.Length);
            }

            if (_lastPacketCount is { } last)
            {
                var gap = (packet.PacketCount - last - 1) & 0xF;
                if (gap > 0)
                {
                    CountLostPackets(gap);
                }
            }

            _lastPacketCount = packet.PacketCount;

            var samples = DecodePayload(packet.PacketClassCode, packet.Payload.Span);
            if (samples is null || CenterFrequencyHz <= 0)
            {
                continue;
            }

            if (StatusMessage is not null && SliceProblem() is null)
            {
                SetStatusMessage(null);
            }

            Publish(samples);
        }
    }

    private async Task<FlexReply> CommandAsync(string command, bool required, CancellationToken ct)
    {
        var reply = await _api!.SendCommandAsync(command, cancellationToken: ct).ConfigureAwait(false);
        if (!reply.IsSuccess)
        {
            if (required)
            {
                throw new InvalidOperationException($"The radio refused '{command}': {reply}");
            }

            _logger.LogWarning("The radio refused '{Command}': {Reply}", command, reply);
        }

        return reply;
    }

    private async Task CleanUpAsync()
    {
        if (_api is { IsConnected: true } && _streamId is { } id)
        {
            try
            {
                await _api.SendCommandAsync($"stream remove 0x{id:X8}", TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Could not remove DAX audio stream");
            }
        }

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        _udp?.Dispose();
        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        if (_api is not null)
        {
            await _api.DisposeAsync().ConfigureAwait(false);
        }

        _api = null;
        _udp = null;
        _receiveLoop = null;
        _cts?.Dispose();
        _cts = null;
    }
}
