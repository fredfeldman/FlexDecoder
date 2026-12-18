using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk.Sitor;

namespace FlexDecoder.Modes.Fsk;

/// <summary>Text just received on a SITOR-B channel, for a live view.</summary>
/// <param name="Start">Start of the transmission the text belongs to.</param>
/// <param name="Text">The characters received since the last update.</param>
public sealed record SitorTextUpdate(DateTimeOffset Start, double FrequencyKhz, string Source, string Text);

/// <summary>A finished SITOR-B transmission with where it was heard.</summary>
/// <param name="Station">Name from the frequency database, or null when the frequency is not listed.</param>
/// <param name="ShiftHz">Shift the receiver was set to.</param>
/// <param name="Inverted">Mark on the lower tone.</param>
/// <param name="SavedPath">Where the text was saved, or null.</param>
public sealed record SitorReception(
    double FrequencyKhz,
    string Source,
    string? Station,
    double ShiftHz,
    bool Inverted,
    SitorTransmission Transmission,
    string? SavedPath);

/// <summary>
/// SITOR-B broadcasts (FEC mode, as NAVTEX but without its message frame): coast-station, press
/// and weather text, printed continuously. 100 Bd; 170, 200 or 400 Hz shift and normal or
/// inverted polarity are found. Decodes every frequency of mode "sitorb" in the frequency
/// database (bookmarks included) and any channel the user adds.
/// </summary>
public sealed class SitorBDecoderMode : IAutoChannelMode
{
    public const string ModeId = "sitorb";

    /// <summary>Shifts in use on SITOR-B broadcasts.</summary>
    public static readonly IReadOnlyList<double> Shifts = [170, 200, 400];

    private readonly ISettingsService _settings;
    private readonly IFrequencyDatabase _frequencies;

    /// <param name="textFolder">Where finished transmissions are saved as text files; null saves nothing.</param>
    public SitorBDecoderMode(ISettingsService settings, IFrequencyDatabase frequencies, string? textFolder = null)
    {
        _settings = settings;
        _frequencies = frequencies;
        TextFolder = textFolder;
        frequencies.Changed += (_, _) => ReloadChannels();
    }

    public string Id => ModeId;

    public string DisplayName => "SITOR-B";

    public ModeCategory Category => ModeCategory.Maritime;

    public string Description => "SITOR-B broadcasts: coast-station, weather and press text in FEC mode, 100 Bd, 170/200/400 Hz shift, normal or inverted; found automatically.";

    /// <summary>The published frequency is the centre between the tones; ±400 Hz holds a 400 Hz shift with the AFC's margin.</summary>
    public ChannelSpec Channel { get; } = new(0, 400, 2000);

    public string? TextFolder { get; }

    public IReadOnlyList<double> AutoChannelFrequencies =>
        _settings.Current.SitorB.Enabled
            ? _frequencies.AutoChannels(ModeId, _settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread as text arrives.</summary>
    public event EventHandler<SitorTextUpdate>? TextReceived;

    /// <summary>Raised on the channel's thread when a transmission (or a part of a long one) ends.</summary>
    public event EventHandler<SitorReception>? TransmissionEnded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new SitorBChannelDecoder(this, context);

    /// <summary>The station listed for a frequency (within 0.5 kHz), if any.</summary>
    public string? StationAt(double frequencyHz) =>
        _frequencies.Between(frequencyHz - 500, frequencyHz + 500)
            .Where(f => f.ModeId == ModeId)
            .MinBy(f => Math.Abs(f.FrequencyHz - frequencyHz))?.Name;

    internal void ReportText(SitorTextUpdate update) => TextReceived?.Invoke(this, update);

    internal void ReportTransmission(SitorReception reception) => TransmissionEnded?.Invoke(this, reception);

    /// <summary>Saves a transmission as text; returns the file, or null when nothing was saved.</summary>
    internal string? Save(SitorTransmission t, double frequencyKhz, string? station, double shiftHz, bool inverted)
    {
        if (TextFolder is null || t.Characters < 20)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(TextFolder);
            var khz = frequencyKhz.ToString("0.0", CultureInfo.InvariantCulture);
            var name = $"{t.Start.UtcDateTime:yyyyMMdd-HHmmss}_{khz}kHz{(t.Part > 1 ? $"_part{t.Part}" : "")}.txt";
            var path = Path.Combine(TextFolder, name);
            var header = new StringBuilder()
                .AppendLine(CultureInfo.InvariantCulture, $"SITOR-B {khz} kHz{(station is null ? "" : $" {station}")}")
                .AppendLine(CultureInfo.InvariantCulture, $"{t.Start.UtcDateTime:yyyy-MM-dd HH:mm:ss} to {t.End.UtcDateTime:HH:mm:ss} UTC, part {t.Part}{(t.Continues ? " (continues)" : "")}")
                .AppendLine(CultureInfo.InvariantCulture, $"{shiftHz:0} Hz shift{(inverted ? ", inverted" : "")}, {t.Errors} of {t.Characters} characters lost ({t.CharacterErrorRate:P1})")
                .AppendLine();
            File.WriteAllText(path, header + t.Text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine));
            return path;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed class SitorBChannelDecoder(SitorBDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    private const int MaxLine = 100;

    /// <summary>A line that has stopped growing for this long is sent as it is.</summary>
    private const double LineIdleSeconds = 4;

    private readonly SyncFskReceiver _receiver = new(context.SampleRate, 100, 170, 150, SitorBDecoderMode.Shifts);
    private readonly SitorBReceiver _sitor = new();
    private readonly SitorTextDecoder _text = new();
    private readonly SitorBroadcastAssembler _assembler = new();
    private readonly List<FskSymbol> _symbols = [];
    private readonly List<SitorCharacter> _chars = [];
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _live = new();
    private readonly string? _station = mode.StationAt(context.FrequencyHz);
    private DateTimeOffset? _origin;
    private long _lineStart;
    private long _lastChar;
    private long _transmissions;
    private long _lines;

    private double FrequencyKhz => context.FrequencyHz / 1e3;

    public ChannelDecoderStats Stats => new(_receiver.ToneDb, _sitor.Locked, Interlocked.Read(ref _transmissions), Interlocked.Read(ref _lines));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _symbols.Clear();
        _chars.Clear();
        _live.Clear();
        _receiver.Process(iq, _symbols);
        _sitor.Add(_symbols, _chars);
        foreach (var c in _chars)
        {
            if (_text.Decode(c) is not { } ch)
            {
                continue;
            }

            var at = At(c.Sample);
            if (_assembler.Add(ch, at) is { } ended)
            {
                EndLine();
                Report(ended);
            }

            _live.Append(ch);
            AddToLine(ch, c.Sample);
        }

        if (_live.Length > 0 && !context.IsProbe)
        {
            mode.ReportText(new SitorTextUpdate(_assembler.Start, FrequencyKhz, context.Source, _live.ToString()));
        }

        var now = At(_receiver.Samples);
        if (_line.Length > 0 && _receiver.Samples - _lastChar > LineIdleSeconds * context.SampleRate)
        {
            EndLine();
        }

        if (_assembler.Idle(now) is { } idle)
        {
            Report(idle);
        }
    }

    public void Flush()
    {
        EndLine();
        if (_assembler.End() is { } last)
        {
            Report(last);
        }

        _sitor.Reset();
        _text.Reset();
        _assembler.Reset();
        _origin = null;
    }

    private DateTimeOffset At(long sample) => _origin!.Value + TimeSpan.FromSeconds(sample / context.SampleRate);

    private void AddToLine(char ch, long sample)
    {
        if (_line.Length == 0)
        {
            _lineStart = sample;
        }

        _lastChar = sample;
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

    /// <summary>Each line goes to the message list, as RTTY's do.</summary>
    private void EndLine()
    {
        var text = _line.ToString().Trim();
        _line.Clear();
        if (_origin is null || text.Count(char.IsAsciiLetterOrDigit) < 3)
        {
            return;
        }

        Interlocked.Increment(ref _lines);
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Shift", $"{_receiver.ShiftHz:0} Hz{(_sitor.Polarity < 0 ? ", inverted" : "")}"),
            new("Centre", $"{_receiver.CentreHz:+0;-0} Hz"),
        };
        if (_station is not null)
        {
            fields.Insert(0, new("Station", _station));
        }

        context.Emit(new DecodedMessage(SitorBDecoderMode.ModeId, At(_lineStart), context.FrequencyHz, context.Source, text, fields, text, _receiver.ToneDb));
    }

    private void Report(SitorTransmission transmission)
    {
        Interlocked.Increment(ref _transmissions);
        if (context.IsProbe)
        {
            return;
        }

        var inverted = _sitor.Polarity < 0;
        var saved = mode.Save(transmission, FrequencyKhz, _station, _receiver.ShiftHz, inverted);
        mode.ReportTransmission(new SitorReception(FrequencyKhz, context.Source, _station, _receiver.ShiftHz, inverted, transmission, saved));
    }

    public void Dispose()
    {
    }
}
