using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Services;
using FlexDecoder.Signal;

namespace FlexDecoder.ViewModels;

/// <summary>
/// Spectrum analyser of one stream: calibrated traces (live, average, max and min hold) at a
/// chosen resolution, two markers with peak search, and the noise floor and the power and
/// occupied bandwidth of a selected band.
/// </summary>
public sealed partial class SpectrumAnalyzerViewModel : ObservableObject
{
    private const double FramesPerSecond = 10;

    private const string MarkerHint = "Click the trace for marker 1, Shift+click for marker 2, drag to measure a band. Wheel zooms; right-drag pans.";

    private readonly ReceiverService _receiver;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Stopwatch _readoutClock = Stopwatch.StartNew();
    private IDisposable? _subscription;
    private int _generation;
    private int _framePending;
    private bool _active;
    private double _viewLowHz;
    private double _viewHighHz;

    public SpectrumAnalyzerViewModel(ReceiverService receiver, ISettingsService settings)
    {
        _receiver = receiver;
        _settings = settings;
        var s = settings.Current.Analyzer;
        _fftSize = FftSizes.Contains(s.FftSize) ? s.FftSize : 8192;
        _averageCount = Math.Max(1, s.AverageCount);
        _refLevelDb = s.RefLevelDb;
        _dbPerDiv = DbPerDivOptions.Contains(s.DbPerDiv) ? s.DbPerDiv : 10;
        Traces.AverageCount = _averageCount;
        _receiver.Changed += (_, _) => _dispatcher.InvokeAsync(RefreshStreams);
        RefreshStreams();
    }

    /// <summary>Raised on the UI thread when the traces have a new frame.</summary>
    public event EventHandler? TracesUpdated;

    /// <summary>Raised when the stream or resolution changes and the traces start again.</summary>
    public event EventHandler? TracesCleared;

    public SpectrumTraces Traces { get; } = new();

    public ObservableCollection<ReceiverStream> Streams { get; } = [];

    public bool HasNoStreams => Streams.Count == 0;

    public IReadOnlyList<int> FftSizes { get; } = [1024, 2048, 4096, 8192, 16384, 32768, 65536];

    public IReadOnlyList<double> DbPerDivOptions { get; } = [1, 2, 5, 10, 20];

    public IReadOnlyList<int> AverageCounts { get; } = [4, 10, 20, 50, 100, 500];

    public IReadOnlyList<TraceKind> TraceKinds { get; } = Enum.GetValues<TraceKind>();

    [ObservableProperty]
    private ReceiverStream? _selectedStream;

    [ObservableProperty]
    private int _fftSize;

    [ObservableProperty]
    private int _averageCount;

    [ObservableProperty]
    private double _refLevelDb;

    [ObservableProperty]
    private double _dbPerDiv;

    [ObservableProperty]
    private bool _showLive = true;

    [ObservableProperty]
    private bool _showAverage;

    [ObservableProperty]
    private bool _showMaxHold;

    [ObservableProperty]
    private bool _showMinHold;

    /// <summary>The trace the markers and measurements read.</summary>
    [ObservableProperty]
    private TraceKind _measureTrace = TraceKind.Live;

    /// <summary>Stops updating the traces so they can be read at leisure.</summary>
    [ObservableProperty]
    private bool _hold;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearMarkersCommand))]
    private double? _marker1Hz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearMarkersCommand))]
    private double? _marker2Hz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearMarkersCommand))]
    private (double Low, double High)? _selection;

    [ObservableProperty]
    private string _resolutionText = "";

    [ObservableProperty]
    private string _marker1Text = MarkerHint;

    [ObservableProperty]
    private string _marker2Text = "";

    [ObservableProperty]
    private string _noiseText = "";

    [ObservableProperty]
    private string _bandText = "";

    partial void OnSelectedStreamChanged(ReceiverStream? value) => Restart();

    partial void OnFftSizeChanged(int value)
    {
        Save();
        Restart();
    }

    partial void OnAverageCountChanged(int value)
    {
        Traces.AverageCount = value;
        Save();
    }

    partial void OnRefLevelDbChanged(double value) => Save();

    partial void OnDbPerDivChanged(double value) => Save();

    partial void OnMeasureTraceChanged(TraceKind value) => UpdateReadouts();

    partial void OnMarker1HzChanged(double? value) => UpdateReadouts();

    partial void OnMarker2HzChanged(double? value) => UpdateReadouts();

    partial void OnSelectionChanged((double Low, double High)? value) => UpdateReadouts();

    private void Save()
    {
        var s = _settings.Current.Analyzer;
        s.FftSize = FftSize;
        s.AverageCount = AverageCount;
        s.RefLevelDb = RefLevelDb;
        s.DbPerDiv = DbPerDiv;
        _settings.Save();
    }

    /// <summary>Starts analysing (the page is showing).</summary>
    public void Activate()
    {
        _active = true;
        RefreshStreams();
        Subscribe();
    }

    /// <summary>Stops analysing (the page is hidden).</summary>
    public void Deactivate()
    {
        _active = false;
        Subscribe();
    }

    /// <summary>Called by the view when the span shown changes; peak search and the noise floor use it.</summary>
    public void SetView(double lowHz, double highHz)
    {
        (_viewLowHz, _viewHighHz) = (lowHz, highHz);
        UpdateReadouts();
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

    private void Restart()
    {
        Traces.Clear();
        Marker1Hz = Marker2Hz = null;
        Selection = null;
        TracesCleared?.Invoke(this, EventArgs.Empty);
        Subscribe();
        UpdateReadouts();
    }

    private void Subscribe()
    {
        _subscription?.Dispose();
        _subscription = null;
        var generation = ++_generation;
        if (!_active || SelectedStream is not { } stream)
        {
            return;
        }

        var fftSize = FftSize;
        SpectrumAnalyzer? analyzer = null;
        var rate = 0.0;
        _subscription = stream.FanOut.Subscribe(block =>
        {
            // Average enough FFTs to cover each frame period, so max hold misses no burst.
            if (analyzer is null || block.SampleRate != rate)
            {
                rate = block.SampleRate;
                var perFrame = (int)Math.Clamp(Math.Ceiling(rate / FramesPerSecond / fftSize), 1, 256);
                analyzer = new SpectrumAnalyzer(fftSize, FramesPerSecond, perFrame);
            }

            foreach (var frame in analyzer.Process(block.Samples, block.Kind == SampleKind.Complex, block.SampleRate, block.CenterFrequencyHz))
            {
                // Drop frames while the UI is still drawing the last one.
                if (Interlocked.Exchange(ref _framePending, 1) == 0)
                {
                    _dispatcher.InvokeAsync(() =>
                    {
                        Interlocked.Exchange(ref _framePending, 0);
                        if (generation == _generation)
                        {
                            OnFrame(frame);
                        }
                    }, DispatcherPriority.Render);
                }
            }
        });
    }

    private void OnFrame(SpectrumFrame frame)
    {
        // Held: keep the traces, but a restart (new stream or FFT size) still takes one frame.
        if (Hold && Traces.Live is not null)
        {
            return;
        }

        var last = Traces.Live;
        Traces.Add(frame);
        if (last is not null && (last.LowHz != frame.LowHz || last.HighHz != frame.HighHz))
        {
            // Retuned: markers and band no longer mean what they did.
            Marker1Hz = Marker2Hz = null;
            Selection = null;
        }

        TracesUpdated?.Invoke(this, EventArgs.Empty);

        // Readouts that change every frame cannot be read; four a second is plenty.
        if (_readoutClock.ElapsedMilliseconds >= 250)
        {
            _readoutClock.Restart();
            UpdateReadouts();
        }
    }

    private SpectrumFrame? Measured => Traces[MeasureTrace] ?? Traces.Live;

    private (double Low, double High) View(SpectrumFrame frame) =>
        _viewHighHz > _viewLowHz ? (Math.Max(frame.LowHz, _viewLowHz), Math.Min(frame.HighHz, _viewHighHz)) : (frame.LowHz, frame.HighHz);

    private void UpdateReadouts()
    {
        if (Measured is not { } f)
        {
            ResolutionText = SelectedStream is null ? "" : "Waiting for samples…";
            Marker1Text = MarkerHint;
            NoiseText = Marker2Text = BandText = "";
            return;
        }

        var (low, high) = View(f);
        ResolutionText = $"RBW {SpectrumMeasure.ResolutionBandwidthHz(f):N1} Hz · bin {f.BinWidthHz:N2} Hz · {f.PowerDb.Length:N0} bins · " +
            $"span {Khz(high - low)} kHz · {Traces.Frames:N0} frames";

        var noise = SpectrumMeasure.NoiseFloorDb(f, low, high);
        NoiseText = $"Noise floor {noise:N1} dBFS/bin, {SpectrumMeasure.DensityDbPerHz(f, noise):N1} dBFS/Hz (median of the span shown)";

        if (Marker1Hz is { } m1)
        {
            var level = SpectrumMeasure.LevelAt(f, m1);
            Marker1Text = $"M1  {Khz(m1)} kHz   {level:N1} dBFS   {level - noise:N1} dB over the noise";
        }
        else
        {
            Marker1Text = MarkerHint;
        }

        if (Marker2Hz is { } m2)
        {
            var level = SpectrumMeasure.LevelAt(f, m2);
            Marker2Text = Marker1Hz is { } r
                ? $"M2  {Khz(m2)} kHz   {level:N1} dBFS   Δ {SignedHz(m2 - r)}   {level - SpectrumMeasure.LevelAt(f, r):+0.0;−0.0} dB"
                : $"M2  {Khz(m2)} kHz   {level:N1} dBFS";
        }
        else
        {
            Marker2Text = "";
        }

        if (Selection is { } s)
        {
            var power = SpectrumMeasure.BandPowerDb(f, s.Low, s.High);
            var (obwLow, obwHigh) = SpectrumMeasure.OccupiedBandwidth(f, s.Low, s.High);
            var bandNoise = SpectrumMeasure.DensityDbPerHz(f, noise) + (10 * Math.Log10(Math.Max(1, s.High - s.Low)));
            BandText = $"Band {Khz(s.Low)} – {Khz(s.High)} kHz ({SignedHz(s.High - s.Low).TrimStart('+')}): power {power:N1} dBFS, " +
                $"{power - bandNoise:N1} dB over the noise in it · 99% occupied bandwidth {SignedHz(obwHigh - obwLow).TrimStart('+')} " +
                $"centred on {Khz((obwLow + obwHigh) / 2)} kHz";
        }
        else
        {
            BandText = "";
        }
    }

    /// <summary>Marker 1 to the strongest signal in the span shown.</summary>
    [RelayCommand]
    private void PeakSearch()
    {
        if (Measured is not { } f)
        {
            return;
        }

        var (low, high) = View(f);
        Marker1Hz = f.FrequencyOf(SpectrumMeasure.PeakBin(f, low, high));
    }

    /// <summary>Marker 1 to the next lower peak in the span shown.</summary>
    [RelayCommand]
    private void NextPeak()
    {
        if (Measured is not { } f)
        {
            return;
        }

        if (Marker1Hz is not { } m1)
        {
            PeakSearch();
            return;
        }

        var (low, high) = View(f);
        if (SpectrumMeasure.NextPeakBin(f, low, high, SpectrumMeasure.LevelAt(f, m1)) is { } bin)
        {
            Marker1Hz = f.FrequencyOf(bin);
        }
    }

    /// <summary>Marker 2 to where marker 1 is, so moving marker 1 reads a difference from here.</summary>
    [RelayCommand]
    private void SetReference()
    {
        if (Marker1Hz is { } m1)
        {
            Marker2Hz = m1;
        }
    }

    private bool HasMarkers() => Marker1Hz is not null || Marker2Hz is not null || Selection is not null;

    [RelayCommand(CanExecute = nameof(HasMarkers))]
    private void ClearMarkers()
    {
        Marker1Hz = Marker2Hz = null;
        Selection = null;
    }

    /// <summary>Starts the average and both holds again.</summary>
    [RelayCommand]
    private void ClearTraces()
    {
        Traces.Clear();
        TracesCleared?.Invoke(this, EventArgs.Empty);
        UpdateReadouts();
    }

    private static string Khz(double hz) => (hz / 1e3).ToString("N3");

    private static string SignedHz(double hz) =>
        Math.Abs(hz) >= 1000 ? $"{hz / 1e3:+0.000;−0.000} kHz" : $"{hz:+0.0;−0.0} Hz";
}
