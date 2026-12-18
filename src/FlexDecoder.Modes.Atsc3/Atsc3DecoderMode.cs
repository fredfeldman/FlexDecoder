using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// ATSC 3.0 (NextGen TV) on a 6 MHz TV channel. Stage 1: the bootstrap of every physical layer
/// frame (A/321), found and read: version, emergency alert wake-up bits, time to the next frame,
/// system bandwidth, post-bootstrap sample rate and the preamble structure (A/322 Table H.1.1).
/// Stage 2: the preamble after it demodulated and its L1-Basic and L1-Detail signalling decoded
/// (A/322 §6.5, §7.2.5, §9.2, §9.3): subframes, PLPs, their modulation and coding, the broadcast
/// stream ID and the frame time. Stage 3: the subframes demodulated and the PLPs that carry Low
/// Level Signalling decoded (time deinterleaving, LDPC, BCH or CRC; A/322 §6–§8) down to their
/// Baseband Packets, ALP and the LLS tables (A/330, A/331 §6). Stage 4: the Service Layer
/// Signalling of Services delivered by ROUTE (A/331 §7.1, Annex A) or MMTP (A/331 §7.2; packet
/// layouts from ARIB STD-B60), from the PLPs the Link Mapping Table names: USBD, S-TSID, MPD, HELD
/// and the MMT package table. The published frequency is the channel centre;
/// the channel keeps ±3 MHz at 6.912 MS/s or more, so it needs a wideband source (HackRF, bladeRF,
/// SDRplay, SoapySDR or a recording), not an RTL-SDR. Nothing is decrypted. Its channels are the
/// ATSC 3.0 bookmarks in the frequency database, while <see cref="Atsc3Settings.Enabled"/> is on.
/// </summary>
public sealed class Atsc3DecoderMode : IAutoChannelMode
{
    public const string ModeId = "atsc3";

    private readonly ISettingsService? _settings;
    private readonly IFrequencyDatabase? _frequencies;

    public Atsc3DecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null)
    {
        _settings = settings;
        _frequencies = frequencies;

        // No TV channel is bundled: the user's bookmarks are the channels, so take one up as soon as it is added.
        if (frequencies is not null)
        {
            frequencies.Changed += (_, _) => ReloadChannels();
        }
    }

    public string Id => ModeId;

    public string DisplayName => "ATSC 3.0 (NextGen TV)";

    public ModeCategory Category => ModeCategory.Broadcast;

    public string Description => "ATSC 3.0 (NextGen TV) on a 6 MHz TV channel: the bootstrap (version, emergency alert wake-up, frame timing, preamble structure), the preamble's L1-Basic and L1-Detail signalling (subframes, PLPs, modulation and coding, broadcast stream ID, frame time), the Low Level Signalling the PLPs carry (service list, system time, emergency alerts) and each service's signalling over ROUTE or MMTP (names, components, codecs, languages, apps; protected content reported, never decrypted). Needs a stream of at least 6.912 MS/s.";

    /// <summary>Centre = published frequency (the TV channel's centre); ±3 MHz at 6.912 MS/s, the post-bootstrap rate of a 6 MHz channel.</summary>
    public ChannelSpec Channel { get; } = new(0, 3_000_000, 6_912_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new Atsc3ChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        _settings?.Current.Atsc3.Enabled == true && _frequencies is not null
            ? _frequencies.AutoChannels(ModeId, _settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// How often an unchanged bootstrap is reported again. A change of any field (an emergency alert
    /// wake-up above all) is reported at once.
    /// </summary>
    public TimeSpan ReportInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The most FEC Blocks of each LLS-carrying PLP decoded per subframe; 0 for all. LDPC decoding
    /// of a whole channel is far more than real time allows, and LLS tables repeat, so a share is
    /// enough to catch them.
    /// </summary>
    public int MaxFecBlocksPerSubframe { get; init; } = 16;

    /// <summary>
    /// Share of a subframe's time on air that decoding its LLS PLPs may take, so the channel keeps up
    /// with the stream; 0 for no limit.
    /// </summary>
    public double PlpDecodeShare { get; init; } = 0.4;

    /// <summary>Raised for every LLS table read from a PLP (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<Atsc3LlsReception>? LlsDecoded;

    internal void Raise(Atsc3LlsReception reception) => LlsDecoded?.Invoke(this, reception);

    /// <summary>Raised for every SLS package read for a Service (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<Atsc3SlsReception>? SlsDecoded;

    internal void Raise(Atsc3SlsReception reception) => SlsDecoded?.Invoke(this, reception);

    /// <summary>Raised for every update of an MMTP Service's signalling (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<Atsc3MmtSlsReception>? MmtSlsDecoded;

    internal void Raise(Atsc3MmtSlsReception reception) => MmtSlsDecoded?.Invoke(this, reception);

    /// <summary>Raised for every bootstrap read (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<Atsc3Reception>? BootstrapDecoded;

    internal void Raise(Atsc3Reception reception) => BootstrapDecoded?.Invoke(this, reception);

    /// <summary>Raised for every preamble whose L1-Basic was read (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<Atsc3L1Reception>? L1Decoded;

    internal void Raise(Atsc3L1Reception reception) => L1Decoded?.Invoke(this, reception);

    /// <summary>The message the channel list shows for a bootstrap.</summary>
    /// <param name="frames">Bootstraps of this kind read since the last report, this one included.</param>
    /// <param name="framePeriod">Measured time from one bootstrap to the next, if two in a row were read.</param>
    public static DecodedMessage ToMessage(BootstrapDetection d, DateTimeOffset time, double frequencyHz, string source,
        long frames = 1, TimeSpan? framePeriod = null)
    {
        var info = d.Info;
        var inv = CultureInfo.InvariantCulture;
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Bootstrap version", info.Version + (info.MajorVersion == 0 && info.MinorVersion == 0 ? " (ATSC 3.0)" : " (not ATSC 3.0 as A/322 defines it)")),
            new("Bootstrap symbols", info.SymbolCount.ToString(inv)),
            new("Emergency alert wake-up", WakeUpText(info)),
            new("Next frame", info.MinTimeToNextMs is { } min
                ? $"{min.ToString(inv)}–{info.MaxTimeToNextMs?.ToString(inv) ?? "?"} ms after this bootstrap"
                : "reserved value 31"),
            new("System bandwidth", info.SystemBandwidthText),
            new("Sample rate after bootstrap", info.PostBootstrapSampleRateHz is { } bsrRate
                ? $"{(bsrRate / 1e6).ToString("0.000", inv)} MS/s (bsr_coefficient {info.BsrCoefficient.ToString(inv)})"
                : $"reserved bsr_coefficient {info.BsrCoefficient.ToString(inv)}"),
        };

        if (info.Preamble is { } p)
        {
            fields.Add(new("Preamble structure", $"{info.PreambleStructure.ToString(inv)}: {p}"));
            if (info.PostBootstrapSampleRateHz is { } sampleRate)
            {
                fields.Add(new("Guard interval", $"{(p.GuardIntervalSamples / sampleRate * 1e6).ToString("0.0", inv)} µs"));
                fields.Add(new("Preamble symbol", $"{((p.FftSize + p.GuardIntervalSamples) / sampleRate * 1e6).ToString("0", inv)} µs"));
            }

            fields.Add(new("L1-Basic cells", p.L1BasicCells.ToString(inv)));
        }
        else
        {
            fields.Add(new("Preamble structure", $"{info.PreambleStructure.ToString(inv)} (reserved)"));
        }

        fields.Add(new("Frequency offset", $"{d.FrequencyOffsetHz.ToString("+0;-0", inv)} Hz"));
        if (framePeriod is { } period)
        {
            fields.Add(new("Frame period", $"{period.TotalMilliseconds.ToString("0.0", inv)} ms"));
        }

        if (frames > 1)
        {
            fields.Add(new("Bootstraps", $"{frames.ToString(inv)} since the last report"));
        }

        var summary = $"ATSC 3.0 bootstrap {info.Version}, {info.SystemBandwidthText}"
            + (info.Preamble is { } q ? $", {q.FftName} {q.GuardIntervalName} Dx {q.PilotDx} L1-Basic mode {q.L1BasicMode}" : "")
            + (info.EaWakeUp != 0 ? $", EMERGENCY ALERT WAKE-UP {info.EaWakeUpBits}" : "");
        var raw = string.Join(' ', info.SymbolValues.Select(v => Convert.ToString(v, 2).PadLeft(8, '0')));
        return new DecodedMessage(ModeId, time, frequencyHz, source, summary, fields, $"Bootstrap symbols 1–3: {raw}", d.SnrDb);
    }

    private static string WakeUpText(BootstrapInfo info) =>
        info.EaWakeUp == 0
            ? "off (00)"
            : $"ON ({info.EaWakeUpBits}): setting {info.EaWakeUp}; at least one AEA message with wakeup=\"true\" is active (A/331 Annex G.2)";
}

/// <summary>One bootstrap read: when, where, and what it signals.</summary>
public sealed record Atsc3Reception(DateTimeOffset Time, double FrequencyHz, BootstrapDetection Bootstrap);

/// <summary>One preamble read: the bootstrap before it and the L1 signalling.</summary>
public sealed record Atsc3L1Reception(DateTimeOffset Time, double FrequencyHz, BootstrapDetection Bootstrap, PreambleDecode L1);

/// <summary>One LLS table read from a PLP of the frame that started at <paramref name="Time"/>.</summary>
public sealed record Atsc3LlsReception(DateTimeOffset Time, double FrequencyHz, int PlpId, LlsReception Lls);

/// <summary>One SLS package read from a PLP of the frame that started at <paramref name="Time"/>.</summary>
public sealed record Atsc3SlsReception(DateTimeOffset Time, double FrequencyHz, int PlpId, SlsReception Sls);

/// <summary>One update of an MMTP Service's signalling, from a PLP of the frame that started at <paramref name="Time"/>.</summary>
public sealed record Atsc3MmtSlsReception(DateTimeOffset Time, double FrequencyHz, int PlpId, MmtSlsReception Sls);

internal sealed class Atsc3ChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly Atsc3DecoderMode _mode;
    private readonly BootstrapReceiver _receiver = new();
    private readonly PreambleReceiver _preambles;
    private readonly RationalResampler? _resampler;
    private readonly double _delaySeconds;

    private DateTimeOffset? _origin;
    private BootstrapDetection? _last;
    private DateTimeOffset _lastTime;
    private BootstrapInfo? _reported;
    private DateTimeOffset _reportedAt;
    private long _sinceReport;
    private bool _synced;
    private long _found;
    private double? _snrDb;
    private string? _l1Reported;
    private DateTimeOffset _l1ReportedAt;

    // Stage 3: PLPs carrying LLS.
    private readonly Dictionary<int, PlpReceiver> _plps = [];
    private readonly Dictionary<int, LlsReceiver> _lls = [];
    private readonly Dictionary<FrameDecoder, (bool FollowsPrevious, DateTimeOffset Time, long Sequence)> _frameInfo = [];
    private readonly Dictionary<int, long> _plpLastFrame = [];
    private long _frameSequence;

    // Stage 4: Service Layer Signalling of ROUTE and MMTP Services, from whichever PLPs the LMT names.
    private readonly SlsReceiver _sls = new();
    private readonly MmtSlsReceiver _mmt = new();
    private readonly Dictionary<int, DateTimeOffset> _mmtReported = [];
    private bool _mmtVersionReported;
    private readonly HashSet<int> _slsPlps = [];
    private readonly List<UdpDatagram> _datagrams = [];
    private readonly Dictionary<int, (long Toi, DateTimeOffset At)> _slsReported = [];
    private readonly Dictionary<(int Plp, int Table, int Group), (int Version, DateTimeOffset At)> _llsReported = [];
    private double? _nextFrameSeconds;
    private bool _previousFrameOk;
    private FrameDecoder? _currentFrame;
    private string? _frameProblem;

    public Atsc3ChannelDecoder(ChannelContext context, Atsc3DecoderMode mode)
    {
        _context = context;
        _mode = mode;
        _preambles = new PreambleReceiver(context.SampleRate);
        if (Math.Abs(context.SampleRate - Bootstrap.SampleRate) > 1e-3)
        {
            if (context.SampleRate < 4_800_000)
            {
                throw new NotSupportedException(
                    $"ATSC 3.0 needs a channel of at least 6.912 MS/s (the bootstrap alone is 4.5 MHz wide); this one is {context.SampleRate / 1e6:0.###} MS/s.");
            }

            var (up, down) = Ratio(Bootstrap.SampleRate / context.SampleRate);
            _resampler = new RationalResampler(up, down, context.SampleRate, 2_400_000);
            _delaySeconds = _resampler.GroupDelayOutputSamples / _resampler.OutputRate;
        }
    }

    public ChannelDecoderStats Stats => new(_snrDb, _synced, _found, _found);

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _preambles.Push(iq);
        var samples = _resampler is null ? iq : _resampler.Process(iq);
        foreach (var d in _receiver.Process(samples))
        {
            var seconds = (d.SampleIndex / Bootstrap.SampleRate) - _delaySeconds;
            Report(d, _origin.Value + TimeSpan.FromSeconds(seconds));
            _preambles.Expect(d, seconds);
        }

        foreach (var p in _preambles.Poll())
        {
            if (p.Decode is { } l1)
            {
                var at = _origin.Value + TimeSpan.FromSeconds((p.Bootstrap.SampleIndex / Bootstrap.SampleRate) - _delaySeconds);
                ReportL1(p.Bootstrap, l1, at);
                StartFrame(p, l1, at);
            }
        }

        foreach (var frame in _preambles.PollFrames())
        {
            Frame(frame);
        }

        // The longest gap A/321 allows between frames of one version is under 6 s.
        if (_synced && _last is not null && time - _lastTime > TimeSpan.FromSeconds(10))
        {
            _synced = false;
            _context.Emit(new DecoderStatus(Atsc3DecoderMode.ModeId, time, _context.FrequencyHz, _context.Source, "ATSC 3.0 bootstrap lost"));
        }
    }

    public void Flush()
    {
        _receiver.Reset();
        _preambles.Reset();
        _origin = null;
        _last = null;
        _synced = false;
        foreach (var plp in _plps.Values)
        {
            plp.Reset();
        }

        foreach (var lls in _lls.Values)
        {
            lls.Gap();
        }

        _frameInfo.Clear();
        _plpLastFrame.Clear();
        _sls.Reset();
        _mmt.Reset();
        _nextFrameSeconds = null;
        _previousFrameOk = false;
        _currentFrame = null;
    }

    /// <summary>A PLP worth demodulating: it carries LLS, or the LMT says it carries a Service's SLS.</summary>
    private bool Wanted(L1DetailPlp plp) => plp.LlsFlag || _slsPlps.Contains(plp.Id);

    /// <summary>Starts demodulating the frame after a preamble whose L1-Detail was read, if it carries LLS.</summary>
    private void StartFrame(PreambleReception p, PreambleDecode l1, DateTimeOffset at)
    {
        if (_context.IsProbe || l1.Detail is not { } detail || !detail.Subframes.Any(s => s.Plps.Any(x => x.LlsFlag)))
        {
            _nextFrameSeconds = null;
            return;
        }

        var info = p.Bootstrap.Info;
        var layout = FrameLayout.Create(info.Preamble!, l1.Basic, detail, out var problem);
        if (layout is null)
        {
            _nextFrameSeconds = null;
            if (problem != _frameProblem)
            {
                _frameProblem = problem;
                _context.Emit(new DecoderStatus(Atsc3DecoderMode.ModeId, at, _context.FrequencyHz, _context.Source,
                    $"ATSC 3.0 PLPs not decoded: the frame uses {problem}"));
            }

            return;
        }

        double outRate = info.PostBootstrapSampleRateHz!.Value;
        double bootstrapStart = p.StartSeconds - (info.SymbolCount * Bootstrap.SymbolLength / Bootstrap.SampleRate);
        bool follows = _nextFrameSeconds is double expected && Math.Abs(bootstrapStart - expected) < 0.002;
        var b = l1.Basic;
        _nextFrameSeconds = b.FrameLengthMode == 0
            ? bootstrapStart + (b.FrameLength * 0.005)
            : p.StartSeconds + ((layout.Length + b.AdditionalSamples) / outRate);
        var decoder = new FrameDecoder(layout, l1, Wanted);
        _frameInfo[decoder] = (follows, at, ++_frameSequence);
        _preambles.StartFrame(p, decoder);
    }

    /// <summary>Hands a frame's PLP cells to the PLP receivers and reports the LLS tables they give.</summary>
    private void Frame(FrameProgress frame)
    {
        if (!_frameInfo.TryGetValue(frame.Decoder, out var info))
        {
            return;
        }

        bool frameFollows = true;
        if (frame.Decoder != _currentFrame)
        {
            frameFollows = info.FollowsPrevious && _previousFrameOk;
            _currentFrame = frame.Decoder;
        }

        foreach (var part in frame.Cells)
        {
            int id = part.Plp.Id;
            // A PLP's stream goes on only from its own last frame, the one just before this (or this one).
            bool continuous = _plpLastFrame.TryGetValue(id, out long lastFrame)
                && (lastFrame == info.Sequence || (lastFrame == info.Sequence - 1 && frameFollows));
            _plpLastFrame[id] = info.Sequence;
            if (!_plps.TryGetValue(id, out var plp))
            {
                _plps[id] = plp = new PlpReceiver { MaxBlocksPerSubframe = _mode.MaxFecBlocksPerSubframe };
                _lls[id] = new LlsReceiver { Datagram = _datagrams.Add };
            }

            var lls = _lls[id];
            var mapping = lls.LinkMapping;
            var sub = frame.Decoder.Layout.Subframes[part.Subframe];
            double airSeconds = (double)sub.Symbols * sub.SymbolSamples / frame.Preamble.Bootstrap.Info.PostBootstrapSampleRateHz!.Value;
            int sharing = Math.Max(1, frame.Cells.Count(c => c.Subframe == part.Subframe));
            plp.TimeBudget = _mode.PlpDecodeShare > 0 ? TimeSpan.FromSeconds(airSeconds * _mode.PlpDecodeShare / sharing) : null;
            foreach (var block in plp.Push(part.Plp, part.Cells, continuous))
            {
                if (block?.Packet is not { } packet)
                {
                    lls.Gap();
                    continue;
                }

                foreach (var reception in lls.Push(packet))
                {
                    ReportLls(id, reception, info.Time);
                }

                foreach (var datagram in _datagrams)
                {
                    foreach (var sls in _sls.Push(datagram))
                    {
                        ReportSls(id, sls, info.Time);
                    }

                    foreach (var sls in _mmt.Push(datagram))
                    {
                        ReportMmt(id, sls, info.Time);
                    }

                    if (_mmt.OtherVersionPackets > 0 && !_mmtVersionReported)
                    {
                        _mmtVersionReported = true;
                        _context.Emit(new DecoderStatus(Atsc3DecoderMode.ModeId, info.Time, _context.FrequencyHz, _context.Source,
                            "ATSC 3.0 MMTP packets with a header version other than 0 are not read (ARIB STD-B60 gives version 0 only)"));
                    }
                }

                _datagrams.Clear();
            }

            if (lls.LinkMapping != mapping)
            {
                UpdateSlsPlps();
            }

            if (plp.Problem is { } problem && problem != _frameProblem)
            {
                _frameProblem = problem;
                _context.Emit(new DecoderStatus(Atsc3DecoderMode.ModeId, info.Time, _context.FrequencyHz, _context.Source,
                    $"ATSC 3.0 PLP {id} not decoded: {problem}"));
            }
        }

        if (frame.Finished)
        {
            _frameInfo.Remove(frame.Decoder);
            _previousFrameOk = !frame.Lost;
            if (frame.Lost)
            {
                _currentFrame = null;
            }
        }
    }

    /// <summary>The PLPs the LMTs map the SLS sessions (ROUTE and MMTP) of the SLT to.</summary>
    private void UpdateSlsPlps()
    {
        var sessions = _sls.Sessions.Concat(_mmt.Sessions).ToHashSet();
        _slsPlps.Clear();
        foreach (var lls in _lls.Values)
        {
            if (lls.LinkMapping is not { } lmt)
            {
                continue;
            }

            foreach (var m in lmt.Mappings)
            {
                if (sessions.Contains((m.Destination.ToString(), m.DestinationPort)))
                {
                    _slsPlps.Add(m.PlpId);
                }
            }
        }
    }

    private void Slt(ServiceListTable slt, DateTimeOffset at)
    {
        _sls.Services(slt);
        _mmt.Services(slt);
        UpdateSlsPlps();
    }

    private void ReportMmt(int plp, MmtSlsReception reception, DateTimeOffset at)
    {
        if (!_context.IsProbe)
        {
            _mode.Raise(new Atsc3MmtSlsReception(at, _context.FrequencyHz, plp, reception));
        }

        int key = reception.Service.ServiceId;
        if (!reception.Changed && _mmtReported.TryGetValue(key, out var last) && at - last < _mode.ReportInterval)
        {
            return;
        }

        _mmtReported[key] = at;
        _context.Emit(MmtSlsReceiver.ToMessage(reception, at, _context.FrequencyHz, _context.Source));
    }

    private void ReportSls(int plp, SlsReception reception, DateTimeOffset at)
    {
        if (!_context.IsProbe)
        {
            _mode.Raise(new Atsc3SlsReception(at, _context.FrequencyHz, plp, reception));
        }

        int key = reception.Service.ServiceId;
        if (!reception.Changed && _slsReported.TryGetValue(key, out var last) && last.Toi == reception.Package.Toi && at - last.At < _mode.ReportInterval)
        {
            return;
        }

        _slsReported[key] = (reception.Package.Toi, at);
        _context.Emit(SlsReceiver.ToMessage(reception, at, _context.FrequencyHz, _context.Source));
    }

    private void ReportLls(int plp, LlsReception reception, DateTimeOffset at)
    {
        foreach (var t in reception.Table.TableId == LlsTable.SignedMultiTableId ? reception.Table.Inner : [reception.Table])
        {
            if (t.Slt is { } slt)
            {
                Slt(slt, at);
            }
        }

        if (!_context.IsProbe)
        {
            _mode.Raise(new Atsc3LlsReception(at, _context.FrequencyHz, plp, reception));
        }

        var table = reception.Table;
        var key = (plp, table.TableId, table.GroupId);
        if (!reception.Changed && _llsReported.TryGetValue(key, out var last) && last.Version == table.Version && at - last.At < _mode.ReportInterval)
        {
            return;
        }

        _llsReported[key] = (table.Version, at);
        _context.Emit(LlsReceiver.ToMessage(table, at, _context.FrequencyHz, _context.Source));
    }

    private void Report(BootstrapDetection d, DateTimeOffset at)
    {
        _found++;
        _snrDb = d.SnrDb;
        TimeSpan? period = _last is not null && _last.Info.Version == d.Info.Version ? at - _lastTime : null;
        if (period > TimeSpan.FromSeconds(6))
        {
            period = null;
        }

        _last = d;
        _lastTime = at;
        if (!_synced)
        {
            _synced = true;
            _context.Emit(new DecoderStatus(Atsc3DecoderMode.ModeId, at, _context.FrequencyHz, _context.Source,
                $"ATSC 3.0 bootstrap {d.Info.Version} found, {d.FrequencyOffsetHz:+0;-0} Hz, SNR {d.SnrDb:0} dB"));
        }

        if (!_context.IsProbe)
        {
            _mode.Raise(new Atsc3Reception(at, _context.FrequencyHz, d));
        }

        _sinceReport++;
        if (_reported is not null && _reported == d.Info && at - _reportedAt < _mode.ReportInterval)
        {
            return;
        }

        _context.Emit(Atsc3DecoderMode.ToMessage(d, at, _context.FrequencyHz, _context.Source, _sinceReport, period));
        _reported = d.Info;
        _reportedAt = at;
        _sinceReport = 0;
    }

    private void ReportL1(BootstrapDetection d, PreambleDecode l1, DateTimeOffset at)
    {
        if (!_context.IsProbe)
        {
            _mode.Raise(new Atsc3L1Reception(at, _context.FrequencyHz, d, l1));
        }

        var signature = PreambleReceiver.Signature(l1);
        if (signature == _l1Reported && at - _l1ReportedAt < _mode.ReportInterval)
        {
            return;
        }

        _context.Emit(PreambleReceiver.ToMessage(l1, d.Info, at, _context.FrequencyHz, _context.Source));
        _l1Reported = signature;
        _l1ReportedAt = at;
    }

    /// <summary>The fraction up/down nearest <paramref name="ratio"/>, denominator at most 1000.</summary>
    internal static (int Up, int Down) Ratio(double ratio)
    {
        var best = (Up: 1, Down: 1, Error: double.MaxValue);
        for (var down = 1; down <= 1000; down++)
        {
            var up = (int)Math.Round(ratio * down);
            var error = Math.Abs(((double)up / down) - ratio);
            if (up >= 1 && error < best.Error - 1e-12)
            {
                best = (up, down, error);
                if (error < ratio * 1e-9)
                {
                    break;
                }
            }
        }

        return (best.Up, best.Down);
    }

    public void Dispose()
    {
    }
}
