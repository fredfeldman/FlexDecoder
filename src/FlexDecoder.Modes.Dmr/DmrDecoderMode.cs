using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Trunking;

namespace FlexDecoder.Modes.Dmr;

/// <summary>
/// DMR (ETSI TS 102 361): 4FSK at 4 800 symbols/s on 12.5 kHz FM channels, two TDMA slots.
/// Reports each call (slot, colour code, source and destination, group or private, emergency,
/// priority, privacy flag, duration, talker alias, position), data (short data text, UDT, IP text
/// messages), CSBKs and system parameters. Voice is never decoded (AMBE+2 is proprietary and not
/// included) and nothing encrypted is ever decrypted: privacy is only shown as a flag.
/// <para>
/// With settings and the frequency database it brings its own channels: every "dmr" frequency in
/// the database a stream covers, while <see cref="DmrSettings.Enabled"/> is on (off by default:
/// land mobile traffic carries personal data). On a Tier III control channel it feeds the
/// <see cref="TrunkTracker"/> and, with <see cref="DmrSettings.FollowTrafficChannels"/>, adds each
/// granted traffic channel with a known frequency to its channels for the call.
/// </para>
/// </summary>
public sealed class DmrDecoderMode : IAutoChannelMode, ITrunkingMode
{
    public const string ModeId = "dmr";

    private readonly ISettingsService? _settings;
    private readonly IFrequencyDatabase? _frequencies;

    public DmrDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null, TrunkTracker? tracker = null)
    {
        _settings = settings;
        _frequencies = frequencies;
        Tracker = tracker ?? new TrunkTracker();
        Plan = new DmrChannelPlan(settings?.Current.Dmr.ChannelPlan);
        Trunking = new DmrTrunkInterpreter(Tracker, Plan);
        Tracker.TrafficChannelsChanged += (_, _) =>
        {
            if (Following)
            {
                // Raised from a decoder's thread; the engine rebuilds its channels on its own.
                Dispatch(() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty));
            }
        };
    }

    public string Id => ModeId;

    public string DisplayName => "DMR (land mobile)";

    public ModeCategory Category => ModeCategory.Utility;

    public string Description => "DMR (ETSI TS 102 361) land mobile radio: calls with their IDs, talkgroups, flags and talker alias, short data and text, CSBKs, and Tier III trunking. No voice; nothing encrypted is decrypted.";

    /// <summary>Carrier = published frequency; ±7 kHz at 24 kHz.</summary>
    public ChannelSpec Channel { get; } = new(0, 7_000, 24_000);

    public string TrunkProtocol => DmrTrunk.Protocol;

    public TrunkTracker Tracker { get; }

    public DmrChannelPlan Plan { get; }

    internal DmrTrunkInterpreter Trunking { get; }

    /// <summary>Where a followed channel's change is raised: the thread pool, off the decoder's thread. Tests run it inline.</summary>
    internal Action<Action> Dispatch { get; init; } = static raise => ThreadPool.QueueUserWorkItem(_ => raise());

    private bool Following => _settings?.Current.Dmr is { Enabled: true, FollowTrafficChannels: true };

    public IChannelDecoder CreateDecoder(ChannelContext context) => new DmrChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies
    {
        get
        {
            if (_settings?.Current.Dmr.Enabled != true)
            {
                return [];
            }

            var listed = _frequencies?.AutoChannels(ModeId, _settings.Current) ?? [];
            var traffic = Following ? Tracker.TrafficFrequencies : [];
            return [.. listed.Concat(traffic).Distinct().Order()];
        }
    }

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the settings change, so the engine takes up or drops the channels and the channel plan is read again.</summary>
    public void ReloadChannels()
    {
        Plan.Load(_settings?.Current.Dmr.ChannelPlan);
        AutoChannelsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised for every activity shown (not repeats, not trial decodes), from the decoder's thread.</summary>
    public event EventHandler<DmrReception>? ActivityDecoded;

    internal void Raise(DmrReception reception) => ActivityDecoded?.Invoke(this, reception);

    /// <summary>The message the channel list shows.</summary>
    public static DecodedMessage ToMessage(DmrActivity a, DateTimeOffset time, double frequencyHz, string source, double sampleRate, TrunkCall? trunk = null)
    {
        var fields = new List<KeyValuePair<string, string>>();
        void Add(string k, string? v)
        {
            if (!string.IsNullOrEmpty(v))
            {
                fields.Add(new(k, v));
            }
        }

        Add("Slot", a.Slot?.ToString(CultureInfo.InvariantCulture));
        Add("Colour code", a.ColourCode?.ToString(CultureInfo.InvariantCulture));
        Add("Kind", a.Type);
        Add("From", a.Source is { } s ? Dmr.Address(s) : null);
        Add("To", a.Destination is { } d ? (a.Group == true ? "talkgroup " : a.Group == false ? "radio " : "") + Dmr.Address(d) : null);
        if (a.Kind == DmrActivityKind.VoiceCall)
        {
            var seconds = ((a.EndSample - a.StartSample) / sampleRate) + 0.03;
            Add("Duration", seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            Add("Ended", a.Terminated ? "terminator" : "signal lost");
            if (a.LateEntry)
            {
                Add("Joined", "late (no voice header heard)");
            }
        }

        var flags = Flags(a);
        Add("Flags", flags.Length > 0 ? flags : null);
        Add("Talker alias", a.TalkerAlias);
        if (a.Position is { } pos)
        {
            Add("Position", $"{pos.Latitude.ToString("0.00000", CultureInfo.InvariantCulture)}, {pos.Longitude.ToString("0.00000", CultureInfo.InvariantCulture)}");
        }

        foreach (var f in a.Fields)
        {
            fields.Add(f);
        }

        if (trunk is not null)
        {
            Add("System", $"{trunk.Protocol} {trunk.SystemId}");
            Add("Granted", $"{(trunk.Group ? "talkgroup" : "radio")} {Dmr.Address(trunk.Target)} from {Dmr.Address(trunk.Source)} on {trunk.Channel}");
        }

        Add("Origin", a.FromBaseStation ? "repeater/base station" : "radio (direct or inbound)");
        return new DecodedMessage(ModeId, time, frequencyHz, source, Summary(a, sampleRate, trunk), fields, string.Join(Environment.NewLine, a.Raw), a.SnrDb);
    }

    private static string Flags(DmrActivity a)
    {
        var f = new List<string>();
        if (a.Emergency)
        {
            f.Add("EMERGENCY");
        }

        if (a.Privacy)
        {
            f.Add("encrypted");
        }

        if (a.Priority > 0)
        {
            f.Add("priority " + a.Priority.ToString(CultureInfo.InvariantCulture));
        }

        if (a.Broadcast)
        {
            f.Add("broadcast");
        }

        if (a.OpenVoiceCallMode)
        {
            f.Add("open voice call mode");
        }

        return string.Join(", ", f);
    }

    private static string Summary(DmrActivity a, double sampleRate, TrunkCall? trunk)
    {
        var sb = new StringBuilder();
        sb.Append(a.Slot is { } slot ? $"TS{slot} " : "");
        sb.Append(a.ColourCode is { } cc ? $"CC{cc} " : "");
        switch (a.Kind)
        {
            case DmrActivityKind.VoiceCall:
                sb.Append(a.Type);
                if (a.Source is { } src)
                {
                    sb.Append(' ').Append(Dmr.Address(src));
                }

                if (a.Destination is { } dst)
                {
                    sb.Append(" → ").Append(a.Group == true ? "TG " : "").Append(Dmr.Address(dst));
                }

                sb.Append(' ').Append((((a.EndSample - a.StartSample) / sampleRate) + 0.03).ToString("0.0", CultureInfo.InvariantCulture)).Append(" s");
                break;
            case DmrActivityKind.Data:
                sb.Append(a.Type);
                if (a.Source is { } ds)
                {
                    sb.Append(' ').Append(Dmr.Address(ds));
                }

                if (a.Destination is { } dd)
                {
                    sb.Append(" → ").Append(a.Group == true ? "TG " : "").Append(Dmr.Address(dd));
                }

                if (a.Text is { Length: > 0 } text)
                {
                    sb.Append(": ").Append(text.ReplaceLineEndings(" ⏎ "));
                }
                else if (a.CrcOk == false)
                {
                    sb.Append(" (CRC failed)");
                }

                break;
            case DmrActivityKind.Csbk:
                sb.Append(a.Type);
                if (a.Fields.FirstOrDefault(f => f.Key is "Channel" or "System" or "Announcement") is { Key: not null } first)
                {
                    sb.Append(": ").Append(first.Value);
                }

                if (a.Destination is { } cd)
                {
                    sb.Append(", ").Append(a.Group == true ? "TG " : "to ").Append(Dmr.Address(cd));
                }

                if (a.Source is { } cs)
                {
                    sb.Append(" from ").Append(Dmr.Address(cs));
                }

                break;
            default:
                sb.Append(a.ShortLc?.Describe() ?? a.Type);
                break;
        }

        var flags = Flags(a);
        if (flags.Length > 0)
        {
            sb.Append(" [").Append(flags).Append(']');
        }

        if (a.TalkerAlias is { Length: > 0 } alias)
        {
            sb.Append(" \"").Append(alias).Append('"');
        }

        if (trunk is not null)
        {
            sb.Append(" (").Append(trunk.SystemId).Append(')');
        }

        return sb.ToString();
    }
}

/// <summary>One activity shown: when, where, and what.</summary>
public sealed record DmrReception(DateTimeOffset Time, double FrequencyHz, DmrActivity Activity, TrunkCall? Trunk, DecodedMessage Message);

internal sealed class DmrChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly DmrDecoderMode? _mode;
    private readonly DmrReceiver _receiver;
    private readonly List<DmrActivity> _found = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _shown;
    private long _heard;

    public DmrChannelDecoder(ChannelContext context, DmrDecoderMode? mode = null)
    {
        _context = context;
        _mode = mode;
        _receiver = new DmrReceiver(context.SampleRate);
    }

    public ChannelDecoderStats Stats => new(_receiver.SnrDb, _receiver.Synced, Interlocked.Read(ref _heard), Interlocked.Read(ref _shown));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _found.Clear();
        _receiver.Process(iq, _found);
        Report();
    }

    public void Flush()
    {
        _found.Clear();
        _receiver.Flush(_found);
        Report();
        _origin = null;
    }

    private void Report()
    {
        if (_origin is not { } origin)
        {
            return;
        }

        foreach (var a in _found)
        {
            Interlocked.Increment(ref _heard);
            var at = origin + TimeSpan.FromSeconds((a.StartSample - _offset) / _context.SampleRate);
            var end = origin + TimeSpan.FromSeconds((a.EndSample - _offset) / _context.SampleRate);
            TrunkCall? trunk = null;
            if (!_context.IsProbe && _mode is not null)
            {
                trunk = _mode.Trunking.Handle(a, _context.FrequencyHz, end);
            }

            // Control channels repeat themselves many times a second; preambles only announce what follows.
            if (a.Repeat || a.Csbk is { IsPreamble: true })
            {
                continue;
            }

            Interlocked.Increment(ref _shown);
            var message = DmrDecoderMode.ToMessage(a, at, _context.FrequencyHz, _context.Source, _context.SampleRate, trunk);
            _context.Emit(message);
            if (!_context.IsProbe && _mode is not null)
            {
                _mode.Raise(new DmrReception(at, _context.FrequencyHz, a, trunk, message));
            }
        }
    }

    public void Dispose()
    {
    }
}
