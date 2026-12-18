using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Vdl2;

/// <summary>
/// VDL Mode 2, the VHF aviation data link (136.700–136.975 MHz; 136.975 MHz is the common
/// signalling channel worldwide): D8PSK at 31.5 kbit/s in bursts, Reed–Solomon coded, carrying
/// AVLC frames, most of them ACARS. The published frequency is the channel centre; the channel
/// keeps ±9 kHz around it. With a tracker, every aircraft heard (as sender or addressee) is
/// reported to it under its ICAO address, as HFDL does, so one heard on both is one entry.
/// With settings and the frequency database it brings its own channels: every VDL2 frequency in
/// the database (the "vdl2" group, the 25 kHz channels of 136.700–136.975 MHz, and any bookmark
/// of that mode) that a stream covers, while <see cref="Vdl2Settings.Enabled"/> is on.
/// </summary>
/// <param name="tracker">Where aircraft go; without it none are tracked.</param>
/// <param name="settings">For the on/off switch; without it the mode brings no channels.</param>
/// <param name="frequencies">Where the VDL2 frequencies come from; without it the mode brings no channels.</param>
public sealed class Vdl2DecoderMode(IAircraftTracker? tracker = null, ISettingsService? settings = null, IFrequencyDatabase? frequencies = null)
    : IAutoChannelMode
{
    public const string ModeId = "vdl2";

    public string Id => ModeId;

    public string DisplayName => "VDL Mode 2 (VHF ACARS)";

    public ModeCategory Category => ModeCategory.Aviation;

    public string Description => "VHF Data Link Mode 2 (136.700–136.975 MHz): D8PSK bursts at 10 500 symbols/s carrying AVLC frames, with ACARS messages decoded.";

    /// <summary>Centre = published frequency; ±9 kHz at 48 kHz.</summary>
    public ChannelSpec Channel { get; } = new(0, 9_000, 48_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new Vdl2ChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Vdl2.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Joins ACARS messages sent in several blocks, across all VDL2 channels (an aircraft may
    /// move between them mid-message). Trial decodes use one of their own.
    /// </summary>
    internal AcarsReassembler Reassembler { get; } = new();

    /// <summary>
    /// What a frame tells about the aircraft in it: its ICAO address (the tracker key), and from
    /// ACARS its registration, flight (downlinks) and any ADS-C or CPDLC position. Null when no
    /// aircraft takes part.
    /// </summary>
    public static AircraftState? AircraftIn(AvlcFrame frame, DateTimeOffset at)
    {
        var aircraft = frame.Source.IsAircraft ? frame.Source : frame.Destination.IsAircraft ? frame.Destination : (Vdl2Address?)null;
        if (aircraft is not { Address: not 0 and not 0xFFFFFF } a)
        {
            return null;
        }

        string? registration = null, flight = null;
        GeoPosition? position = null;
        if (frame.Acars is { CrcOk: true } acars)
        {
            registration = Clean(acars.Tail);
            if (frame.IsDownlink)
            {
                flight = Clean(acars.FlightId);
                if (HfdlAircraftIdentities.ApplicationPosition(acars, at) is { } p
                    && double.IsFinite(p.Latitude) && double.IsFinite(p.Longitude)
                    && Math.Abs(p.Latitude) < 90 && Math.Abs(p.Longitude) <= 180
                    && (p.Latitude != 0 || p.Longitude != 0))
                {
                    position = new GeoPosition(p.Latitude, p.Longitude);
                }
            }
        }

        return new AircraftState(a.ToString(), at, registration, flight, position);
    }

    /// <summary>Reports the aircraft in a frame heard on a live channel to the tracker.</summary>
    internal void Track(AvlcFrame frame, DateTimeOffset at)
    {
        if (tracker is not null && AircraftIn(frame, at) is { } state)
        {
            tracker.Update(state);
        }
    }

    private static string? Clean(string? s)
    {
        var t = s?.Trim().Trim('.');
        return string.IsNullOrEmpty(t) ? null : t;
    }

    /// <summary>
    /// The frame with its ACARS block passed through <paramref name="reassembler"/>: a final block
    /// comes back as the whole message, and a completed MIAM file is attached.
    /// </summary>
    public static AvlcFrame Reassemble(AvlcFrame frame, AcarsReassembler reassembler, DateTimeOffset at)
    {
        if (frame.Acars is not { CrcOk: true } block)
        {
            return frame;
        }

        var result = reassembler.AddMiamFile(reassembler.Add(block, at), at);
        return ReferenceEquals(result, block) ? frame : frame with { Acars = result };
    }

    /// <summary>Raised for every AVLC frame whose FCS checks (from the decoder's thread; not for trial decodes).</summary>
    public event EventHandler<Vdl2Reception>? FrameDecoded;

    internal void Raise(Vdl2Reception reception) => FrameDecoded?.Invoke(this, reception);

    /// <summary>The frames a burst holds: error-corrected, unstuffed, FCS checked.</summary>
    public static IReadOnlyList<AvlcFrame> Frames(byte[] octets, int lengthBits, out int corrected, out int failedBlocks)
    {
        var dataOctets = (lengthBits + 7) / 8;
        var data = Vdl2Coding.Correct(octets, dataOctets, out corrected, out failedBlocks);
        var bits = Vdl2Coding.ToBits(data).AsSpan(0, lengthBits);
        var frames = new List<AvlcFrame>();
        foreach (var f in Hdlc.Frames(bits))
        {
            if (AvlcFrame.TryParse(f) is { } frame)
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    /// <summary>The message the channel list shows for a frame.</summary>
    public static DecodedMessage ToMessage(AvlcFrame frame, DateTimeOffset time, double frequencyHz, string source, double? snrDb)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("From", $"{frame.Source.TypeName} {frame.Source}"),
            new("To", $"{frame.Destination.TypeName} {frame.Destination}"),
            new("Frame", frame.ControlName),
        };
        if (frame.Acars is { } a)
        {
            fields.Add(new("Registration", a.Tail));
            if (!string.IsNullOrWhiteSpace(a.FlightId))
            {
                fields.Add(new("Flight", a.FlightId.Trim()));
            }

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

            if (a.Text.Length > 0)
            {
                fields.Add(new("Text", a.Text));
            }
        }
        else if (frame.Info.Length > 0)
        {
            fields.Add(new("Info", frame.Info.Length.ToString(CultureInfo.InvariantCulture) + " octets"));
        }

        return new DecodedMessage(ModeId, time, frequencyHz, source, frame.Summary(), fields, frame.Details(), snrDb);
    }
}

/// <summary>One AVLC frame heard: when, where, and the frame.</summary>
public sealed record Vdl2Reception(DateTimeOffset Time, double FrequencyHz, AvlcFrame Frame);

internal sealed class Vdl2ChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly Vdl2DecoderMode? _mode;
    private readonly Vdl2Receiver _receiver;
    private readonly List<Vdl2Burst> _bursts = [];
    private readonly AcarsReassembler _reassembler;
    private DateTimeOffset? _origin;
    private long _samples;
    private long _originSample;
    private long _decoded;
    private double? _snr;

    public Vdl2ChannelDecoder(ChannelContext context, Vdl2DecoderMode? mode = null)
    {
        _context = context;
        _mode = mode;
        _receiver = new Vdl2Receiver(context.SampleRate);

        // A trial decode keeps nothing shared.
        _reassembler = mode is not null && !context.IsProbe ? mode.Reassembler : new AcarsReassembler();
    }

    public ChannelDecoderStats Stats => new(_snr, _receiver.Busy, _receiver.BurstsFound, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _originSample = _samples;
        }

        _samples += iq.Length / 2;
        _bursts.Clear();
        _receiver.Process(iq, _bursts);
        foreach (var b in _bursts)
        {
            var frames = Vdl2DecoderMode.Frames(b.Octets, b.LengthBits, out _, out _);
            if (frames.Count == 0)
            {
                continue;
            }

            Interlocked.Increment(ref _decoded);
            _snr = Math.Round(b.SnrDb, 1);
            var at = _origin.Value + TimeSpan.FromSeconds((b.Sample - _originSample) / _context.SampleRate);
            foreach (var received in frames)
            {
                var f = Vdl2DecoderMode.Reassemble(received, _reassembler, at);
                _context.Emit(Vdl2DecoderMode.ToMessage(f, at, _context.FrequencyHz, _context.Source, _snr));
                if (!_context.IsProbe)
                {
                    _mode?.Track(f, at);
                    _mode?.Raise(new Vdl2Reception(at, _context.FrequencyHz, f));
                }
            }
        }
    }

    public void Flush()
    {
        _receiver.Reset();
        _origin = null;
    }

    public void Dispose()
    {
    }
}
