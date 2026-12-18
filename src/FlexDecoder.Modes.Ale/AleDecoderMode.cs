using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Ale;

/// <summary>One ALE call or sounding, with where and when it was heard.</summary>
/// <param name="Time">When its first word began.</param>
/// <param name="ChannelKhz">The channel's USB dial frequency.</param>
/// <param name="Source">The stream it came from.</param>
public sealed record AleReception(DateTimeOffset Time, double ChannelKhz, string Source, AleCall Call);

/// <summary>
/// 2G ALE (MIL-STD-188-141) as a plug-in mode. Brings the ALE scan list from settings as its
/// channels while ALE is enabled. Each channel decodes words from the 8-FSK tones and assembles
/// them into calls and soundings.
/// </summary>
public sealed class AleDecoderMode(ISettingsService settings) : IAutoChannelMode
{
    public const string ModeId = "ale";

    public string Id => ModeId;

    public string DisplayName => "ALE (2G)";

    public ModeCategory Category => ModeCategory.Utility;

    public string Description => "MIL-STD-188-141 2G automatic link establishment: calls, soundings and messages, 8-FSK at 125 baud.";

    /// <summary>The tone band (750–2500 Hz above the dial) centred, at 8 kHz: 64 samples per tone.</summary>
    public ChannelSpec Channel { get; } = new(AleSignal.BandCentreHz, AleChannelReceiver.PassbandHalfWidthHz, AleChannelReceiver.PreferredChannelRate);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings.Current.Ale.Enabled ? [.. settings.Current.Ale.ChannelsKhz.Distinct().Order().Select(k => k * 1e3)] : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread for every call or sounding.</summary>
    public event EventHandler<AleReception>? CallDecoded;

    /// <summary>Call after changing the ALE settings (enabled, channel list).</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new AleChannelDecoder(this, context);

    internal void Report(ChannelContext context, DateTimeOffset time, AleCall call)
    {
        var reception = new AleReception(time, context.FrequencyHz / 1e3, context.Source, call);
        context.Emit(ToMessage(reception));
        CallDecoded?.Invoke(this, reception);
    }

    /// <summary>"Sounding", "Sounding (busy)", "Call" or "Fragment".</summary>
    public static string KindText(AleCall call) => call.Kind switch
    {
        AleCallKind.Sounding => call.AcceptingCalls == false ? "Sounding (busy)" : "Sounding",
        AleCallKind.Call => "Call",
        _ => "Fragment",
    };

    /// <summary>The message list's view of a call: who to whom, the fields, and every word as raw.</summary>
    public static DecodedMessage ToMessage(AleReception r)
    {
        var call = r.Call;
        var kind = KindText(call);
        var summary = call.Kind switch
        {
            AleCallKind.Sounding => $"{kind} from {call.From ?? "?"}",
            AleCallKind.Call => $"Call {call.From ?? "?"} → {(call.To.Count > 0 ? string.Join(", ", call.To) : "?")}",
            _ => $"Fragment: {call.Text}",
        };
        if (call.Message is { Length: > 0 } message && call.Kind != AleCallKind.Fragment)
        {
            summary += $": {message}";
        }

        var fields = new List<KeyValuePair<string, string>> { new("Kind", kind) };
        if (call.From is not null)
        {
            fields.Add(new("From", call.From));
        }

        if (call.To.Count > 0)
        {
            fields.Add(new("To", string.Join(", ", call.To)));
        }

        if (call.Message is { Length: > 0 } text)
        {
            fields.Add(new("Message", text));
        }

        foreach (var field in call.Fields)
        {
            fields.Add(new(field.Kind, field.Text));
        }

        fields.Add(new("Words", call.Words.Count.ToString(CultureInfo.InvariantCulture)));
        fields.Add(new("Quality", $"votes ≥ {call.WorstUnanimous}/48"));
        fields.Add(new("Duration", call.Duration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture) + " s"));

        var raw = new StringBuilder();
        foreach (var word in call.Words)
        {
            raw.AppendLine(CultureInfo.InvariantCulture, $"{word}  ({word.Unanimous}/48, {word.Corrected} corrected)");
        }

        return new DecodedMessage(ModeId, r.Time, r.ChannelKhz * 1e3, r.Source, summary, fields, raw.ToString().TrimEnd());
    }
}

/// <summary>One ALE channel. Times calls by counting samples from the first block of each run.</summary>
internal sealed class AleChannelDecoder : IChannelDecoder
{
    private readonly AleDecoderMode _mode;
    private readonly ChannelContext _context;
    private AleBasebandReceiver _receiver;
    private DateTimeOffset? _origin;
    private long _words;
    private long _calls;

    /// <exception cref="NotSupportedException">The channel rate does not suit the decoder.</exception>
    public AleChannelDecoder(AleDecoderMode mode, ChannelContext context)
    {
        _mode = mode;
        _context = context;
        _receiver = new AleBasebandReceiver(context.SampleRate);
    }

    /// <summary>Found: words decoded; Decoded: calls assembled.</summary>
    public ChannelDecoderStats Stats => new(null, false, Interlocked.Read(ref _words), Interlocked.Read(ref _calls));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        var (words, calls) = _receiver.Process(iq);
        Report(words.Count, calls);
    }

    public void Flush()
    {
        if (_origin is null)
        {
            return;
        }

        var (words, calls) = _receiver.Flush();
        Report(words.Count, calls);
        _receiver = new AleBasebandReceiver(_context.SampleRate);
        _origin = null;
    }

    private void Report(int words, IReadOnlyList<AleCall> calls)
    {
        Interlocked.Add(ref _words, words);
        foreach (var call in calls)
        {
            Interlocked.Increment(ref _calls);
            _mode.Report(_context, _origin!.Value + call.Start, call);
        }
    }

    public void Dispose()
    {
    }
}
