using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Paging;

/// <summary>
/// POCSAG pagers (ITU-R M.584-2): 512, 1200 and 2400 bit/s FSK on FM, found automatically, in
/// either frequency sense. The published frequency is the carrier; the channel keeps ±8 kHz at
/// 24 kHz. Each page gives the capcode, function, format and text; a page repeated on any channel
/// within <see cref="RepeatWindow"/> is not shown again. With settings and the frequency database
/// it brings its own channels: every "pocsag" frequency in the database that a stream covers, while
/// <see cref="PocsagSettings.Enabled"/> is on (off by default: pages are often personal, and
/// some countries forbid listening to them).
/// </summary>
public sealed class PocsagDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "pocsag";

    /// <summary>Paging networks send a page several times; the same page within this time is a repeat.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);

    public string Id => ModeId;

    public string DisplayName => "POCSAG (pagers)";

    public ModeCategory Category => ModeCategory.Utility;

    public string Description => "POCSAG pagers (ITU-R M.584): 512, 1200 and 2400 bit/s FSK on FM, numeric, alphanumeric and tone-only pages with their capcodes.";

    /// <summary>Carrier = published frequency; ±8 kHz at 24 kHz.</summary>
    public ChannelSpec Channel { get; } = new(0, 8_000, 24_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new PocsagChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Pocsag.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Repeats across all live channels; trial decodes use one of their own.</summary>
    internal PocsagRepeats Repeats { get; } = new();

    /// <summary>Raised for every page shown (not repeats, not trial decodes), from the decoder's thread.</summary>
    public event EventHandler<PocsagReception>? PageDecoded;

    internal void Raise(PocsagReception reception) => PageDecoded?.Invoke(this, reception);

    /// <summary>The message the channel list shows.</summary>
    public static DecodedMessage ToMessage(PocsagPage page, DateTimeOffset time, double frequencyHz, string source)
    {
        var (format, text) = PocsagText.Read(page.Function, page.Words);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Capcode", page.Capcode.ToString(CultureInfo.InvariantCulture)),
            new("Function", FunctionName(page.Function)),
            new("Format", FormatName(format)),
            new("Rate", page.BitRate.ToString(CultureInfo.InvariantCulture) + " bit/s" + (page.Inverted ? ", inverted" : "")),
        };
        if (page.CorrectedBits > 0)
        {
            fields.Add(new("Corrected", page.CorrectedBits.ToString(CultureInfo.InvariantCulture) + " bit(s)"));
        }

        if (page.BadWords > 0)
        {
            fields.Add(new("Unreadable", page.BadWords.ToString(CultureInfo.InvariantCulture) + " codeword(s), shown as ?"));
        }

        if (text.Length > 0)
        {
            fields.Add(new("Text", text));
        }

        var summary = $"{page.Capcode} {FunctionName(page.Function)} " + (format == PocsagFormat.ToneOnly ? "tone only" : OneLine(text));
        return new DecodedMessage(ModeId, time, frequencyHz, source, summary, fields, Details(page, format, text), page.SnrDb);
    }

    /// <summary>Function bits as pagers show them: A (00) to D (11).</summary>
    public static string FunctionName(int function) => ((char)('A' + (function & 3))).ToString();

    public static string FormatName(PocsagFormat format) => format switch
    {
        PocsagFormat.Numeric => "Numeric",
        PocsagFormat.Alphanumeric => "Alphanumeric",
        _ => "Tone only",
    };

    private static string OneLine(string text) => text.ReplaceLineEndings(" ⏎ ");

    private static string Details(PocsagPage page, PocsagFormat format, string text)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"POCSAG {page.BitRate} bit/s{(page.Inverted ? " (inverted)" : "")}, capcode {page.Capcode} (frame {page.Capcode & 7}), function {page.Function} ({FunctionName(page.Function)}), {FormatName(format).ToLowerInvariant()}"
            + (page.CorrectedBits > 0 ? $", {page.CorrectedBits} bit(s) corrected" : "")
            + (page.BadWords > 0 ? $", {page.BadWords} codeword(s) unreadable" : ""));
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            sb.AppendLine("  " + line);
        }

        sb.Append(string.Join(' ', page.Words.Select(w => w is { } x ? x.ToString("X5", CultureInfo.InvariantCulture) : "-----")));
        return sb.ToString();
    }
}

/// <summary>One page shown: when, on which frequency, the page and its text.</summary>
public sealed record PocsagReception(DateTimeOffset Time, double FrequencyHz, PocsagPage Page, PocsagFormat Format, string Text);

/// <summary>Pages seen lately, by capcode, function and payload.</summary>
internal sealed class PocsagRepeats
{
    private readonly Dictionary<string, DateTimeOffset> _seen = [];
    private readonly Lock _lock = new();

    /// <summary>True the first time a page is seen within the window; false for a repeat.</summary>
    public bool IsNew(PocsagPage page, DateTimeOffset at)
    {
        var key = $"{page.Capcode}/{page.Function}/" + string.Join(',', page.Words.Select(w => w?.ToString(CultureInfo.InvariantCulture) ?? "?"));
        lock (_lock)
        {
            if (_seen.Count > 5000)
            {
                foreach (var old in _seen.Where(kv => at - kv.Value > PocsagDecoderMode.RepeatWindow).Select(kv => kv.Key).ToList())
                {
                    _seen.Remove(old);
                }
            }

            var fresh = !_seen.TryGetValue(key, out var last) || at - last > PocsagDecoderMode.RepeatWindow || at < last;
            _seen[key] = at;
            return fresh;
        }
    }
}

internal sealed class PocsagChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly PocsagDecoderMode? _mode;
    private readonly PocsagReceiver _receiver;
    private readonly PocsagRepeats _repeats;
    private readonly List<PocsagPage> _pages = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;

    public PocsagChannelDecoder(ChannelContext context, PocsagDecoderMode? mode = null)
    {
        _context = context;
        _mode = mode;
        _receiver = new PocsagReceiver(context.SampleRate);
        _repeats = mode is not null && !context.IsProbe ? mode.Repeats : new PocsagRepeats();
    }

    public ChannelDecoderStats Stats => new(_receiver.SnrDb, _receiver.Busy || _receiver.InTransmission, _receiver.Transmissions, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _pages.Clear();
        _receiver.Process(iq, _pages);
        Report();
    }

    public void Flush()
    {
        _pages.Clear();
        _receiver.Flush(_pages);
        Report();
        _origin = null;
    }

    private void Report()
    {
        foreach (var p in _pages)
        {
            if (_origin is not { } origin)
            {
                continue;
            }

            Interlocked.Increment(ref _decoded);
            var at = origin + TimeSpan.FromSeconds((p.StartSample - _offset) / _context.SampleRate);
            if (!_repeats.IsNew(p, at))
            {
                continue;
            }

            var page = p with { SnrDb = p.SnrDb is { } s ? Math.Round(s, 1) : null };
            var message = PocsagDecoderMode.ToMessage(page, at, _context.FrequencyHz, _context.Source);
            _context.Emit(message);
            if (!_context.IsProbe && _mode is not null)
            {
                var (format, text) = PocsagText.Read(page.Function, page.Words);
                _mode.Raise(new PocsagReception(at, _context.FrequencyHz, page, format, text));
            }
        }
    }

    public void Dispose()
    {
    }
}
