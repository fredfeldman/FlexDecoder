using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.AcarsVhf;

/// <summary>
/// Plain-old VHF ACARS (131.550 MHz worldwide, 131.725/131.525/131.825 in Europe, 129.125,
/// 130.025, 130.450 … in North America): 2400 bit/s MSK on AM. The published frequency is the
/// carrier; the channel keeps ±8 kHz at 24 kHz. Messages sent in several blocks are joined, across
/// channels, and each aircraft is reported to the tracker. VHF ACARS carries no ICAO address, so
/// an aircraft is filed under the entry that already has its registration (from HFDL or VDL2), or
/// under the registration itself. With settings and the frequency database it brings its own
/// channels: every "acars-vhf" frequency in the database that a stream covers, while
/// <see cref="AcarsVhfSettings.Enabled"/> is on.
/// </summary>
public sealed class AcarsVhfDecoderMode(IAircraftTracker? tracker = null, ISettingsService? settings = null, IFrequencyDatabase? frequencies = null)
    : IAutoChannelMode
{
    public const string ModeId = "acars-vhf";

    public string Id => ModeId;

    public string DisplayName => "ACARS (VHF)";

    public ModeCategory Category => ModeCategory.Aviation;

    public string Description => "Plain-old VHF ACARS (131.550 MHz and the regional channels): 2400 bit/s MSK on AM, with ARINC 622 (ADS-C, CPDLC) and MIAM contents decoded.";

    /// <summary>Carrier = published frequency; ±8 kHz at 24 kHz.</summary>
    public ChannelSpec Channel { get; } = new(0, 8_000, 24_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new AcarsVhfChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.AcarsVhf.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Joins messages sent in several blocks, across all VHF ACARS channels. Trial decodes use one of their own.</summary>
    internal AcarsReassembler Reassembler { get; } = new();

    /// <summary>Raised for every block whose BCS checks (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<AcarsVhfReception>? MessageDecoded;

    internal void Raise(AcarsVhfReception reception) => MessageDecoded?.Invoke(this, reception);

    /// <summary>Reports the aircraft in a message heard on a live channel to the tracker.</summary>
    internal void Track(AcarsMessage message, DateTimeOffset at)
    {
        if (tracker is null || Clean(message.Tail) is not { } registration)
        {
            return;
        }

        var id = tracker.Snapshot().FirstOrDefault(a => string.Equals(a.Registration, registration, StringComparison.OrdinalIgnoreCase))?.Id ?? registration;
        tracker.Update(AircraftIn(message, at, id));
    }

    /// <summary>What a message tells about its aircraft: registration, and for downlinks the flight and any ADS-C or CPDLC position.</summary>
    public static AircraftState AircraftIn(AcarsMessage message, DateTimeOffset at, string id)
    {
        string? flight = null;
        GeoPosition? position = null;
        if (message.IsDownlink)
        {
            flight = Clean(message.FlightId);
            if (HfdlAircraftIdentities.ApplicationPosition(message, at) is { } p
                && double.IsFinite(p.Latitude) && double.IsFinite(p.Longitude)
                && Math.Abs(p.Latitude) < 90 && Math.Abs(p.Longitude) <= 180
                && (p.Latitude != 0 || p.Longitude != 0))
            {
                position = new GeoPosition(p.Latitude, p.Longitude);
            }
        }

        return new AircraftState(id, at, Clean(message.Tail), flight, position);
    }

    private static string? Clean(string? s)
    {
        var t = s?.Trim().Trim('.').Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    /// <summary>The message the channel list shows; its raw data is the details and the block in hex.</summary>
    public static DecodedMessage ToMessage(AcarsMessage a, byte[] octets, DateTimeOffset time, double frequencyHz, string source, double? snrDb, int correctedBits = 0)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Direction", a.IsDownlink ? "Downlink (aircraft)" : "Uplink (ground)"),
            new("Registration", a.Tail),
        };
        if (!string.IsNullOrWhiteSpace(a.FlightId))
        {
            fields.Add(new("Flight", a.FlightId.Trim()));
        }

        fields.Add(new("Mode", a.Mode.ToString()));
        fields.Add(new("Label", a.Label));
        fields.Add(new("Block", a.BlockId.ToString()));
        if (a.MessageNumber is { } n)
        {
            fields.Add(new("Message", n));
        }

        if (a.Blocks > 1)
        {
            fields.Add(new("Blocks", a.Blocks.ToString(CultureInfo.InvariantCulture) + (a.EarlierBlocksMissing ? ", some missing" : "")));
        }
        else if (!a.FinalBlock)
        {
            fields.Add(new("Blocks", "part, more follow"));
        }
        else if (a.EarlierBlocksMissing)
        {
            fields.Add(new("Blocks", "last only, earlier missing"));
        }

        if (correctedBits > 0)
        {
            fields.Add(new("Corrected", correctedBits.ToString(CultureInfo.InvariantCulture) + " bit(s), from parity and BCS"));
        }

        if (a.Text.Length > 0)
        {
            fields.Add(new("Text", a.Text));
        }

        var summary = (a.IsDownlink ? "Downlink " : "Uplink ") + HfdlPduFormatter.Summary(a);
        return new DecodedMessage(ModeId, time, frequencyHz, source, summary, fields, Details(a, octets), snrDb);
    }

    /// <summary>Several lines for the detail view.</summary>
    public static string Details(AcarsMessage a, byte[] octets)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"ACARS mode {a.Mode}, reg {a.Tail}, ack {Printable(a.Ack)}, label {a.Label}, block {Printable(a.BlockId)}"
            + (a.MessageNumber is { } num ? $", msg {num}" : "")
            + (a.FlightId is { } fl ? $", flight {fl.Trim()}" : "")
            + (a.FinalBlock ? "" : ", more blocks follow")
            + (a.Blocks > 1 ? $", joined from {a.Blocks} blocks" : "")
            + (a.EarlierBlocksMissing ? ", earlier blocks missing" : ""));
        foreach (var line in a.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            sb.AppendLine("  " + line);
        }

        var decoded = a.DecodeApplication() is { } app ? FlexDecoder.Modes.Acars.Arinc622Formatter.Details(app)
            : a.DecodeMiam() is { } miam ? FlexDecoder.Modes.Acars.MiamFormatter.Details(miam, a.IsDownlink)
            : null;
        if (decoded is not null)
        {
            foreach (var line in decoded.Split('\n'))
            {
                sb.AppendLine("    " + line.TrimEnd('\r'));
            }
        }

        sb.Append(Convert.ToHexString(octets));
        return sb.ToString();
    }

    private static string Printable(char c) => c is >= ' ' and < (char)0x7F ? c.ToString() : $"0x{(int)c:X2}";
}

/// <summary>One message heard: when, on which frequency, and the message (joined when it was the last of several blocks).</summary>
public sealed record AcarsVhfReception(DateTimeOffset Time, double FrequencyHz, AcarsMessage Message, double? SnrDb);

internal sealed class AcarsVhfChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly AcarsVhfDecoderMode? _mode;
    private readonly AcarsVhfReceiver _receiver;
    private readonly AcarsReassembler _reassembler;
    private readonly List<AcarsVhfBlock> _blocks = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;

    public AcarsVhfChannelDecoder(ChannelContext context, AcarsVhfDecoderMode? mode = null)
    {
        _context = context;
        _mode = mode;
        _receiver = new AcarsVhfReceiver(context.SampleRate);
        _reassembler = mode is not null && !context.IsProbe ? mode.Reassembler : new AcarsReassembler();
    }

    public ChannelDecoderStats Stats => new(_receiver.SnrDb, _receiver.Busy, _receiver.Blocks, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _blocks.Clear();
        _receiver.Process(iq, _blocks);
        Report();
    }

    public void Flush()
    {
        _blocks.Clear();
        _receiver.Flush(_blocks);
        Report();
        _origin = null;
    }

    private void Report()
    {
        foreach (var b in _blocks)
        {
            if (!b.CrcOk || _origin is not { } origin || HfdlPduParser.ParseAcars(b.Octets, downlink: false) is not { CrcOk: true } block)
            {
                continue;
            }

            Interlocked.Increment(ref _decoded);
            var at = origin + TimeSpan.FromSeconds((b.StartSample - _offset) / _context.SampleRate);
            var message = _reassembler.AddMiamFile(_reassembler.Add(block, at), at);
            var snr = b.SnrDb is { } s ? Math.Round(s, 1) : (double?)null;
            _context.Emit(AcarsVhfDecoderMode.ToMessage(message, b.Octets, at, _context.FrequencyHz, _context.Source, snr, b.CorrectedBits));
            if (!_context.IsProbe)
            {
                _mode?.Track(message, at);
                _mode?.Raise(new AcarsVhfReception(at, _context.FrequencyHz, message, snr));
            }
        }
    }

    public void Dispose()
    {
    }
}
