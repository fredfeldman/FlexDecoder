using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Engine;
using FlexDecoder.Identify;
using FlexDecoder.Services;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Recording;
using FlexDecoder.Storage;

namespace FlexDecoder.ViewModels;

/// <summary>One identified signal in the list.</summary>
public sealed class IdentifiedSignalRow(Identification result, TrackResult? tracked = null)
{
    public Identification Result { get; } = result;

    /// <summary>The track this hearing was counted against, if any.</summary>
    public TrackResult? Tracked { get; set; } = tracked;

    public string TrackedText => Tracked is { } t ? (t.IsNew ? "new: " : "") + t.Track.Name : "";

    public string TimeText => Result.Time.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public string FrequencyText => (Result.Features.CentreHz / 1e3).ToString("0.000", CultureInfo.InvariantCulture);

    public string WidthText => $"{Result.Features.BandwidthHz:0}";

    public string SnrText => $"{Result.Features.SnrDb:0}";

    public string TypeText => Result.AnnouncedName ?? Result.Best?.Signature.Name ?? "unknown";

    public string ConfidenceText => Result.Best is { } b ? $"{b.Confidence:P0}" : "";

    public string ProbeText => Result.Confirmed ? "decoded" : Result.Best?.Probe is { Synced: true } ? "locked" : "";
}

/// <summary>One candidate type for the selected signal.</summary>
public sealed class CandidateRow(Candidate candidate)
{
    public Candidate Candidate { get; } = candidate;

    public string Name => Candidate.Signature.Name;

    public string MatchText => $"{Candidate.Match:P0}";

    public string ConfidenceText => $"{Candidate.Confidence:P0}";

    public string ProbeText => Candidate.Probe?.Text ?? (Candidate.Signature.ModeId is null ? "no decoder" : "");

    public string Notes => Candidate.Signature.Notes ?? "";

    public IReadOnlyList<CheckRow> Checks { get; } = [.. candidate.Checks.Select(c => new CheckRow(c))];
}

public sealed class CheckRow(FeatureCheck check)
{
    public string Feature => check.Feature;

    public string Measured => check.Measured;

    public string Expected => check.Expected;

    public string FitText => check.Fit >= 0.8 ? "✓" : check.Fit >= 0.4 ? "~" : "✗";
}

/// <summary>A row of the activity log.</summary>
public sealed class ActivityRow(ActivityEntry entry)
{
    public string TimeText { get; } = entry.Time.UtcDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string FrequencyText { get; } = (entry.FrequencyHz / 1e3).ToString("0.0", CultureInfo.InvariantCulture);

    public string Name { get; } = entry.Name + (entry.Confirmed ? " ✓" : "");

    public string ConfidenceText { get; } = $"{entry.Confidence:P0}";

    public string SnrText { get; } = $"{entry.SnrDb:0}";

    public string Source { get; } = entry.Source;
}

public sealed partial class IdentifierViewModel : ObservableObject
{
    private const int ActivityShown = 300;

    private readonly SignalIdentifier _identifier;
    private readonly ReceiverService _receiver;
    private readonly DecoderEngine _engine;
    private readonly ISettingsService _settings;
    private readonly IFrequencyDatabase _frequencies;
    private readonly ActivityLog _activity;
    private readonly MasterLog _masterLog;
    private readonly SignalTracker _tracker;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _watch;
    private CancellationTokenSource? _work;
    private readonly List<Identification> _recent = [];

    /// <summary>The last few captures and what was identified on each, for saving them as SigMF.</summary>
    private readonly List<(SignalCapture Capture, List<Identification> Results)> _captures = [];

    private const int CapturesKept = 5;

    /// <summary>How long a signal stays labelled on the spectrum.</summary>
    private static readonly TimeSpan LabelFor = TimeSpan.FromMinutes(30);

    public IdentifierViewModel(SignalIdentifier identifier, ReceiverService receiver, DecoderEngine engine, ISettingsService settings,
        IFrequencyDatabase frequencies, ActivityLog activity, MasterLog masterLog, SignalTracker tracker)
    {
        _tracker = tracker;
        _masterLog = masterLog;
        _identifier = identifier;
        _receiver = receiver;
        _engine = engine;
        _settings = settings;
        _frequencies = frequencies;
        _activity = activity;

        var s = settings.Current.Identifier;
        _captureSeconds = s.CaptureSeconds;
        _autoDecode = s.AutoDecode;
        _saveCaptures = s.SaveCaptures;
        _watchMinutes = s.WatchMinutes;
        _dwellSeconds = s.DwellSeconds;
        _scanList = string.Join(", ", s.ScanFrequenciesKhz.Select(k => k.ToString("0.###", CultureInfo.InvariantCulture)));

        foreach (var e in activity.Entries.TakeLast(ActivityShown).Reverse())
        {
            Activity.Add(new ActivityRow(e));
        }

        activity.Added += (_, e) => _dispatcher.InvokeAsync(() =>
        {
            Activity.Insert(0, new ActivityRow(e));
            while (Activity.Count > ActivityShown)
            {
                Activity.RemoveAt(Activity.Count - 1);
            }

            OnPropertyChanged(nameof(ByHourText));
        });

        receiver.Changed += (_, _) => _dispatcher.InvokeAsync(RefreshStreams);
        _watch = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _watch.Tick += async (_, _) =>
        {
            if (!IsBusy)
            {
                await FindSignalsAsync();
            }
        };
        RefreshStreams();
    }

    /// <summary>Asks the main window to show the identifier page.</summary>
    public event EventHandler? ShowRequested;

    /// <summary>Asks the main window to show a track (its id) on the Tracked Signals page.</summary>
    public event EventHandler<string>? ShowTrackRequested;

    public ObservableCollection<ReceiverStream> Streams { get; } = [];

    public ObservableCollection<IdentifiedSignalRow> Signals { get; } = [];

    public ObservableCollection<CandidateRow> Candidates { get; } = [];

    public ObservableCollection<ActivityRow> Activity { get; } = [];

    [ObservableProperty]
    private ReceiverStream? _selectedStream;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCaptureCommand), nameof(TrackSignalCommand))]
    private IdentifiedSignalRow? _selectedSignal;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DecodeCommand))]
    private CandidateRow? _selectedCandidate;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FindSignalsCommand), nameof(StartScanCommand), nameof(StopCommand), nameof(IdentifyRecordingCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = "Find signals captures a few seconds of the stream, finds what is on it and identifies each signal.";

    [ObservableProperty]
    private double _captureSeconds;

    [ObservableProperty]
    private bool _autoDecode;

    [ObservableProperty]
    private bool _saveCaptures;

    [ObservableProperty]
    private bool _watching;

    [ObservableProperty]
    private double _watchMinutes;

    [ObservableProperty]
    private string _scanList;

    [ObservableProperty]
    private double _dwellSeconds;

    public bool HasNoSignals => Signals.Count == 0;

    /// <summary>Signals found on a stream in the last half hour, newest per band: labels for the spectrum (UI thread).</summary>
    public IReadOnlyList<Identification> RecentOn(string source)
    {
        var cutoff = DateTimeOffset.UtcNow - LabelFor;
        _recent.RemoveAll(r => r.Time < cutoff);
        return [.. _recent.Where(r => r.Source == source)];
    }

    /// <summary>Signals heard by UTC hour (activity log), one line per type and frequency.</summary>
    public string ByHourText
    {
        get
        {
            var rows = _activity.ByHour();
            if (rows.Count == 0)
            {
                return "Nothing logged yet.";
            }

            var text = new StringBuilder("kHz        type                      UTC 00 . . . . . 06 . . . . . 12 . . . . . 18 . . . . .\n");
            foreach (var (name, khz, hours) in rows.Take(200))
            {
                var bars = string.Concat(hours.Select(h => h == 0 ? " ·" : h < 10 ? $" {h}" : " +"));
                text.Append(CultureInfo.InvariantCulture, $"{khz,-10:0} {Trim(name, 25),-25}    {bars}\n");
            }

            return text.ToString();
        }
    }

    private static string Trim(string s, int length) => s.Length <= length ? s : s[..(length - 1)] + "…";

    partial void OnSelectedSignalChanged(IdentifiedSignalRow? value)
    {
        Candidates.Clear();
        foreach (var c in value?.Result.Candidates.Take(8) ?? [])
        {
            Candidates.Add(new CandidateRow(c));
        }

        SelectedCandidate = Candidates.FirstOrDefault();
    }

    partial void OnCaptureSecondsChanged(double value) => Save(s => s.CaptureSeconds = Math.Clamp(value, 2, 60));

    partial void OnAutoDecodeChanged(bool value) => Save(s => s.AutoDecode = value);

    partial void OnSaveCapturesChanged(bool value) => Save(s => s.SaveCaptures = value);

    partial void OnWatchMinutesChanged(double value)
    {
        Save(s => s.WatchMinutes = Math.Clamp(value, 0.5, 60));
        _watch.Interval = TimeSpan.FromMinutes(Math.Clamp(value, 0.5, 60));
    }

    partial void OnDwellSecondsChanged(double value) => Save(s => s.DwellSeconds = Math.Clamp(value, 4, 120));

    partial void OnWatchingChanged(bool value)
    {
        _watch.Interval = TimeSpan.FromMinutes(Math.Clamp(WatchMinutes, 0.5, 60));
        if (value)
        {
            _watch.Start();
            if (!IsBusy)
            {
                _ = FindSignalsAsync();
            }
        }
        else
        {
            _watch.Stop();
        }
    }

    private void Save(Action<IdentifierSettings> change)
    {
        change(_settings.Current.Identifier);
        _settings.Save();
    }

    private void RefreshStreams()
    {
        var streams = _receiver.Streams.Where(s => s.Source.Kind == SampleKind.Complex).ToList();
        foreach (var gone in Streams.Except(streams).ToList())
        {
            Streams.Remove(gone);
        }

        foreach (var s in streams.Except(Streams).ToList())
        {
            Streams.Add(s);
        }

        if (SelectedStream is null || !Streams.Contains(SelectedStream))
        {
            SelectedStream = Streams.FirstOrDefault();
        }
    }

    private bool CanStart() => !IsBusy;

    /// <summary>Captures the stream, finds every signal on it and identifies each.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task FindSignalsAsync()
    {
        if (SelectedStream is not { } stream)
        {
            Status = "No I/Q stream running: start a DAX IQ stream or a playback on the Receiver page.";
            return;
        }

        await RunAsync(async ct =>
        {
            var half = stream.Source.SampleRate / 2;
            var capture = await CaptureAsync(stream, SecondsFor(CaptureSeconds, stream.Source.CenterFrequencyHz - half, stream.Source.CenterFrequencyHz + half), ct);
            var count = await SearchAsync(capture, ct);
            SelectedSignal ??= Signals.FirstOrDefault();
            Status = (count == 0
                ? $"No signals found in {capture.Seconds:0} s of {stream.Name}."
                : $"{count} signal{(count == 1 ? "" : "s")} found in {capture.Seconds:0} s of {stream.Name} ({capture.LowHz / 1e3:0.0}–{capture.HighHz / 1e3:0.0} kHz).")
                + await AutoSaveAsync(capture);
        });
    }

    /// <summary>Finds the signals on a capture and identifies the strongest 25; returns how many were found.</summary>
    private async Task<int> SearchAsync(SignalCapture capture, CancellationToken ct)
    {
        Status = "Looking for signals…";
        var regions = await Task.Run(() => _identifier.Detect(capture), ct);
        var done = 0;
        foreach (var region in regions.OrderByDescending(r => r.SnrDb).Take(25))
        {
            ct.ThrowIfCancellationRequested();
            Status = $"Identifying {++done} of {Math.Min(regions.Count, 25)}: {region.CentreHz / 1e3:0.0} kHz…";
            Report(await Task.Run(() => _identifier.Identify(capture, region.LowHz, region.HighHz, probe: true, ct), ct), capture);
        }

        return regions.Count;
    }

    /// <summary>Finds and identifies the signals in a recording (its first minute at most).</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task IdentifyRecordingAsync()
    {
        var folder = RecordingFolder;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Identify the signals in a recording",
            Filter = "I/Q recordings (*.sigmf-meta;*.sigmf-data;*.cf32)|*.sigmf-meta;*.sigmf-data;*.cf32",
            InitialDirectory = Directory.Exists(folder) ? folder : null,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var name = Path.GetFileName(dialog.FileName);
        await RunAsync(async ct =>
        {
            SignalCapture capture;
            try
            {
                Status = $"Reading {name}…";
                capture = await Task.Run(() => CaptureRecording.Load(dialog.FileName), ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                Status = $"Cannot read {name}: {ex.Message}";
                return;
            }

            capture = capture with { Source = $"File {name}" };
            var count = await SearchAsync(capture, ct);
            SelectedSignal = Signals.FirstOrDefault();
            Status = count == 0
                ? $"No signals found in {capture.Seconds:0} s of {name}."
                : $"{count} signal{(count == 1 ? "" : "s")} found in {capture.Seconds:0} s of {name} ({capture.LowHz / 1e3:0.0}–{capture.HighHz / 1e3:0.0} kHz).";
        });
    }

    private string RecordingFolder => _settings.Current.Receiver.RecordingFolder is { Length: > 0 } f ? f : _receiver.DefaultRecordingFolder;

    private (SignalCapture Capture, List<Identification> Results)? CaptureOf(Identification result) =>
        _captures.FirstOrDefault(c => c.Results.Contains(result)) is { Capture: not null } found ? found : null;

    private bool CanSaveCapture() => SelectedSignal is { } row && CaptureOf(row.Result) is not null;

    /// <summary>Saves the selected signal's capture as SigMF, labelled with everything identified on it.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveCapture))]
    private async Task SaveCaptureAsync()
    {
        if (SelectedSignal is { } row && CaptureOf(row.Result) is { } entry)
        {
            Status = "Saving the capture…";
            Status = await SaveCoreAsync(entry.Capture, entry.Results);
        }
    }

    /// <summary>With "Save every capture" on: saves a capture that held signals; returns a note for the status line.</summary>
    private async Task<string> AutoSaveAsync(SignalCapture capture) =>
        SaveCaptures && _captures.FirstOrDefault(c => c.Capture == capture).Results is { } results && results.Any(r => !r.OnlyNoiseFloor)
            ? " " + await SaveCoreAsync(capture, results)
            : "";

    /// <summary>Writes the capture off the UI thread: a minute of 192 kHz I/Q is about 90 MB.</summary>
    private async Task<string> SaveCoreAsync(SignalCapture capture, List<Identification> results)
    {
        var folder = RecordingFolder;
        List<Identification> labels = [.. results]; // the UI thread may add to the list meanwhile
        try
        {
            var path = await Task.Run(() => CaptureRecording.Save(capture, labels, folder));
            var labelled = labels.Count(r => !r.OnlyNoiseFloor);
            return $"Saved {Path.GetFileName(SigMfMeta.BasePath(path))} (SigMF, {labelled} signal{(labelled == 1 ? "" : "s")} labelled).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The capture could not be saved: {ex.Message}";
        }
    }

    /// <summary>Identifies one band, picked on the waterfall: a drag gives the band, a click the signal under it.</summary>
    public async Task IdentifyAsync(ReceiverStream stream, double lowHz, double highHz, bool exact)
    {
        ShowRequested?.Invoke(this, EventArgs.Empty);
        if (IsBusy)
        {
            Status = "Busy: wait for the current search, or stop it.";
            return;
        }

        if (stream.Source.Kind != SampleKind.Complex)
        {
            Status = "The identifier needs an I/Q stream (DAX IQ or a recording).";
            return;
        }

        SelectedStream = stream;
        await RunAsync(async ct =>
        {
            var capture = await CaptureAsync(stream, SecondsFor(CaptureSeconds, lowHz, highHz), ct);
            var note = "";
            if (!exact)
            {
                // A click: the detected signal under it, else the nearest one within a near miss,
                // else up to 2 kHz of what is there, stopping short of any signal beside it
                // (a band reaching into a neighbour would be taken for a mix of both).
                var centre = (lowHz + highHz) / 2;
                Status = "Looking for the signal under the click…";
                var regions = await Task.Run(() => _identifier.Detect(capture), ct);
                var hit = regions.Where(r => r.LowHz <= centre && r.HighHz >= centre).OrderBy(r => r.WidthHz).FirstOrDefault();
                if (hit is null && regions.Select(r => (Region: r, Gap: Math.Max(r.LowHz - centre, centre - r.HighHz)))
                        .Where(x => x.Gap <= ClickSnapHz).OrderBy(x => x.Gap).FirstOrDefault() is { Region: { } near } nearest)
                {
                    hit = near;
                    note = $" (nearest signal, {nearest.Gap:0} Hz from the click)";
                }

                if (hit is not null)
                {
                    (lowHz, highHz) = (hit.LowHz, hit.HighHz);
                }
                else
                {
                    (lowHz, highHz) = (centre - 1000, centre + 1000);
                    foreach (var r in regions)
                    {
                        lowHz = r.HighHz < centre ? Math.Max(lowHz, r.HighHz) : lowHz;
                        highHz = r.LowHz > centre ? Math.Min(highHz, r.LowHz) : highHz;
                    }

                    note = " (no signal found at the click)";
                }
            }

            Status = $"Identifying {lowHz / 1e3:0.000}–{highHz / 1e3:0.000} kHz{note}…";
            var result = await Task.Run(() => _identifier.Identify(capture, lowHz, highHz, probe: true, ct), ct);
            Report(result, capture);
            SelectedSignal = Signals.FirstOrDefault();
            Status = Describe(result) + note + await AutoSaveAsync(capture);
        });
    }

    /// <summary>A click this close to a detected signal identifies that signal.</summary>
    private const double ClickSnapHz = 1500;

    private static string Describe(Identification r) => r.AnnouncedName is { } announced
        ? $"{r.ModeTag!.FrequencyHz / 1e3:0.000} kHz: {announced}, named by the station's RS-ID tag."
        : r.Link11 is { } net && r.Best?.Signature.Id == SignalIdentifier.Link11ClewId
        ? $"{r.Features.CentreHz / 1e3:0.000} kHz: Link-11 CLEW, {(net.Fast ? "fast" : "slow")} ({net.FrameRate:0.##} frames/s), dial {net.DialHz / 1e3:0.000} kHz USB, found by its preamble."
        : r.Best is not { } b
        ? r.OnlyNoiseFloor
            ? $"{(r.LowHz + r.HighHz) / 2e3:0.000} kHz: nothing above the noise floor."
            : "Nothing recognisable."
        : $"{r.Features.CentreHz / 1e3:0.000} kHz: {b.Signature.Name}, {b.Confidence:P0}" + (r.Confirmed ? ", confirmed by a trial decode." : ".");

    /// <summary>Steps the pan through the scan list, searching each frequency.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartScanAsync()
    {
        var list = ParseList(ScanList);
        Save(s => s.ScanFrequenciesKhz = list);
        if (list.Count == 0)
        {
            Status = "Enter pan centres to scan, in kHz, separated by commas.";
            return;
        }

        if (SelectedStream is not { CanRetune: true } stream)
        {
            Status = "The scanner needs a FlexRadio DAX IQ stream it can retune.";
            return;
        }

        await RunAsync(async ct =>
        {
            for (var pass = 1; !ct.IsCancellationRequested; pass++)
            {
                foreach (var khz in list)
                {
                    ct.ThrowIfCancellationRequested();
                    Status = $"Scan pass {pass}: tuning to {khz:0.0} kHz…";
                    if (await _receiver.RetuneAsync(stream, khz * 1e3, ct) is { } error)
                    {
                        Status = $"Scan stopped: could not tune to {khz:0.0} kHz ({error}).";
                        return;
                    }

                    // Let the pan settle and the old samples drain, then capture for the rest of the dwell.
                    await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
                    var half = stream.Source.SampleRate / 2;
                    var capture = await CaptureAsync(stream, SecondsFor(Math.Max(4, DwellSeconds - 1.5), (khz * 1e3) - half, (khz * 1e3) + half), ct);
                    var regions = await Task.Run(() => _identifier.Detect(capture), ct);
                    foreach (var region in regions.OrderByDescending(r => r.SnrDb).Take(15))
                    {
                        ct.ThrowIfCancellationRequested();
                        Status = $"Scan pass {pass}, {khz:0.0} kHz: identifying {region.CentreHz / 1e3:0.0} kHz…";
                        Report(await Task.Run(() => _identifier.Identify(capture, region.LowHz, region.HighHz, probe: true, ct), ct), capture);
                    }

                    if (await AutoSaveAsync(capture) is { Length: > 0 } saved)
                    {
                        Status = $"Scan pass {pass}, {khz:0.0} kHz:{saved}";
                    }
                }
            }
        });
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Stop() => _work?.Cancel();

    private bool CanDecode() => SelectedCandidate?.Candidate.Signature.ModeId is { } id && _engine.FindMode(id) is not null && SelectedSignal is not null;

    /// <summary>Adds a channel of the selected candidate's mode on the signal.</summary>
    [RelayCommand(CanExecute = nameof(CanDecode))]
    private void Decode()
    {
        if (SelectedSignal is { } row && SelectedCandidate?.Candidate is { } c)
        {
            Status = AddChannel(row.Result, c) ?? Status;
        }
    }

    private bool CanTrack() => SelectedSignal is { Result.OnlyNoiseFloor: false };

    /// <summary>Shows the selected signal's track, opening one for it if it has none.</summary>
    [RelayCommand(CanExecute = nameof(CanTrack))]
    private void TrackSignal()
    {
        if (SelectedSignal is not { } row)
        {
            return;
        }

        var track = row.Tracked?.Track is { } t && _tracker.Find(t.Id) is { } existing ? existing : _tracker.Track(row.Result);
        if (row.Tracked is null)
        {
            row.Tracked = new TrackResult(track, true, 1);
            // Replaced so the list shows it (rows do not notify).
            var i = Signals.IndexOf(row);
            Signals[i] = new IdentifiedSignalRow(row.Result, row.Tracked);
            SelectedSignal = Signals[i];
        }

        Status = $"Tracking {track.Name}.";
        ShowTrackRequested?.Invoke(this, track.Id);
    }

    [RelayCommand]
    private void Clear()
    {
        Signals.Clear();
        Candidates.Clear();
        _recent.Clear();
        _captures.Clear();
        OnPropertyChanged(nameof(HasNoSignals));
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        IsBusy = true;
        _work = new CancellationTokenSource();
        try
        {
            await work(_work.Token);
        }
        catch (OperationCanceledException)
        {
            Status = "Stopped.";
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
        }
        finally
        {
            _work.Dispose();
            _work = null;
            IsBusy = false;
        }
    }

    private void Report(Identification result, SignalCapture capture)
    {
        // Kept with its capture (the last few only: a capture holds seconds of wideband I/Q).
        var entry = _captures.FirstOrDefault(c => c.Capture == capture);
        if (entry.Capture is null)
        {
            entry = (capture, []);
            _captures.Add(entry);
            if (_captures.Count > CapturesKept)
            {
                _captures.RemoveAt(0);
            }
        }

        entry.Results.Add(result);

        // A signal the identifier cannot name opens a track; one a track's rule takes is counted against it.
        var tracked = _tracker.Observe(result);
        Signals.Insert(0, new IdentifiedSignalRow(result, tracked));
        while (Signals.Count > 200)
        {
            Signals.RemoveAt(Signals.Count - 1);
        }

        OnPropertyChanged(nameof(HasNoSignals));

        // A newer look at the same band replaces the older label.
        var centre = result.Features.CentreHz;
        _recent.RemoveAll(r => r.Source == result.Source && r.LowHz <= centre && r.HighHz >= centre);
        _recent.Add(result);

        if (result.Best is { } best && best.Confidence >= 0.2)
        {
            _activity.Add(new ActivityEntry(result.Time, result.Source, result.Features.CentreHz, result.Features.BandwidthHz,
                result.Features.SnrDb, best.Signature.Id, best.Signature.Name, best.Confidence, result.Confirmed));

            // In the master log under its mode when it has a decoder, so it sits with that mode's decodes.
            // Birdies, spurs, plain carriers and noise are not signals heard: they stay out of it.
            var mode = best.Signature.ModeId is { } id ? _engine.FindMode(id) : null;
            // Nor is anything found on the simulated band.
            if (best.Signature.Category is not (ModeCategory.Interference or ModeCategory.Test) && !SimulatedStream.Is(result.Source))
            {
                _masterLog.Add(new LogEntry(result.Time, mode?.Id ?? best.Signature.Id, mode?.DisplayName ?? best.Signature.Name,
                    result.Features.CentreHz, result.Source, LogOrigin.Identified,
                    $"{best.Signature.Name}, {best.Confidence:P0}{(result.Confirmed ? ", confirmed by a trial decode" : "")}, {result.Features.BandwidthHz:0} Hz wide",
                    result.Features.SnrDb));
            }
        }

        if (AutoDecode && result.Confirmed && result.Best is { } confirmed)
        {
            AddChannel(result, confirmed);
        }
    }

    /// <summary>A channel of the candidate's mode at its published frequency, unless one is there already.</summary>
    private string? AddChannel(Identification result, Candidate candidate)
    {
        if (candidate.Signature.ModeId is not { } id || _engine.FindMode(id) is not { } mode)
        {
            return null;
        }

        var known = _frequencies.Between(result.Features.CentreHz - 5000, result.Features.CentreHz + 5000);
        var published = candidate.Probe?.PublishedHz ?? SignalIdentifier.PublishedFor(mode, result.Features, known);
        if (_engine.GetChannelStatuses().Any(c => c.ModeId == id && Math.Abs(c.FrequencyHz - published) < 100))
        {
            return $"{mode.DisplayName} is already decoded on {published / 1e3:0.0##} kHz.";
        }

        _engine.AddChannel(id, published);
        return $"Added a {mode.DisplayName} channel on {published / 1e3:0.0##} kHz.";
    }

    /// <summary>
    /// The capture length set, or longer where a mode sent in UTC slots has a frequency in the
    /// band: a trial decode of FT8 needs 26 s to be sure of holding a transmission, FT4 12 s.
    /// </summary>
    private double SecondsFor(double seconds, double lowHz, double highHz) => Math.Max(seconds, _identifier.CaptureSecondsFor(lowHz, highHz));

    /// <summary>The next <paramref name="seconds"/> of a stream (restarted if the stream is retuned meanwhile).</summary>
    private async Task<SignalCapture> CaptureAsync(ReceiverStream stream, double seconds, CancellationToken ct)
    {
        Status = $"Capturing {seconds:0} s of {stream.Name}…";
        var done = new TaskCompletionSource<SignalCapture>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = new List<float[]>();
        double rate = 0, centre = 0;
        long pairs = 0;
        DateTimeOffset start = default;
        using var subscription = stream.FanOut.Subscribe(block =>
        {
            if (done.Task.IsCompleted || block.Kind != SampleKind.Complex)
            {
                return;
            }

            if (blocks.Count == 0 || block.SampleRate != rate || block.CenterFrequencyHz != centre)
            {
                blocks.Clear();
                pairs = 0;
                rate = block.SampleRate;
                centre = block.CenterFrequencyHz;
                start = block.ReceivedAt - TimeSpan.FromSeconds(block.SampleCount / block.SampleRate);
            }

            blocks.Add((float[])block.Samples.Clone());
            pairs += block.SampleCount;
            if (pairs >= seconds * rate)
            {
                var samples = new float[2 * pairs];
                var at = 0;
                foreach (var b in blocks)
                {
                    b.CopyTo(samples, at);
                    at += b.Length;
                }

                done.TrySetResult(new SignalCapture(samples, rate, centre, start, stream.Name));
            }
        });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds + 15));
        await using (timeout.Token.Register(() => done.TrySetCanceled()))
        {
            try
            {
                return await done.Task;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"No samples from {stream.Name}: is it running?");
            }
        }
    }

    private static List<double> ParseList(string text) =>
        [.. text.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(v => v is > 100 and < 60_000)];
}
