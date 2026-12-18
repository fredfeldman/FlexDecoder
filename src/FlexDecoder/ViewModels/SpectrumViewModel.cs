using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Controls;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Engine;
using FlexDecoder.Identify;
using FlexDecoder.Services;
using FlexDecoder.Signal;

namespace FlexDecoder.ViewModels;

/// <summary>
/// Spectrum and waterfall of one stream: picks the stream, computes spectra off the UI thread,
/// works out the markers, and turns a click into a channel, a bookmark or a retune.
/// </summary>
public sealed partial class SpectrumViewModel : ObservableObject
{
    private readonly IdentifierViewModel _identifier;
    private readonly ReceiverService _receiver;
    private readonly DecoderEngine _engine;
    private readonly IFrequencyDatabase _frequencies;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private IDisposable? _subscription;
    private SpectrumAnalyzer _analyzer = new();
    private int _framePending;
    private bool _active;

    public SpectrumViewModel(ReceiverService receiver, DecoderEngine engine, IFrequencyDatabase frequencies, ISettingsService settings,
        IdentifierViewModel identifier)
    {
        _identifier = identifier;
        _receiver = receiver;
        _engine = engine;
        _frequencies = frequencies;
        _settings = settings;
        _floorDb = settings.Current.Spectrum.FloorDb;
        _rangeDb = settings.Current.Spectrum.RangeDb;
        _autoFloor = settings.Current.Spectrum.AutoFloor;
        Modes = engine.Modes;
        _selectedMode = Modes.FirstOrDefault();
        _receiver.Changed += (_, _) => _dispatcher.InvokeAsync(RefreshStreams);
        RefreshStreams();
    }

    /// <summary>Raised on the UI thread with each new spectrum of the selected stream.</summary>
    public event EventHandler<SpectrumFrame>? FrameReady;

    /// <summary>Raised when the selected stream changes, so the view can clear.</summary>
    public event EventHandler? StreamSwitched;

    public ObservableCollection<ReceiverStream> Streams { get; } = [];

    public IReadOnlyList<IDecoderMode> Modes { get; }

    [ObservableProperty]
    private ReceiverStream? _selectedStream;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddChannelCommand))]
    private IDecoderMode? _selectedMode;

    [ObservableProperty]
    private double _floorDb;

    [ObservableProperty]
    private double _rangeDb;

    [ObservableProperty]
    private bool _autoFloor;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddChannelCommand), nameof(RetuneCommand), nameof(BookmarkCommand), nameof(IdentifyCommand))]
    private double? _cursorHz;

    private (double Low, double High)? _selection;

    [ObservableProperty]
    private string _cursorText = "Click the waterfall to pick a frequency; drag to select a band.";

    [ObservableProperty]
    private string _nearbyText = "";

    [ObservableProperty]
    private string _bookmarkName = "";

    [ObservableProperty]
    private string _message = "";

    public bool HasNoStreams => Streams.Count == 0;

    partial void OnSelectedStreamChanged(ReceiverStream? value)
    {
        Subscribe();
        StreamSwitched?.Invoke(this, EventArgs.Empty);
    }

    partial void OnFloorDbChanged(double value) => SaveDisplay();

    partial void OnRangeDbChanged(double value) => SaveDisplay();

    partial void OnAutoFloorChanged(bool value) => SaveDisplay();

    private void SaveDisplay()
    {
        var s = _settings.Current.Spectrum;
        s.FloorDb = FloorDb;
        s.RangeDb = RangeDb;
        s.AutoFloor = AutoFloor;
        _settings.Save();
    }

    /// <summary>Starts computing spectra (the page is showing).</summary>
    public void Activate()
    {
        _active = true;
        RefreshStreams();
        Subscribe();
    }

    /// <summary>Stops computing spectra (the page is hidden).</summary>
    public void Deactivate()
    {
        _active = false;
        Subscribe();
    }

    private void RefreshStreams()
    {
        var streams = _receiver.Streams;
        for (var i = Streams.Count - 1; i >= 0; i--)
        {
            if (!streams.Contains(Streams[i]))
            {
                Streams.RemoveAt(i);
            }
        }

        foreach (var s in streams.Where(s => !Streams.Contains(s)))
        {
            Streams.Add(s);
        }

        if (SelectedStream is null || !Streams.Contains(SelectedStream))
        {
            SelectedStream = Streams.FirstOrDefault();
        }

        OnPropertyChanged(nameof(HasNoStreams));
    }

    private void Subscribe()
    {
        _subscription?.Dispose();
        _subscription = null;
        if (!_active || SelectedStream is not { } stream)
        {
            return;
        }

        var analyzer = _analyzer = new SpectrumAnalyzer(4096, framesPerSecond: 15, averaging: 2);
        _subscription = stream.FanOut.Subscribe(block =>
        {
            foreach (var frame in analyzer.Process(block.Samples, block.Kind == SampleKind.Complex, block.SampleRate, block.CenterFrequencyHz))
            {
                // Drop frames while the UI is still drawing the last one.
                if (Interlocked.Exchange(ref _framePending, 1) == 0)
                {
                    _dispatcher.InvokeAsync(() =>
                    {
                        Interlocked.Exchange(ref _framePending, 0);
                        if (ReferenceEquals(analyzer, _analyzer))
                        {
                            FrameReady?.Invoke(this, frame);
                        }
                    }, DispatcherPriority.Render);
                }
            }
        });
    }

    /// <summary>Markers for the span shown: known frequencies and configured channels.</summary>
    public IReadOnlyList<SpectrumMarker> MarkersFor(double lowHz, double highHz)
    {
        var markers = new List<SpectrumMarker>();
        foreach (var f in _frequencies.Between(lowHz - 5000, highHz + 5000))
        {
            markers.Add(new SpectrumMarker(f.CentreHz - (f.BandwidthHz / 2), f.CentreHz + (f.BandwidthHz / 2),
                KnownLabel(f.ModeId, f.Name), MarkerKind.Known));
        }

        foreach (var c in _engine.GetChannelStatuses())
        {
            if (_engine.FindMode(c.ModeId) is not { } mode)
            {
                continue;
            }

            var low = mode.Channel.LowHz(c.FrequencyHz);
            var high = mode.Channel.HighHz(c.FrequencyHz);
            if (high < lowHz || low > highHz)
            {
                continue;
            }

            markers.Add(new SpectrumMarker(low, high, $"▶ {mode.DisplayName} {c.FrequencyHz / 1e3:0.0##}",
                c.State == ChannelState.Running ? MarkerKind.ActiveChannel : MarkerKind.IdleChannel));
        }

        if (SelectedStream is { } stream)
        {
            foreach (var r in _identifier.RecentOn(stream.Name).Where(r => r.HighHz >= lowHz && r.LowHz <= highHz))
            {
                markers.Add(new SpectrumMarker(r.LowHz, r.HighHz, IdentifiedLabel(r), MarkerKind.Identified));
            }
        }

        return markers;
    }

    /// <summary>"✓ RTTY 45.45 Bd / 170 Hz" when a trial decode confirmed it, else "? STANAG 4285 53%".</summary>
    private static string IdentifiedLabel(Identification r) => r.AnnouncedName is { } announced ? $"✓ {announced}" : r.Best switch
    {
        { } b when r.Confirmed => $"✓ {b.Signature.Name}",
        { Confidence: >= 0.2 } b => $"? {b.Signature.Name} {b.Confidence:P0}",
        _ => "? unknown",
    };

    /// <summary>"HFDL Albrook" for a name that already starts with its mode, else "NAVTEX Niton".</summary>
    private static string KnownLabel(string modeId, string name) =>
        name.StartsWith(modeId, StringComparison.OrdinalIgnoreCase) ? name : $"{modeId.ToUpperInvariant()} {name}";

    /// <summary>Called by the view when the user clicks or selects.</summary>
    public void SetCursor(double? hz, (double Low, double High)? selection)
    {
        _selection = selection;
        CursorHz = hz;
        if (hz is not { } f)
        {
            CursorText = "Click the waterfall to pick a frequency; drag to select a band.";
            NearbyText = "";
            return;
        }

        CursorText = selection is { } s
            ? $"{s.Low / 1e3:N3} – {s.High / 1e3:N3} kHz ({s.High - s.Low:N0} Hz wide)"
            : $"{f / 1e3:N3} kHz";
        var near = _frequencies.All
            .Where(k => Math.Abs(k.CentreHz - f) <= Math.Max(500, k.BandwidthHz / 2))
            .OrderBy(k => Math.Abs(k.CentreHz - f))
            .Take(3)
            .Select(k => $"{KnownLabel(k.ModeId, k.Name)} ({k.FrequencyHz / 1e3:0.0##} kHz)");
        NearbyText = string.Join("; ", near);
        if (NearbyText.Length > 0)
        {
            NearbyText = "Near: " + NearbyText;
        }
    }

    private bool HasCursorAndMode() => CursorHz is not null && SelectedMode is not null;

    /// <summary>
    /// Adds a channel of the selected mode where the user clicked. The click marks the signal's
    /// centre; the channel is its published frequency, taken from a known frequency of that mode
    /// nearby, else the click less the mode's offset, rounded to 10 Hz.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasCursorAndMode))]
    private void AddChannel()
    {
        if (CursorHz is not { } hz || SelectedMode is not { } mode)
        {
            return;
        }

        var known = _frequencies.All
            .Where(k => k.ModeId == mode.Id && Math.Abs(k.CentreHz - hz) <= Math.Max(300, k.BandwidthHz / 2))
            .OrderBy(k => Math.Abs(k.CentreHz - hz))
            .FirstOrDefault();
        var published = known?.FrequencyHz ?? Math.Round((hz - mode.Channel.SignalOffsetHz) / 10) * 10;
        _engine.AddChannel(mode.Id, published);
        Message = $"Added {mode.DisplayName} on {published / 1e3:0.0##} kHz.";
    }

    private bool HasCursor() => CursorHz is not null;

    [RelayCommand(CanExecute = nameof(HasCursor))]
    private void Bookmark()
    {
        if (CursorHz is not { } hz)
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(BookmarkName) ? $"Bookmark {hz / 1e3:0.0} kHz" : BookmarkName.Trim();
        _frequencies.AddBookmark(new KnownFrequency(Math.Round(hz / 10) * 10, SelectedMode?.Id ?? "unknown", name,
            SelectedMode?.Category ?? ModeCategory.Utility, 0, 1000, IsBookmark: true));
        BookmarkName = "";
        Message = $"Bookmarked {name}.";
    }

    [RelayCommand(CanExecute = nameof(HasCursor))]
    private async Task RetuneAsync()
    {
        if (CursorHz is not { } hz || SelectedStream is not { } stream)
        {
            return;
        }

        if (!stream.CanRetune)
        {
            Message = "This stream cannot be retuned from here.";
            return;
        }

        // Audio streams are tuned by their dial: put the click 1.5 kHz up in the passband.
        var target = stream.Source.Kind == SampleKind.Real ? hz - 1500 : hz;
        var error = await _receiver.RetuneAsync(stream, target);
        Message = error ?? $"Retuning {stream.Name} to {target / 1e3:N3} kHz.";
    }

    /// <summary>Hands the selected band (or the signal under the click) to the signal identifier.</summary>
    [RelayCommand(CanExecute = nameof(HasCursor))]
    private async Task IdentifyAsync()
    {
        if (CursorHz is not { } hz || SelectedStream is not { } stream)
        {
            return;
        }

        if (_selection is { } s && s.High - s.Low >= 20)
        {
            await _identifier.IdentifyAsync(stream, s.Low, s.High, exact: true);
        }
        else
        {
            await _identifier.IdentifyAsync(stream, hz - 50, hz + 50, exact: false);
        }
    }

    public static string FormatKhz(double hz) => (hz / 1e3).ToString("N3", CultureInfo.CurrentCulture);
}
