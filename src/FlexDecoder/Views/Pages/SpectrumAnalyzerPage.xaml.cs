using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FlexDecoder.Controls;
using FlexDecoder.Dsp;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class SpectrumAnalyzerPage : Page
{
    private readonly SpectrumAnalyzerViewModel _viewModel;

    public SpectrumAnalyzerPage(SpectrumAnalyzerViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        LiveSwatch.Fill = new SolidColorBrush(SpectrumAnalyzerView.TraceColors[TraceKind.Live]);
        AverageSwatch.Fill = new SolidColorBrush(SpectrumAnalyzerView.TraceColors[TraceKind.Average]);
        MaxHoldSwatch.Fill = new SolidColorBrush(SpectrumAnalyzerView.TraceColors[TraceKind.MaxHold]);
        MinHoldSwatch.Fill = new SolidColorBrush(SpectrumAnalyzerView.TraceColors[TraceKind.MinHold]);
        ApplyDisplay();
        ApplyMarkers();

        viewModel.TracesUpdated += (_, _) => Analyzer.Update(viewModel.Traces);
        viewModel.TracesCleared += (_, _) => Analyzer.Update(viewModel.Traces);
        viewModel.PropertyChanged += OnViewModelChanged;
        Analyzer.MarkersChanged += (_, _) =>
        {
            viewModel.Marker1Hz = Analyzer.Marker1Hz;
            viewModel.Marker2Hz = Analyzer.Marker2Hz;
            viewModel.Selection = Analyzer.Selection;
        };
        Analyzer.ViewChanged += (_, _) => viewModel.SetView(Analyzer.ViewLowHz, Analyzer.ViewHighHz);

        Loaded += (_, _) => viewModel.Activate();
        Unloaded += (_, _) => viewModel.Deactivate();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SpectrumAnalyzerViewModel.RefLevelDb) or nameof(SpectrumAnalyzerViewModel.DbPerDiv)
                or nameof(SpectrumAnalyzerViewModel.ShowLive) or nameof(SpectrumAnalyzerViewModel.ShowAverage)
                or nameof(SpectrumAnalyzerViewModel.ShowMaxHold) or nameof(SpectrumAnalyzerViewModel.ShowMinHold)
                or nameof(SpectrumAnalyzerViewModel.MeasureTrace):
                ApplyDisplay();
                break;
            case nameof(SpectrumAnalyzerViewModel.Marker1Hz) or nameof(SpectrumAnalyzerViewModel.Marker2Hz)
                or nameof(SpectrumAnalyzerViewModel.Selection):
                ApplyMarkers();
                break;
        }
    }

    private void ApplyDisplay()
    {
        Analyzer.RefLevelDb = _viewModel.RefLevelDb;
        Analyzer.DbPerDiv = _viewModel.DbPerDiv;
        Analyzer.ShowLive = _viewModel.ShowLive;
        Analyzer.ShowAverage = _viewModel.ShowAverage;
        Analyzer.ShowMaxHold = _viewModel.ShowMaxHold;
        Analyzer.ShowMinHold = _viewModel.ShowMinHold;
        Analyzer.MeasureTrace = _viewModel.MeasureTrace;
        Analyzer.InvalidateVisual();
    }

    private void ApplyMarkers()
    {
        Analyzer.Marker1Hz = _viewModel.Marker1Hz;
        Analyzer.Marker2Hz = _viewModel.Marker2Hz;
        Analyzer.Selection = _viewModel.Selection;
    }

    private void OnZoomToBand(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Selection is { } band)
        {
            Analyzer.ZoomTo(band.Low, band.High);
        }
        else if (_viewModel.Marker1Hz is { } m1)
        {
            // A tenth of the span shown, centred on the marker.
            var half = (Analyzer.ViewHighHz - Analyzer.ViewLowHz) / 20;
            Analyzer.ZoomTo(m1 - half, m1 + half);
        }
    }

    private void OnFullSpan(object sender, RoutedEventArgs e) => Analyzer.ZoomToFit();
}
