using System.Collections.Concurrent;
using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Wefax;

/// <summary>Identifies one WEFAX channel: its stream and frequency.</summary>
public readonly record struct WefaxChannelKey(string Source, double FrequencyHz)
{
    public override string ToString() => $"{FrequencyHz / 1e3:0.0} kHz ({Source})";
}

/// <summary>An image has started on a channel.</summary>
public sealed record WefaxImageStarted(WefaxChannelKey Channel, string Station, DateTimeOffset Time, int Lpm, int Ioc, int Width, string StartedBy, string Alignment);

/// <summary>One line of the image in progress.</summary>
public sealed record WefaxLineReceived(WefaxChannelKey Channel, int Index, byte[] Pixels);

/// <summary>A finished chart, saved to <see cref="Path"/> (null if saving failed).</summary>
public sealed record WefaxChart(WefaxChannelKey Channel, string Station, DateTimeOffset Time, WefaxImage Image, string? Path);

/// <summary>HF weather fax on the WEFAX stations in the frequency database.</summary>
public sealed class WefaxDecoderMode(ISettingsService settings, IFrequencyDatabase frequencies, string defaultImageFolder) : IAutoChannelMode
{
    public const string ModeId = "wefax";

    private readonly ConcurrentDictionary<WefaxChannelKey, WefaxChannelDecoder> _channels = new();

    public string Id => ModeId;

    public string DisplayName => "WEFAX";

    public ModeCategory Category => ModeCategory.Weather;

    public string Description => "HF weather fax: FM sub-carrier 1500–2300 Hz, 60–240 lpm, IOC 576/288, with APT start/stop tones and phasing.";

    /// <summary>Centred on the assigned frequency: black −400 Hz, white +400 Hz.</summary>
    public ChannelSpec Channel { get; } = new(0, 1100, 8000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings.Current.Wefax.Enabled
            ? frequencies.AutoChannels(ModeId, settings.Current, centres: true)
            : [];

    public string ImageFolder => string.IsNullOrWhiteSpace(settings.Current.Wefax.ImageFolder) ? defaultImageFolder : settings.Current.Wefax.ImageFolder!;

    /// <summary>Channels decoding now.</summary>
    public IReadOnlyList<WefaxChannelKey> ActiveChannels => [.. _channels.Keys.OrderBy(k => k.FrequencyHz)];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread.</summary>
    public event EventHandler<WefaxImageStarted>? ImageStarted;

    /// <summary>Raised on the channel's thread for every line.</summary>
    public event EventHandler<WefaxLineReceived>? LineReceived;

    /// <summary>Raised on the channel's thread when a chart is finished and saved.</summary>
    public event EventHandler<WefaxChart>? ChartFinished;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context)
    {
        var decoder = new WefaxChannelDecoder(this, context, StationAt(context.FrequencyHz), Options());
        if (!context.IsProbe)
        {
            _channels[decoder.Key] = decoder;
        }

        return decoder;
    }

    /// <summary>Starts an image now on a channel (for transmissions without tones).</summary>
    public bool StartNow(WefaxChannelKey channel) => _channels.TryGetValue(channel, out var d) && d.Request(start: true);

    /// <summary>Closes the image in progress on a channel.</summary>
    public bool StopNow(WefaxChannelKey channel) => _channels.TryGetValue(channel, out var d) && d.Request(start: false);

    public string StationAt(double frequencyHz) =>
        frequencies.All.FirstOrDefault(f => f.ModeId == ModeId && Math.Abs(f.CentreHz - frequencyHz) < 50)?.Name
        ?? $"{frequencyHz / 1e3:0.0} kHz";

    internal WefaxOptions Options() => new()
    {
        DefaultLpm = settings.Current.Wefax.DefaultLpm,
        DefaultIoc = settings.Current.Wefax.DefaultIoc,
        SlantPpm = settings.Current.Wefax.SlantPpm,
    };

    internal void Removed(WefaxChannelDecoder decoder) => _channels.TryRemove(new(decoder.Key, decoder));

    internal void Started(WefaxImageStarted e) => ImageStarted?.Invoke(this, e);

    internal void Line(WefaxLineReceived e) => LineReceived?.Invoke(this, e);

    internal void Finished(ChannelContext context, WefaxChart chart)
    {
        context.Emit(ToMessage(chart));
        ChartFinished?.Invoke(this, chart);
    }

    /// <summary>"wefax-20261209-1430Z-7880kHz.png".</summary>
    public static string FileName(DateTimeOffset time, double frequencyHz) =>
        $"wefax-{time.UtcDateTime:yyyyMMdd-HHmmss}Z-{(frequencyHz / 1e3).ToString("0.#", CultureInfo.InvariantCulture)}kHz.png";

    public static DecodedMessage ToMessage(WefaxChart c)
    {
        var i = c.Image;
        var summary = $"{c.Station}: chart {i.Width}×{i.Lines.Count}, {i.Lpm} lpm, IOC {i.Ioc} (ended by {i.EndedBy})";
        KeyValuePair<string, string>[] fields =
        [
            new("Station", c.Station),
            new("Size", $"{i.Width} × {i.Lines.Count} pixels"),
            new("Line rate", $"{i.Lpm} lpm"),
            new("IOC", i.Ioc.ToString(CultureInfo.InvariantCulture)),
            new("Started by", i.StartedBy),
            new("Ended by", i.EndedBy),
            new("Alignment", i.Alignment == "phasing" ? $"from phasing, period {i.PeriodPpm:+0;-0} ppm" : $"nominal, {i.PeriodPpm:+0;-0} ppm"),
            new("Tuning offset", $"{i.OffsetHz:+0;-0} Hz"),
            new("File", c.Path ?? "not saved"),
        ];
        return new DecodedMessage(ModeId, c.Time, c.Channel.FrequencyHz, c.Channel.Source, summary, fields, c.Path);
    }
}

internal sealed class WefaxChannelDecoder(WefaxDecoderMode mode, ChannelContext context, string station, WefaxOptions options) : IChannelDecoder
{
    private readonly WefaxReceiver _receiver = new(context.SampleRate, options);
    private readonly List<WefaxEvent> _events = [];
    private DateTimeOffset? _origin;
    private int _request; // 0 none, 1 start, 2 stop
    private long _charts;
    private DateTimeOffset _imageTime;
    private int _imageWidth;
    private string? _imageId;

    public WefaxChannelKey Key { get; } = new(context.Source, context.FrequencyHz);

    public ChannelDecoderStats Stats => new(null, _receiver.Active, _receiver.LinesReceived, Interlocked.Read(ref _charts));

    public bool Request(bool start)
    {
        Interlocked.Exchange(ref _request, start ? 1 : 2);
        return true;
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _events.Clear();
        switch (Interlocked.Exchange(ref _request, 0))
        {
            case 1:
                _receiver.StartNow(_events);
                break;
            case 2:
                _receiver.StopNow(_events);
                break;
        }

        _receiver.Process(iq, _events);
        Report();
    }

    public void Flush()
    {
        _events.Clear();
        _receiver.StopNow(_events);
        Report();
        _origin = null;
    }

    private DateTimeOffset At(long sample) => (_origin ?? DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(sample / context.SampleRate);

    private void Report()
    {
        foreach (var e in _events)
        {
            switch (e)
            {
                case WefaxStarted s:
                    _imageTime = At(s.Sample);
                    context.Emit(new DecoderStatus(WefaxDecoderMode.ModeId, _imageTime, context.FrequencyHz, context.Source,
                        $"Chart started ({s.StartedBy}, {s.Lpm} lpm, IOC {s.Ioc}, {s.Alignment})"));
                    if (context.IsProbe)
                    {
                        break;
                    }

                    _imageWidth = s.Width;
                    _imageId = DecodedImage.MakeId(WefaxDecoderMode.ModeId, context.FrequencyHz, _imageTime);
                    mode.Started(new WefaxImageStarted(Key, station, _imageTime, s.Lpm, s.Ioc, s.Width, s.StartedBy, s.Alignment));
                    context.Emit(Image(ImagePhase.Started, _imageTime, 0));
                    break;
                case WefaxLine l when !context.IsProbe:
                    mode.Line(new WefaxLineReceived(Key, l.Index, l.Pixels));
                    context.Emit(Image(ImagePhase.Line, At(l.Sample), l.Index + 1) with { Pixels = l.Pixels });
                    break;
                case WefaxFinished when context.IsProbe:
                    Interlocked.Increment(ref _charts);
                    break;
                case WefaxFinished f:
                    Interlocked.Increment(ref _charts);
                    var chart = new WefaxChart(Key, station, _imageTime, f.Image, Save(f.Image));
                    mode.Finished(context, chart);
                    context.Emit(Image(ImagePhase.Finished, _imageTime, f.Image.Lines.Count) with { Width = f.Image.Width, Path = chart.Path });
                    break;
            }
        }
    }

    private DecodedImage Image(ImagePhase phase, DateTimeOffset time, int lines) =>
        new(WefaxDecoderMode.ModeId, time, context.FrequencyHz, context.Source,
            _imageId ?? DecodedImage.MakeId(WefaxDecoderMode.ModeId, context.FrequencyHz, _imageTime), phase, _imageWidth, lines, station);

    private string? Save(WefaxImage image)
    {
        try
        {
            var path = Path.Combine(mode.ImageFolder, WefaxDecoderMode.FileName(_imageTime, context.FrequencyHz));
            GrayPng.Save(path, image.Lines, new Dictionary<string, string>
            {
                ["Title"] = $"{station} WEFAX",
                ["Source"] = context.Source,
                ["Frequency"] = $"{context.FrequencyHz / 1e3:0.0} kHz",
                ["Creation Time"] = _imageTime.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                ["Comment"] = $"{image.Lpm} lpm, IOC {image.Ioc}, started by {image.StartedBy}, ended by {image.EndedBy}",
            });
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (!context.IsProbe)
        {
            mode.Removed(this);
        }
    }
}
