using System.Net;
using System.Net.Sockets;
using FlexDecoder.Signal.Vita;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Signal.Flex;

/// <summary>
/// I/Q from a FlexRadio DAX IQ channel. Works like FlexRadio's own DAX program: SmartSDR
/// owns the panadapter (only a GUI client may create one), and this source asks the radio for a
/// DAX IQ stream on its channel. If no panadapter has that channel, it gives the channel to a
/// panadapter that has none (as choosing it in SmartSDR would), and says so when it cannot.
/// </summary>
/// <remarks>
/// FlexRadio does not document the DAX IQ packet format or the status lines in detail, so
/// this source logs what it sees (first status lines, first packet's header and class codes,
/// detected sample byte order) and fills in rate and frequency from whatever it can find,
/// falling back to the measured packet rate.
/// </remarks>
public sealed class FlexDaxIqSource : SignalSourceBase, ITunableSource
{
    private static readonly int[] DaxIqRates = [24_000, 48_000, 96_000, 192_000];

    /// <summary>DAX IQ rates the radio offers, samples per second.</summary>
    public static IReadOnlyList<int> SupportedDaxIqRates => DaxIqRates;

    /// <summary>
    /// The rate asked for unless told otherwise: 192 kHz, so one panadapter covers every HFDL
    /// channel within ±94 kHz of its centre.
    /// </summary>
    public const int DefaultDaxIqRate = 192_000;
    private const int StatusLinesToLog = 40;

    /// <summary>Measurements in a row (2 s each) that must find another DAX IQ rate before the reported one is replaced.</summary>
    private const int RateDisagreementsToCorrect = 2;

    /// <summary>
    /// DAX IQ floats arrive on an int16 scale (seen on a FLEX-8400, firmware 4.2.20: whole numbers
    /// in the tens to thousands), so they are divided by this to give the ±1.0 full scale used elsewhere.
    /// </summary>
    private const float DaxIqFullScale = 32768f;

    private readonly string _host;
    private readonly int _apiPort;
    private readonly int _daxIqChannel;
    private readonly int _requestedRate;
    private readonly ILogger<FlexDaxIqSource> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IqPayloadDecoder _decoder = new();
    private FlexApiClient? _api;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private uint? _streamId;
    private int _statusLinesLogged;
    private bool _firstPacketLogged;
    private bool _foreignStreamLogged;
    private int? _lastPacketCount;
    private double _reportedRate;
    private double _lastMeasuredRate;
    private long _lostPacketsAtLastMeasurement;
    private int _rateDisagreements;
    private double _centerHz;
    private uint? _panId;

    // Every panadapter seen: its DAX IQ channel (0 = none) and centre, MHz.
    private readonly Dictionary<uint, (int Channel, double CenterMhz)> _pans = [];
    private readonly Lock _pansLock = new();

    /// <summary>How long to wait for the radio's panadapter status before choosing one.</summary>
    internal TimeSpan PanStatusWait { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>How long without DAX IQ data before saying what is likely wrong.</summary>
    internal TimeSpan NoDataWarning { get; init; } = TimeSpan.FromSeconds(10);

    /// <param name="daxIqRate">DAX IQ rate to ask the radio for: one of <see cref="SupportedDaxIqRates"/>.</param>
    public FlexDaxIqSource(string host, int apiPort, int daxIqChannel, ILoggerFactory loggerFactory, int daxIqRate = DefaultDaxIqRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(daxIqChannel, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(daxIqChannel, 4);
        if (!DaxIqRates.Contains(daxIqRate))
        {
            throw new ArgumentOutOfRangeException(nameof(daxIqRate), daxIqRate,
                $"DAX IQ rate must be one of {string.Join(", ", DaxIqRates)}.");
        }

        _host = host;
        _apiPort = apiPort;
        _daxIqChannel = daxIqChannel;
        _requestedRate = daxIqRate;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<FlexDaxIqSource>();
    }

    public override string Name => $"FlexRadio {_host} DAX IQ {_daxIqChannel}";

    public override SampleKind Kind => SampleKind.Complex;

    public uint? StreamId => _streamId;

    /// <summary>The DAX IQ rate asked of the radio, samples per second.</summary>
    public int RequestedRate => _requestedRate;

    public FloatByteOrder DetectedByteOrder => _decoder.ByteOrder;

    /// <summary>The panadapter feeding this DAX IQ channel, once known.</summary>
    public uint? PanId => _panId;

    /// <summary>
    /// Moves the panadapter feeding this stream to a new centre frequency ("display pan set …
    /// center=", as FlexLib sends). The new centre takes effect when the radio confirms it in the
    /// pan's status. Returns null on success, else why it failed. Only retunes the panadapter;
    /// it never touches transmit settings.
    /// </summary>
    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (_api is not { IsConnected: true } api || State != SignalSourceState.Running)
        {
            return "The stream is not running.";
        }

        if (_panId is not { } pan)
        {
            return $"No panadapter is known for DAX IQ {_daxIqChannel} yet.";
        }

        var mhz = (centerHz / 1e6).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture);
        FlexReply? reply = null;
        foreach (var command in new[] { $"display pan set 0x{pan:X8} center={mhz}", $"display panafall set 0x{pan:X8} center={mhz}" })
        {
            reply = await api.SendCommandAsync(command, cancellationToken: ct).ConfigureAwait(false);
            _logger.LogInformation("Retune: '{Command}' → {Reply}", command, reply);
            if (reply.IsSuccess)
            {
                // The radio sends the new centre to other clients as status, but to the one that
                // asked only in the reply ("OK 13.3", MHz), so take it from there.
                ApplyRetuneReply(reply.Message, centerHz);
                return null;
            }
        }

        return $"The radio refused to retune the panadapter ({reply}).";
    }

    /// <summary>Takes the centre the radio confirmed in a retune reply (MHz), else the one asked for.</summary>
    internal void ApplyRetuneReply(string replyMessage, double requestedHz)
    {
        var hz = double.TryParse(replyMessage.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mhz) && mhz > 0
            ? mhz * 1e6
            : requestedHz;
        if (Math.Abs(hz - _centerHz) <= 0.5)
        {
            return;
        }

        _logger.LogInformation("Pan retuned: centre {Old:0.000000} → {New:0.000000} MHz", _centerHz / 1e6, hz / 1e6);
        _centerHz = hz;
        lock (_pansLock)
        {
            if (_panId is { } pan && _pans.TryGetValue(pan, out var p))
            {
                _pans[pan] = (p.Channel, hz / 1e6);
            }
        }

        SetTuning(_reportedRate > 0 ? _reportedRate : SampleRate, _centerHz);
    }

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (State is SignalSourceState.Running or SignalSourceState.Starting)
        {
            return;
        }

        SetState(SignalSourceState.Starting, $"Connecting to {_host}…");
        _streamId = null;
        _lastPacketCount = null;
        _reportedRate = 0;
        _lastMeasuredRate = 0;
        _lostPacketsAtLastMeasurement = 0;
        _rateDisagreements = 0;
        _centerHz = 0;
        _panId = null;
        _firstPacketLogged = false;
        lock (_pansLock)
        {
            _pans.Clear();
        }

        try
        {
            // UDP first, so the radio can be told where to send the stream.
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            _udp.Client.ReceiveBufferSize = 4 * 1024 * 1024;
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
            await CommandAsync("sub pan all", required: false, cancellationToken).ConfigureAwait(false);
            await CommandAsync("sub dax_iq all", required: false, cancellationToken).ConfigureAwait(false);

            var reply = await CommandAsync($"stream create type=dax_iq daxiq_channel={_daxIqChannel}", required: true, cancellationToken)
                .ConfigureAwait(false);
            // The reply names our stream for certain; a status seen before it may have been another client's.
            _streamId = FlexApiLine.ParseLeadingHexId(reply.Message) ?? _streamId;
            _logger.LogInformation("DAX IQ stream on channel {Channel}: reply '{Reply}', stream ID {StreamId}",
                _daxIqChannel, reply.Message, _streamId is { } id ? $"0x{id:X8}" : "not in reply");

            var rateProblem = await RequestRateAsync(cancellationToken).ConfigureAwait(false);
            var panProblem = await EnsurePanAsync(cancellationToken).ConfigureAwait(false);

            _cts = new CancellationTokenSource();
            _receiveLoop = Task.Run(() => ReceiveLoopAsync(_udp, _cts.Token));
            _ = WarnIfNoDataAsync(_cts.Token);
            SetState(SignalSourceState.Running, panProblem ?? rateProblem ?? $"Waiting for DAX IQ data on UDP {udpPort}…");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not start FlexRadio DAX IQ source");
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
                _logger.LogDebug(ex, "Could not remove DAX IQ stream");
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

    /// <summary>
    /// Asks the radio for <see cref="RequestedRate"/> on our DAX IQ stream: "stream set 0x… daxiq_rate=…"
    /// (FlexLib's DAXIQStream.SampleRate), then the pre-v2 "dax iq set … rate=…". Returns a warning
    /// when the radio refuses both, else null; the stream then stays at the radio's rate.
    /// </summary>
    private async Task<string?> RequestRateAsync(CancellationToken ct)
    {
        var commands = new List<string>();
        if (_streamId is { } id)
        {
            commands.Add($"stream set 0x{id:X8} daxiq_rate={_requestedRate}");
        }

        commands.Add($"dax iq set {_daxIqChannel} rate={_requestedRate}");

        FlexReply? reply = null;
        foreach (var command in commands)
        {
            reply = await _api!.SendCommandAsync(command, cancellationToken: ct).ConfigureAwait(false);
            _logger.LogInformation("DAX IQ rate: '{Command}' → {Reply}", command, reply);
            if (reply.IsSuccess)
            {
                _reportedRate = _requestedRate;
                SetTuning(_reportedRate, _centerHz);
                _logger.LogInformation("DAX IQ stream set to {Rate} kHz", _requestedRate / 1e3);
                return null;
            }
        }

        var current = _reportedRate > 0 ? $"{_reportedRate / 1e3:0} kHz" : "its current rate";
        var problem = $"The radio refused a {_requestedRate / 1e3:0} kHz DAX IQ rate ({reply}); staying at {current}, so fewer HFDL channels fit in the panadapter.";
        _logger.LogWarning("{Problem}", problem);
        return problem;
    }

    /// <summary>
    /// Makes sure a panadapter feeds our DAX IQ channel: if none does, gives the channel to one that
    /// has no DAX IQ channel. Returns what is wrong when that is not possible, else null.
    /// </summary>
    private async Task<string?> EnsurePanAsync(CancellationToken ct)
    {
        // "sub pan all" makes the radio send every panadapter's status; give it a moment.
        var waited = TimeSpan.Zero;
        var step = TimeSpan.FromMilliseconds(100);
        while (_panId is null && waited < PanStatusWait)
        {
            await Task.Delay(step, ct).ConfigureAwait(false);
            waited += step;
        }

        if (_panId is not null)
        {
            return null;
        }

        var (choice, problem) = ChoosePan();
        if (choice is not { } pan)
        {
            _logger.LogWarning("DAX IQ channel {Channel}: {Problem}", _daxIqChannel, problem);
            return problem;
        }

        // SmartSDR v2+ calls it a panafall; older firmware takes "display pan set".
        var reply = await CommandAsync($"display panafall set 0x{pan:X8} daxiq_channel={_daxIqChannel}", required: false, ct).ConfigureAwait(false);
        if (!reply.IsSuccess)
        {
            reply = await CommandAsync($"display pan set 0x{pan:X8} daxiq_channel={_daxIqChannel}", required: false, ct).ConfigureAwait(false);
        }

        if (!reply.IsSuccess)
        {
            var refused = $"No panadapter has DAX IQ channel {_daxIqChannel}, and the radio refused to assign it ({reply}). Choose DAX IQ {_daxIqChannel} on a panadapter in SmartSDR.";
            _logger.LogWarning("{Problem}", refused);
            return refused;
        }

        double centerMhz;
        lock (_pansLock)
        {
            centerMhz = _pans.TryGetValue(pan, out var p) ? p.CenterMhz : 0;
            _pans[pan] = (_daxIqChannel, centerMhz);
        }

        _panId = pan;
        if (centerMhz > 0 && _centerHz <= 0)
        {
            _centerHz = centerMhz * 1e6;
            SetTuning(_reportedRate > 0 ? _reportedRate : SampleRate, _centerHz);
        }

        _logger.LogInformation("No panadapter had DAX IQ channel {Channel}: assigned it to panadapter 0x{Pan:X8} (centre {Center:0.000000} MHz)",
            _daxIqChannel, pan, centerMhz);
        return null;
    }

    /// <summary>The panadapter to give our DAX IQ channel to: the first with no DAX IQ channel. Otherwise why there is none.</summary>
    internal (uint? Pan, string? Problem) ChoosePan()
    {
        lock (_pansLock)
        {
            if (_pans.Count == 0)
            {
                return (null, $"the radio has no panadapter. Open one in SmartSDR and choose DAX IQ {_daxIqChannel} on it.");
            }

            var free = _pans.Where(p => p.Value.Channel <= 0).Select(p => p.Key).Order().ToList();
            if (free.Count > 0)
            {
                return (free[0], null);
            }

            var used = string.Join(", ", _pans.OrderBy(p => p.Key).Select(p => $"0x{p.Key:X8} on DAX IQ {p.Value.Channel}"));
            return (null, $"every panadapter already has another DAX IQ channel ({used}). Choose DAX IQ {_daxIqChannel} on one in SmartSDR, or change the channel in Settings.");
        }
    }

    private async Task WarnIfNoDataAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(NoDataWarning, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_firstPacketLogged && State == SignalSourceState.Running)
        {
            var message = $"No DAX IQ data after {NoDataWarning.TotalSeconds:0} s. Check that a panadapter has DAX IQ {_daxIqChannel} in SmartSDR.";
            _logger.LogWarning("{Message}", message);
            SetStatusMessage(message);
        }
        else if (_centerHz <= 0 && State == SignalSourceState.Running)
        {
            var message = $"DAX IQ data is arriving, but no panadapter on DAX IQ {_daxIqChannel} has reported its centre frequency, so it cannot be decoded.";
            _logger.LogWarning("{Message}", message);
            SetStatusMessage(message);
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

    internal void OnStatus(string text)
    {
        if (_statusLinesLogged < StatusLinesToLog)
        {
            _statusLinesLogged++;
            _logger.LogInformation("FlexRadio status: {Status}", text);
        }

        var status = FlexStatus.Parse(text);
        var isPan = status.Object.Contains("pan", StringComparison.OrdinalIgnoreCase);

        // The radio names a pan's DAX IQ channel only in its full status; when the pan is
        // retuned it sends just the changed fields (center=…). So remember which pan is ours.
        if (isPan && status.Id is { } seenPan)
        {
            lock (_pansLock)
            {
                if (text.Contains(" removed", StringComparison.OrdinalIgnoreCase))
                {
                    _pans.Remove(seenPan);
                }
                else
                {
                    var known = _pans.TryGetValue(seenPan, out var p) ? p : (Channel: 0, CenterMhz: 0.0);
                    _pans[seenPan] = (status.GetInt("daxiq_channel") ?? known.Channel, status.GetDouble("center") ?? known.CenterMhz);
                }
            }
        }

        if (isPan && status.Id is { } panId && status.GetInt("daxiq_channel") is { } panChannel)
        {
            if (panChannel == _daxIqChannel)
            {
                _panId = panId;
            }
            else if (_panId == panId)
            {
                _panId = null; // our channel was moved to another pan
            }
        }

        // A changed stream sends only what changed ("stream 0x… daxiq_rate=192000"), so know it by its ID too.
        // Another client (SmartSDR's DAX, a second decoder) may have its own stream on the same DAX IQ
        // channel at another rate: a stream is ours only by its ID, never by its channel, once the ID
        // is known. Before that, the first DAX IQ stream on our channel is taken to be ours.
        var isStream = status.Object.StartsWith("stream", StringComparison.OrdinalIgnoreCase);
        var ours = isStream
            ? status.Id is { } streamId && (streamId == _streamId
                || (_streamId is null && status.GetInt("daxiq_channel") == _daxIqChannel
                    && status.Fields.TryGetValue("type", out var streamType) && streamType.Equals("dax_iq", StringComparison.OrdinalIgnoreCase)))
            : status.GetInt("daxiq_channel") == _daxIqChannel || (isPan && status.Id is not null && status.Id == _panId);
        if (!ours)
        {
            if (isStream && status.Id is { } other && status.GetDouble("daxiq_rate") is { } otherRate && other != _streamId)
            {
                _logger.LogDebug("Ignoring rate {Rate} of stream 0x{Other:X8} (ours is {Ours})", otherRate, other,
                    _streamId is { } mine ? $"0x{mine:X8}" : "not known yet");
            }

            return;
        }

        // The panadapter assigned to our channel gives the centre frequency (MHz).
        if (isPan && status.GetDouble("center") is { } centerMhz && Math.Abs((centerMhz * 1e6) - _centerHz) > 0.5)
        {
            if (_centerHz > 0)
            {
                _logger.LogInformation("Pan retuned: centre {Old:0.000000} → {New:0.000000} MHz", _centerHz / 1e6, centerMhz);
            }

            _centerHz = centerMhz * 1e6;
        }

        // A stream or DAX IQ status may give the stream ID and rate (kHz or Hz).
        if (status.Object.StartsWith("stream", StringComparison.OrdinalIgnoreCase) && status.Id is { } id
            && status.Fields.TryGetValue("type", out var type) && type.Equals("dax_iq", StringComparison.OrdinalIgnoreCase))
        {
            _streamId ??= id;
            if (status.Fields.TryGetValue("payload_endian", out var endian) && _decoder.ByteOrder == FloatByteOrder.Unknown)
            {
                var order = endian.Equals("little", StringComparison.OrdinalIgnoreCase) ? FloatByteOrder.LittleEndian
                    : endian.Equals("big", StringComparison.OrdinalIgnoreCase) ? FloatByteOrder.BigEndian
                    : FloatByteOrder.Unknown;
                if (order != FloatByteOrder.Unknown)
                {
                    _decoder.SetByteOrder(order);
                    _logger.LogInformation("Radio reports DAX IQ payload byte order {Order}", order);
                }
            }
        }

        var rate = status.GetDouble("daxiq_rate") ?? status.GetDouble("rate");
        if (rate is > 0)
        {
            _reportedRate = rate < 1000 ? rate.Value * 1000 : rate.Value;
        }

        SetTuning(_reportedRate > 0 ? _reportedRate : SampleRate, _centerHz);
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

                _logger.LogDebug(ex, "DAX IQ receive error");
                continue;
            }

            if (!Vita49Packet.TryParse(result.Buffer, out var packet) || !packet.IsData)
            {
                continue;
            }

            if (_streamId is { } wanted && packet.StreamId is { } sid && sid != wanted)
            {
                if (!_foreignStreamLogged)
                {
                    _foreignStreamLogged = true;
                    _logger.LogInformation("Ignoring VITA-49 stream 0x{Other:X8} (ours is 0x{Ours:X8})", sid, wanted);
                }

                continue;
            }

            if (!_firstPacketLogged)
            {
                _firstPacketLogged = true;
                _streamId ??= packet.StreamId;
                _logger.LogInformation(
                    "First DAX IQ packet: type {Type}, stream 0x{Stream:X8}, OUI 0x{Oui:X6}, class 0x{Info:X4}/0x{Pkt:X4}, " +
                    "timestamps int={Tsi} frac={Tsf}, payload {Bytes} bytes, trailer {Trailer}",
                    packet.Type, packet.StreamId ?? 0, packet.Oui ?? 0, packet.InformationClassCode ?? 0, packet.PacketClassCode ?? 0,
                    packet.IntegerTimestamp is not null, packet.FractionalTimestamp is not null, packet.Payload.Length,
                    packet.Trailer is not null);
                _logger.LogInformation("First DAX IQ floats: little-endian [{Little}], big-endian [{Big}]",
                    string.Join(", ", IqPayloadDecoder.Peek(packet.Payload.Span, bigEndian: false, 8).Select(v => v.ToString("G4"))),
                    string.Join(", ", IqPayloadDecoder.Peek(packet.Payload.Span, bigEndian: true, 8).Select(v => v.ToString("G4"))));
            }

            TrackPacketCount(packet.PacketCount);

            var orderBefore = _decoder.ByteOrder;
            var samples = _decoder.Decode(packet.Payload.Span);
            if (orderBefore == FloatByteOrder.Unknown && _decoder.ByteOrder != FloatByteOrder.Unknown)
            {
                _logger.LogInformation("DAX IQ samples are {Order} float32", _decoder.ByteOrder);
            }

            if (samples is null)
            {
                continue;
            }

            if (State == SignalSourceState.Running && StatusMessage is not null)
            {
                SetStatusMessage(null);
            }

            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] /= DaxIqFullScale;
            }

            Publish(samples);
            SnapRateFromMeasurement();
        }
    }

    private void TrackPacketCount(int count)
    {
        if (_lastPacketCount is { } last)
        {
            var gap = (count - last - 1) & 0xF;
            if (gap > 0)
            {
                CountLostPackets(gap);
            }
        }

        _lastPacketCount = count;
    }

    private void SnapRateFromMeasurement()
    {
        var stats = Stats;
        CheckRateAgainstMeasurement(stats.MeasuredSampleRate, stats.LostPackets);
    }

    /// <summary>
    /// If the radio never reported the rate, uses the nearest DAX IQ rate to what is measured. If
    /// it did but the samples keep arriving at another DAX IQ rate, the report was wrong (it may
    /// have come from another client's stream), and the measured rate is used: decoding, the
    /// identifier and recordings all depend on it. Called for every packet; acts only when a new
    /// measurement (every 2 s) is in.
    /// </summary>
    internal void CheckRateAgainstMeasurement(double measured, long lostPackets)
    {
        if (measured <= 0 || measured == _lastMeasuredRate)
        {
            return;
        }

        _lastMeasuredRate = measured;
        var lostInWindow = lostPackets - _lostPacketsAtLastMeasurement;
        _lostPacketsAtLastMeasurement = lostPackets;

        var nearest = DaxIqRates.MinBy(r => Math.Abs(r - measured));
        var onARate = Math.Abs(nearest - measured) / nearest < 0.05;
        if (_reportedRate <= 0)
        {
            if (Math.Abs(nearest - measured) / nearest < 0.1 && SampleRate != nearest)
            {
                _logger.LogInformation("DAX IQ rate not reported; measured {Measured:F0} S/s, using {Rate}", measured, nearest);
                SetTuning(nearest, _centerHz);
            }

            return;
        }

        // Lost packets only make the measurement low, so a low one counts only from a window that
        // lost none. Two windows in a row (about 4 s) must agree before the reported rate is dropped.
        var disagrees = onARate && nearest != _reportedRate && (nearest > _reportedRate || lostInWindow == 0);
        if (!disagrees)
        {
            _rateDisagreements = 0;
            return;
        }

        if (++_rateDisagreements < RateDisagreementsToCorrect)
        {
            return;
        }

        _rateDisagreements = 0;
        _logger.LogWarning("DAX IQ samples arrive at {Measured:F0} S/s, not the reported {Reported:F0}: using {Rate}",
            measured, _reportedRate, nearest);
        _reportedRate = nearest;
        SetTuning(nearest, _centerHz);
    }
}
