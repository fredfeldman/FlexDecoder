using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class SpectrumPage : Page
{
    private readonly SpectrumViewModel _viewModel;
    private readonly DispatcherTimer _markerTimer;

    public SpectrumPage(SpectrumViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        ApplyDisplay();

        viewModel.FrameReady += (_, frame) => Waterfall.AddFrame(frame);
        viewModel.StreamSwitched += (_, _) => Waterfall.Clear();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SpectrumViewModel.FloorDb) or nameof(SpectrumViewModel.RangeDb) or nameof(SpectrumViewModel.AutoFloor))
            {
                ApplyDisplay();
            }
        };
        Waterfall.SpanChanged += (_, _) => UpdateMarkers();
        Waterfall.CursorChanged += (_, _) => viewModel.SetCursor(Waterfall.CursorHz, Waterfall.Selection);

        // Channel states change while the page is open; refresh the markers now and then.
        _markerTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => UpdateMarkers(), Dispatcher);
        Loaded += (_, _) =>
        {
            viewModel.Activate();
            _markerTimer.Start();
            UpdateMarkers();
        };
        Unloaded += (_, _) =>
        {
            viewModel.Deactivate();
            _markerTimer.Stop();
        };
    }

    private void ApplyDisplay()
    {
        Waterfall.FloorDb = _viewModel.FloorDb;
        Waterfall.RangeDb = _viewModel.RangeDb;
        Waterfall.AutoFloor = _viewModel.AutoFloor;
        Waterfall.InvalidateVisual();
    }

    private void UpdateMarkers()
    {
        if (Waterfall.HighHz > Waterfall.LowHz)
        {
            Waterfall.Markers = _viewModel.MarkersFor(Waterfall.LowHz, Waterfall.HighHz);
        }
    }
}
