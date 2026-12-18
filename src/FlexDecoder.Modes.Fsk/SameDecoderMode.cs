using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.Fsk.Same;

namespace FlexDecoder.Modes.Fsk;

/// <summary>
/// NOAA Weather Radio SAME alerts (47 CFR 11.31) on the seven NWR channels, 162.400–162.550 MHz:
/// the header of every warning, watch, statement and test, voted over its three copies, with the
/// event, originator, areas, when it was issued and how long it is valid; and the end of message.
/// The published frequency is the FM carrier; the channel keeps ±12 kHz at 48 kHz, so that the
/// receiver can read the noise beside the always-on carrier. With settings and
/// the frequency database it brings its own channels: every "same" frequency in the database that a
/// stream covers, while <see cref="SameSettings.Enabled"/> is on.
/// </summary>
public sealed class SameDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "same";

    public string Id => ModeId;

    public string DisplayName => "NOAA Weather Radio SAME";

    public ModeCategory Category => ModeCategory.Weather;

    public string Description => "Specific Area Message Encoding on NOAA Weather Radio (162.400–162.550 MHz): weather and civil alerts with event, areas and valid time, 520.83 bit/s AFSK on FM.";

    public ChannelSpec Channel { get; } = new(0, 12_000, 48_000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Same.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread for every alert and end of message heard on a live channel.</summary>
    public event EventHandler<SameReception>? AlertDecoded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new SameChannelDecoder(this, context);

    internal void Report(ChannelContext context, DateTimeOffset time, SameEvent e)
    {
        var reception = new SameReception(time, context.FrequencyHz, e);
        context.Emit(ToMessage(reception, context.Source));
        if (!context.IsProbe)
        {
            AlertDecoded?.Invoke(this, reception);
        }
    }

    /// <summary>The message the channel list shows.</summary>
    public static DecodedMessage ToMessage(SameReception r, string source)
    {
        var e = r.Event;
        var snr = e.SnrDb is { } s ? Math.Round(s, 1) : (double?)null;
        if (e.Header is not { } h)
        {
            return new DecodedMessage(ModeId, r.Time, r.FrequencyHz, source, "End of message",
                [new("Type", "End of message (NNNN)"), new("Copies", Copies(e))], "NNNN", snr);
        }

        var issued = h.Issued(r.Time);
        var expires = issued + h.Purge;
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Event", $"{h.EventName} ({h.Event})"),
            new("Originator", $"{h.OriginatorName} ({h.Originator})"),
            new("Areas", string.Join("; ", h.Locations.Select(l => $"{l.Describe()} [{l.Code}]"))),
            new("Issued", issued.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
            new("Valid for", Duration(h.Purge)),
            new("Expires", expires.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
            new("Station", h.Station),
            new("Copies", Copies(e)),
        };
        if (e.Corrected > 0)
        {
            fields.Add(new("Corrected", e.Corrected.ToString(CultureInfo.InvariantCulture) + " character(s), by vote"));
        }

        fields.Add(new("Header", h.Text));
        var states = h.Locations.Select(l => SameCodes.StateName(l.State)).Distinct().ToList();
        var where = h.Locations.Count == 1 ? h.Locations[0].Describe()
            : $"{h.Locations.Count} areas in {string.Join(", ", states)}";
        var summary = $"{h.EventName} ({h.Event}), {where}, until {expires:HH:mm} UTC, {h.Station.Trim()}";
        var details = new StringBuilder()
            .AppendLine($"{h.EventName} ({h.Event}) from {h.OriginatorName} ({h.Originator}), station {h.Station}")
            .AppendLine($"Issued {issued:yyyy-MM-dd HH:mm} UTC, valid for {Duration(h.Purge)}, until {expires:yyyy-MM-dd HH:mm} UTC")
            .AppendJoin(Environment.NewLine, h.Locations.Select(l => $"  {l.Code}  {l.Describe()}"))
            .AppendLine()
            .Append(h.Text)
            .ToString();
        return new DecodedMessage(ModeId, r.Time, r.FrequencyHz, source, summary, fields, details, snr);
    }

    private static string Copies(SameEvent e) => $"{e.Bursts} of 3";

    private static string Duration(TimeSpan t) =>
        t.TotalMinutes < 60 ? $"{t.Minutes} min" : t.Minutes == 0 ? $"{(int)t.TotalHours} h" : $"{(int)t.TotalHours} h {t.Minutes} min";
}

/// <summary>One alert or end of message heard: when, on which frequency, and what.</summary>
public sealed record SameReception(DateTimeOffset Time, double FrequencyHz, SameEvent Event);

internal sealed class SameChannelDecoder(SameDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    private readonly SameReceiver _receiver = new(context.SampleRate);
    private readonly List<SameEvent> _events = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;

    public ChannelDecoderStats Stats => new(_receiver.SnrDb, _receiver.InMessage, _receiver.Bursts, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _events.Clear();
        _receiver.Process(iq, _events);
        Report();
    }

    public void Flush()
    {
        _events.Clear();
        _receiver.Flush(_events);
        Report();
        _origin = null;
    }

    private void Report()
    {
        foreach (var e in _events)
        {
            if (_origin is { } origin)
            {
                Interlocked.Increment(ref _decoded);
                mode.Report(context, origin + TimeSpan.FromSeconds((e.StartSample - _offset) / context.SampleRate), e);
            }
        }
    }

    public void Dispose()
    {
    }
}
