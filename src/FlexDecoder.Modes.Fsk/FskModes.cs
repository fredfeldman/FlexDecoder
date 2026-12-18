using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk.Dsc;
using FlexDecoder.Modes.Fsk.Navtex;
using FlexDecoder.Modes.Fsk.Rtty;
using FlexDecoder.Modes.Fsk.Sitor;

namespace FlexDecoder.Modes.Fsk;

/// <summary>A NAVTEX message with where it was heard.</summary>
/// <param name="Sender">The listed transmitter nearest the receiver with the message's B1 letter on
/// this frequency; null when the receiver's position is not set or none is listed.</param>
public sealed record NavtexReception(DateTimeOffset Time, double FrequencyKhz, string Source, NavtexMessage Message, NavtexStationMatch? Sender = null);

/// <summary>A DSC call with where it was heard.</summary>
/// <param name="Vhf">Heard on VHF (channel 70) rather than MF/HF.</param>
/// <param name="SnrDb">Carrier over noise, where the receiver measures it (VHF).</param>
public sealed record DscReception(DateTimeOffset Time, double FrequencyKhz, string Source, DscCall Call, bool Vhf = false, double? SnrDb = null);

/// <summary>NAVTEX (SITOR-B, 100 Bd, 170 Hz shift) on the NAVTEX frequencies in settings.</summary>
public sealed class NavtexDecoderMode(ISettingsService settings) : IAutoChannelMode
{
    public const string ModeId = "navtex";

    public string Id => ModeId;

    public string DisplayName => "NAVTEX";

    public ModeCategory Category => ModeCategory.Maritime;

    public string Description => "Maritime safety information: navigational and weather warnings, SITOR-B at 100 Bd on 518, 490 and 4209.5 kHz.";

    /// <summary>The published frequency is the centre between the tones.</summary>
    public ChannelSpec Channel { get; } = new(0, 300, 2000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings.Current.Navtex.Enabled ? [.. settings.Current.Navtex.FrequenciesKhz.Distinct().Order().Select(k => k * 1e3)] : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread for every message, complete or not.</summary>
    public event EventHandler<NavtexReception>? MessageDecoded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new NavtexChannelDecoder(this, context);

    internal void Report(ChannelContext context, NavtexMessage message)
    {
        var reception = new NavtexReception(message.Time, context.FrequencyHz / 1e3, context.Source, message, SenderOf(message.Station, context.FrequencyHz / 1e3));
        context.Emit(ToMessage(reception));
        MessageDecoded?.Invoke(this, reception);
    }

    /// <summary>The listed transmitter a B1 letter heard on <paramref name="khz"/> is, from the receiver's position.</summary>
    public NavtexStationMatch? SenderOf(char station, double khz) =>
        settings.Current.Receiver is { Latitude: { } lat, Longitude: { } lon } && char.IsAsciiLetter(station)
            ? NavtexStations.Nearest(station, khz, lat, lon)
            : null;

    public static DecodedMessage ToMessage(NavtexReception r)
    {
        var m = r.Message;
        var first = m.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        var summary = $"{m.Id} {m.SubjectName}{(m.Complete ? "" : " (incomplete)")}: {first}";
        KeyValuePair<string, string>[] fields =
        [
            new("Station", r.Sender is { } sender ? $"{m.Station}: {sender.Label}" : m.Station.ToString()),
            new("Subject", $"{m.Subject} {m.SubjectName}"),
            new("Serial", m.Serial.ToString("00", CultureInfo.InvariantCulture)),
            new("Errors", $"{m.Errors} of {m.Characters} characters ({m.CharacterErrorRate:P1})"),
            new("Complete", m.Complete ? "yes" : "no: signal lost before NNNN"),
        ];
        return new DecodedMessage(ModeId, r.Time, r.FrequencyKhz * 1e3, r.Source, summary, fields, m.Text);
    }
}

internal sealed class NavtexChannelDecoder(NavtexDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    /// <summary>A message is given up after this long without a character.</summary>
    private const double SilenceSeconds = 60;

    private readonly SyncFskReceiver _receiver = new(context.SampleRate);
    private readonly SitorBReceiver _sitor = new();
    private readonly SitorTextDecoder _text = new();
    private readonly NavtexAssembler _assembler = new();
    private readonly List<FskSymbol> _symbols = [];
    private readonly List<SitorCharacter> _chars = [];
    private DateTimeOffset? _origin;
    private long _lastCharSample;
    private long _messages;
    private long _complete;

    public ChannelDecoderStats Stats => new(_receiver.ToneDb, _sitor.Locked, Interlocked.Read(ref _messages), Interlocked.Read(ref _complete));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _symbols.Clear();
        _chars.Clear();
        _receiver.Process(iq, _symbols);
        _sitor.Add(_symbols, _chars);
        foreach (var c in _chars)
        {
            _lastCharSample = c.Sample;
            if (_text.Decode(c) is { } ch && _assembler.Add(ch, At(c.Sample)) is { } message)
            {
                Report(message);
            }
        }

        if (_assembler.InMessage && _receiver.Samples - _lastCharSample > SilenceSeconds * context.SampleRate
            && _assembler.Lost() is { } lost)
        {
            Report(lost);
        }
    }

    public void Flush()
    {
        if (_assembler.Lost() is { } lost)
        {
            Report(lost);
        }

        _sitor.Reset();
        _text.Reset();
        _origin = null;
    }

    private DateTimeOffset At(long sample) => _origin!.Value + TimeSpan.FromSeconds(sample / context.SampleRate);

    private void Report(NavtexMessage message)
    {
        Interlocked.Increment(ref _messages);
        if (message.Complete)
        {
            Interlocked.Increment(ref _complete);
        }

        mode.Report(context, message);
    }

    public void Dispose()
    {
    }
}

/// <summary>MF/HF DSC (ITU-R M.493, 100 Bd, 170 Hz shift) on the DSC frequencies in settings.</summary>
public sealed class DscDecoderMode(ISettingsService settings) : IAutoChannelMode
{
    public const string ModeId = "dsc";

    public string Id => ModeId;

    public string DisplayName => "DSC";

    public ModeCategory Category => ModeCategory.Maritime;

    public string Description => "Digital Selective Calling (ITU-R M.493): distress alerts, safety and routine calls between ships and coast stations, MF/HF.";

    public ChannelSpec Channel { get; } = new(0, 300, 2000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings.Current.Dsc.Enabled ? [.. settings.Current.Dsc.FrequenciesKhz.Distinct().Order().Select(k => k * 1e3)] : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread for every call.</summary>
    public event EventHandler<DscReception>? CallDecoded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new DscChannelDecoder(this, context);

    internal void Report(ChannelContext context, DateTimeOffset time, DscCall call)
    {
        var reception = new DscReception(time, context.FrequencyHz / 1e3, context.Source, call);
        context.Emit(ToMessage(reception));
        CallDecoded?.Invoke(this, reception);
    }

    public static DecodedMessage ToMessage(DscReception r)
    {
        var c = r.Call;
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Format", $"{c.Format} {c.FormatName}"),
        };
        void Add(string key, string? value)
        {
            if (value is not null)
            {
                fields.Add(new(key, value));
            }
        }

        Add("Category", c.Category is { } cat ? $"{cat} {DscNames.Category(cat)}" : null);
        Add("From", c.From is null ? null : DscCall.Station(c.From));
        Add("To", c.To is null ? null : c.Format == 102 ? c.To : DscCall.Station(c.To));
        Add("Telecommand 1", c.Telecommand1 is { } t1 ? $"{t1} {DscNames.Telecommand1(t1)}" : null);
        Add("Telecommand 2", c.Telecommand2?.ToString(CultureInfo.InvariantCulture));
        Add("Distress ID", c.DistressId is null ? null : DscCall.Station(c.DistressId));
        Add("Nature", c.Nature is { } n ? $"{n} {DscNames.Nature(n)}" : null);
        Add("Position", c.Position?.ToString());
        Add("Time", c.Time is null ? null : c.Time + " UTC");
        Add("Subsequent", c.SubsequentComms is { } sc ? $"{sc} {DscNames.Telecommand1(sc)}" : null);
        Add("Frequencies", c.Frequencies);
        Add("End", $"{c.Eos} {DscNames.Eos(c.Eos)}");
        Add("Check", !c.EccOk ? $"ECC failed, {c.Errors} symbol errors" : c.Corrected > 0 ? $"ECC good after recovering {c.Corrected} symbol" : "ECC good");

        var raw = string.Join(" ", c.Symbols.Select(v => v < 0 ? "??" : v.ToString("000", CultureInfo.InvariantCulture)));
        return new DecodedMessage(r.Vhf ? VhfDscDecoderMode.ModeId : ModeId, r.Time, r.FrequencyKhz * 1e3, r.Source, c.Summary, fields, raw, r.SnrDb);
    }
}

internal sealed class DscChannelDecoder(DscDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    private readonly SyncFskReceiver _receiver = new(context.SampleRate);
    private readonly DscReceiver _dsc = new();
    private readonly List<FskSymbol> _symbols = [];
    private readonly List<DscFrame> _frames = [];
    private DateTimeOffset? _origin;
    private long _decoded;

    public ChannelDecoderStats Stats => new(_receiver.ToneDb, _dsc.InMessage, _dsc.Found, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _symbols.Clear();
        _frames.Clear();
        _receiver.Process(iq, _symbols);
        _dsc.Add(_symbols, _frames);
        foreach (var frame in _frames)
        {
            if (DscParser.Parse(frame) is { } call)
            {
                Interlocked.Increment(ref _decoded);
                mode.Report(context, _origin.Value + TimeSpan.FromSeconds(frame.Sample / context.SampleRate), call);
            }
        }
    }

    public void Flush()
    {
        _dsc.Reset();
        _origin = null;
    }

    public void Dispose()
    {
    }
}

/// <summary>RTTY: ITA2 at 45–100 Bd, any common shift; speed, shift and polarity are found.</summary>
public sealed class RttyDecoderMode : IDecoderMode
{
    public const string ModeId = "rtty";

    public string Id => ModeId;

    public string DisplayName => "RTTY";

    public ModeCategory Category => ModeCategory.Utility;

    public string Description => "FSK radioteletype, every common variant: 45.45–200 Bd, 85–1000 Hz shift, ITA2 (Baudot) or ASCII, normal or inverted; all found automatically.";

    /// <summary>The channel frequency is the signal centre; up to 1000 Hz shift at 200 Bd fits.</summary>
    public ChannelSpec Channel { get; } = new(0, 1000, 4000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new RttyChannelDecoder(context);
}

internal sealed class RttyChannelDecoder(ChannelContext context) : IChannelDecoder
{
    private const int MaxLine = 100;
    private const double IdleSeconds = 4;

    private readonly RttyReceiver _receiver = new(context.SampleRate);
    private readonly RttyTextDecoder _text = new();
    private readonly List<RttyCode> _codes = [];
    private readonly StringBuilder _line = new();
    private DateTimeOffset? _origin;
    private long _sample;
    private long _lineStart;
    private long _lastChar;
    private long _lines;

    public ChannelDecoderStats Stats => new(_receiver.ToneDb, _receiver.Settings is not null, Interlocked.Read(ref _lines), Interlocked.Read(ref _lines));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _codes.Clear();
        _receiver.Process(iq, _codes);
        _sample += iq.Length / 2;
        foreach (var code in _codes)
        {
            if (_text.Decode(code) is not { } ch)
            {
                continue;
            }

            if (_line.Length == 0)
            {
                _lineStart = code.Sample;
            }

            _lastChar = code.Sample;
            if (ch == '\n')
            {
                EndLine();
            }
            else if (ch != '\r')
            {
                _line.Append(ch);
                if (_line.Length >= MaxLine)
                {
                    EndLine();
                }
            }
        }

        if (_line.Length > 0 && _sample - _lastChar > IdleSeconds * context.SampleRate)
        {
            EndLine();
        }
    }

    public void Flush()
    {
        EndLine();
        _receiver.Reset();
        _text.Reset();
        _origin = null;
        _sample = 0;
    }

    private void EndLine()
    {
        var text = _line.ToString().Trim();
        _line.Clear();
        if (_origin is null || text.Count(char.IsAsciiLetterOrDigit) < 3)
        {
            return;
        }

        Interlocked.Increment(ref _lines);
        var s = _receiver.Settings;
        var fields = s is null
            ? []
            : new KeyValuePair<string, string>[]
            {
                new("Speed", $"{s.Baud:0.##} Bd"),
                new("Shift", $"{s.ShiftHz:0} Hz{(s.Inverted ? ", inverted" : "")}"),
                new("Code", s.Code),
                new("Centre", $"{s.CentreHz:+0;-0} Hz"),
            };
        context.Emit(new DecodedMessage(RttyDecoderMode.ModeId, _origin.Value + TimeSpan.FromSeconds(_lineStart / context.SampleRate),
            context.FrequencyHz, context.Source, text, fields, text, _receiver.ToneDb));
    }

    public void Dispose()
    {
    }
}
