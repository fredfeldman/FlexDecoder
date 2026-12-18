using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Wefax;
using FlexDecoder.Services;

namespace FlexDecoder.ViewModels;

/// <summary>A saved chart in the gallery.</summary>
public sealed class WefaxGalleryItem(string path, DateTime written)
{
    public string Path { get; } = path;

    public string Name { get; } = System.IO.Path.GetFileNameWithoutExtension(path);

    public string TimeText { get; } = written.ToUniversalTime().ToString("MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>Small copy for the list, loaded once.</summary>
    public BitmapSource? Thumbnail { get; } = Load(path, 160);

    public static BitmapSource? Load(string path, int? width = null)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            if (width is { } w)
            {
                image.DecodePixelWidth = w;
            }

            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or FileFormatException)
        {
            return null;
        }
    }
}

/// <summary>A decoding channel in the channel picker.</summary>
public sealed class WefaxChannelItem(WefaxChannelKey key, string station)
{
    public WefaxChannelKey Key { get; } = key;

    public override string ToString() => $"{station} {Key.FrequencyHz / 1e3:0.0} kHz";
}

/// <summary>A schedule entry with its next start.</summary>
public sealed class WefaxScheduleRow(WefaxScheduleEntry entry, DateTime nextUtc)
{
    public WefaxScheduleEntry Entry { get; } = entry;

    public DateTime NextUtc { get; } = nextUtc;

    public string TimeText => Entry.UtcTime;

    public string InText
    {
        get
        {
            var span = NextUtc - DateTime.UtcNow;
            return span.TotalMinutes < 1 ? "now" : span.TotalHours < 1 ? $"{span.TotalMinutes:0} min" : $"{(int)span.TotalHours} h {span.Minutes:00} min";
        }
    }

    public string FrequencyText => Entry.FrequencyKhz.ToString("0.0", CultureInfo.InvariantCulture);
}

public sealed partial class WefaxViewModel : ObservableObject
{
    private const int GrowBy = 256;
    private const int GalleryMax = 200;

    private readonly WefaxDecoderMode _mode;
    private readonly DecoderEngine _engine;
    private readonly ReceiverService _receiver;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<byte[]> _liveLines = [];
    private WefaxChannelKey? _liveChannel;
    private WriteableBitmap? _liveBitmap;
    private readonly HashSet<string> _tunedFor = [];

    public WefaxViewModel(WefaxDecoderMode mode, DecoderEngine engine, ReceiverService receiver, ISettingsService settings)
    {
        _mode = mode;
        _engine = engine;
        _receiver = receiver;
        _settings = settings;
        _tuneToSchedule = settings.Current.Wefax.TuneToSchedule;
        mode.ImageStarted += (_, e) => _dispatcher.InvokeAsync(() => OnStarted(e));
        mode.LineReceived += (_, e) => _dispatcher.InvokeAsync(() => OnLine(e));
        mode.ChartFinished += (_, e) => _dispatcher.InvokeAsync(() => OnFinished(e));
        LoadGallery();
        new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Refresh(), _dispatcher).Start();
        Refresh();
    }

    public ObservableCollection<WefaxGalleryItem> Gallery { get; } = [];

    public ObservableCollection<WefaxChannelItem> Channels { get; } = [];

    public ObservableCollection<WefaxScheduleRow> Schedule { get; } = [];

    /// <summary>The image shown: the chart being received, or the gallery selection.</summary>
    [ObservableProperty]
    private ImageSource? _shown;

    [ObservableProperty]
    private string _shownTitle = "No chart yet";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartNowCommand), nameof(StopNowCommand))]
    private WefaxChannelItem? _selectedChannel;

    [ObservableProperty]
    private WefaxGalleryItem? _selectedChart;

    [ObservableProperty]
    private bool _tuneToSchedule;

    [ObservableProperty]
    private string _scheduleMessage = "";

    public bool IsGalleryEmpty => Gallery.Count == 0;

    public bool IsScheduleEmpty => Schedule.Count == 0;

    partial void OnSelectedChartChanged(WefaxGalleryItem? value)
    {
        if (value is not null)
        {
            Shown = WefaxGalleryItem.Load(value.Path);
            ShownTitle = value.Name;
        }
    }

    partial void OnTuneToScheduleChanged(bool value)
    {
        _settings.Current.Wefax.TuneToSchedule = value;
        _settings.Save();
    }

    /// <summary>Replaces the schedule with the bundled one (NOAA's US Coast Guard stations).</summary>
    [RelayCommand]
    private void ResetSchedule()
    {
        _settings.Current.Wefax.Schedule = WefaxSettings.NewDefaultSchedule();
        _settings.Save();
        RefreshSchedule();
    }

    private bool HasChannel => SelectedChannel is not null;

    [RelayCommand(CanExecute = nameof(HasChannel))]
    private void StartNow() => _mode.StartNow(SelectedChannel!.Key);

    [RelayCommand(CanExecute = nameof(HasChannel))]
    private void StopNow() => _mode.StopNow(SelectedChannel!.Key);

    /// <summary>Shows the chart being received again after looking at the gallery.</summary>
    [RelayCommand]
    private void ShowLive()
    {
        SelectedChart = null;
        if (_liveBitmap is not null)
        {
            Shown = _liveBitmap;
            ShownTitle = LiveTitle();
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        Directory.CreateDirectory(_mode.ImageFolder);
        Process.Start(new ProcessStartInfo(_mode.ImageFolder) { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task Tune(WefaxScheduleRow? row)
    {
        if (row is not null)
        {
            ScheduleMessage = await TuneToAsync(row.Entry.FrequencyKhz * 1e3);
        }
    }

    private async Task<string> TuneToAsync(double hz)
    {
        var stream = _receiver.Streams.FirstOrDefault(s => s.CanRetune && s.Source.Kind == FlexDecoder.Signal.SampleKind.Complex);
        if (stream is null)
        {
            return "No running I/Q stream to tune.";
        }

        var error = await _receiver.RetuneAsync(stream, hz);
        return error is null ? $"{stream.Name} tuned to {hz / 1e3:0.0} kHz." : $"Could not tune: {error}";
    }

    private void OnStarted(WefaxImageStarted e)
    {
        _liveChannel = e.Channel;
        _liveLines.Clear();
        _liveBitmap = new WriteableBitmap(e.Width, GrowBy, 96, 96, PixelFormats.Gray8, null);
        _liveTitle = $"{e.Station}, {e.Time.UtcDateTime:HH:mm} UTC: receiving ({e.Lpm} lpm, IOC {e.Ioc}, {e.StartedBy})";
        if (SelectedChart is null)
        {
            Shown = _liveBitmap;
            ShownTitle = LiveTitle();
        }
    }

    private string _liveTitle = "";

    private string LiveTitle() => $"{_liveTitle}, {_liveLines.Count} lines";

    private void OnLine(WefaxLineReceived e)
    {
        if (e.Channel != _liveChannel || _liveBitmap is null || e.Pixels.Length != _liveBitmap.PixelWidth)
        {
            return;
        }

        _liveLines.Add(e.Pixels);
        if (_liveLines.Count > _liveBitmap.PixelHeight)
        {
            // Grow, keeping what is there.
            var bigger = new WriteableBitmap(_liveBitmap.PixelWidth, _liveBitmap.PixelHeight + GrowBy, 96, 96, PixelFormats.Gray8, null);
            for (var y = 0; y < _liveLines.Count - 1; y++)
            {
                bigger.WritePixels(new Int32Rect(0, y, bigger.PixelWidth, 1), _liveLines[y], bigger.PixelWidth, 0);
            }

            _liveBitmap = bigger;
            if (SelectedChart is null)
            {
                Shown = _liveBitmap;
            }
        }

        _liveBitmap.WritePixels(new Int32Rect(0, _liveLines.Count - 1, _liveBitmap.PixelWidth, 1), e.Pixels, _liveBitmap.PixelWidth, 0);
        if (SelectedChart is null)
        {
            ShownTitle = LiveTitle();
        }
    }

    private void OnFinished(WefaxChart chart)
    {
        if (chart.Path is { } path && File.Exists(path))
        {
            var item = new WefaxGalleryItem(path, File.GetLastWriteTime(path));
            Gallery.Insert(0, item);
            while (Gallery.Count > GalleryMax)
            {
                Gallery.RemoveAt(Gallery.Count - 1);
            }

            OnPropertyChanged(nameof(IsGalleryEmpty));
            if (chart.Channel == _liveChannel && SelectedChart is null)
            {
                // The saved chart replaces the live one (tone lines trimmed).
                _liveBitmap = null;
                Shown = WefaxGalleryItem.Load(path);
                ShownTitle = $"{chart.Station}, {chart.Time.UtcDateTime:HH:mm} UTC: {chart.Image.Width}×{chart.Image.Lines.Count}, ended by {chart.Image.EndedBy}";
            }
        }
    }

    private void LoadGallery()
    {
        if (!Directory.Exists(_mode.ImageFolder))
        {
            return;
        }

        foreach (var file in new DirectoryInfo(_mode.ImageFolder).GetFiles("wefax-*.png").OrderByDescending(f => f.LastWriteTimeUtc).Take(GalleryMax))
        {
            Gallery.Add(new WefaxGalleryItem(file.FullName, file.LastWriteTime));
        }
    }

    private void Refresh()
    {
        var keys = _mode.ActiveChannels;
        foreach (var gone in Channels.Where(c => !keys.Contains(c.Key)).ToList())
        {
            Channels.Remove(gone);
        }

        foreach (var key in keys.Where(k => Channels.All(c => c.Key != k)).ToList())
        {
            Channels.Add(new WefaxChannelItem(key, _mode.StationAt(key.FrequencyHz)));
        }

        if (SelectedChannel is not null && !Channels.Contains(SelectedChannel))
        {
            SelectedChannel = null;
        }

        SelectedChannel ??= Channels.FirstOrDefault();

        var running = _engine.GetChannelStatuses().Where(c => c.ModeId == WefaxDecoderMode.ModeId && c.State == ChannelState.Running).ToList();
        Status = running.Count == 0
            ? "No WEFAX station frequency is inside a running stream. Tune a pan to one (see the schedule or the frequency list)."
            : "Listening on " + string.Join(", ", running.Select(c =>
                $"{_mode.StationAt(c.FrequencyHz)} {c.FrequencyHz / 1e3:0.0} kHz{(c.Stats.Synced ? " (receiving)" : "")}"));

        RefreshSchedule();
    }

    private void RefreshSchedule()
    {
        var now = DateTime.UtcNow;
        var rows = _settings.Current.Wefax.Schedule
            .Select(e => new WefaxScheduleRow(e, Next(e.UtcTime, now)))
            .Where(r => r.NextUtc != DateTime.MaxValue)
            .OrderBy(r => r.NextUtc)
            .Take(30)
            .ToList();
        Schedule.Clear();
        foreach (var row in rows)
        {
            Schedule.Add(row);
        }

        OnPropertyChanged(nameof(IsScheduleEmpty));

        // Opt-in: move the pan to a chart due within the next two minutes, once per broadcast.
        if (TuneToSchedule && rows.FirstOrDefault(r => r.NextUtc - now < TimeSpan.FromMinutes(2)) is { } due)
        {
            var key = $"{due.Entry.FrequencyKhz}@{due.NextUtc:yyyyMMddHHmm}";
            if (_tunedFor.Add(key))
            {
                _ = TuneDueAsync(due);
            }
        }
    }

    private async Task TuneDueAsync(WefaxScheduleRow due) =>
        ScheduleMessage = $"{due.Entry.Station} {due.Entry.Title} at {due.Entry.UtcTime}: " + await TuneToAsync(due.Entry.FrequencyKhz * 1e3);

    /// <summary>The next daily occurrence of "HH:mm" UTC, or MaxValue if unreadable.</summary>
    public static DateTime Next(string hhmm, DateTime nowUtc)
    {
        if (!TimeSpan.TryParseExact(hhmm, ["hh\\:mm", "hhmm"], CultureInfo.InvariantCulture, out var time) || time >= TimeSpan.FromDays(1))
        {
            return DateTime.MaxValue;
        }

        var today = nowUtc.Date + time;
        return today > nowUtc.AddMinutes(-1) ? today : today.AddDays(1);
    }
}
