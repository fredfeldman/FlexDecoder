using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FlexDecoder.Dsp;

namespace FlexDecoder.Controls;

/// <summary>
/// Spectrum analyser display: traces on a ten-by-ten graticule with a reference level and a scale
/// in dB per division, two markers and a measured band. Click places marker 1, Shift+click
/// marker 2, a drag selects a band; the wheel zooms about the pointer and a right-drag pans.
/// </summary>
public sealed class SpectrumAnalyzerView : FrameworkElement
{
    private const double LeftMargin = 52;
    private const double RightMargin = 10;
    private const double TopMargin = 10;
    private const double BottomMargin = 24;
    private const int Divisions = 10;

    private static readonly Typeface LabelFace = new("Segoe UI");
    private static readonly Brush Background = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18)));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen FramePen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)), 1));

    /// <summary>Colour of each trace, also used for the swatches on the page.</summary>
    public static readonly IReadOnlyDictionary<TraceKind, Color> TraceColors = new Dictionary<TraceKind, Color>
    {
        [TraceKind.Live] = Color.FromRgb(0x7F, 0xD8, 0xFF),
        [TraceKind.Average] = Color.FromRgb(0xF0, 0xE0, 0x30),
        [TraceKind.MaxHold] = Color.FromRgb(0xFF, 0x60, 0x40),
        [TraceKind.MinHold] = Color.FromRgb(0x4C, 0xD9, 0x64),
    };

    private SpectrumTraces? _traces;
    private double _spanLowHz;
    private double _spanHighHz;
    private double _viewLowHz;
    private double _viewHighHz;
    private double? _dragStartHz;
    private (double Low, double High)? _dragBand;
    private Point? _panStart;
    private (double Low, double High) _panView;
    private double? _marker1Hz;
    private double? _marker2Hz;
    private (double Low, double High)? _selection;

    public SpectrumAnalyzerView()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    /// <summary>Raised when the user places a marker or selects a band.</summary>
    public event EventHandler? MarkersChanged;

    /// <summary>Raised when the span shown changes (zoom, pan, or a new span from the stream).</summary>
    public event EventHandler? ViewChanged;

    /// <summary>Level at the top of the graticule, dBFS.</summary>
    public double RefLevelDb { get; set; } = -20;

    /// <summary>dB per vertical division.</summary>
    public double DbPerDiv { get; set; } = 10;

    public bool ShowLive { get; set; } = true;

    public bool ShowAverage { get; set; }

    public bool ShowMaxHold { get; set; }

    public bool ShowMinHold { get; set; }

    /// <summary>Trace the markers sit on.</summary>
    public TraceKind MeasureTrace { get; set; }

    public double ViewLowHz => _viewLowHz;

    public double ViewHighHz => _viewHighHz;

    public double? Marker1Hz
    {
        get => _marker1Hz;
        set
        {
            _marker1Hz = value;
            InvalidateVisual();
        }
    }

    public double? Marker2Hz
    {
        get => _marker2Hz;
        set
        {
            _marker2Hz = value;
            InvalidateVisual();
        }
    }

    public (double Low, double High)? Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            InvalidateVisual();
        }
    }

    /// <summary>Draws the traces as they are now; a new span from the stream shows it whole.</summary>
    public void Update(SpectrumTraces traces)
    {
        _traces = traces;
        if (traces.Live is { } live && (live.LowHz != _spanLowHz || live.HighHz != _spanHighHz))
        {
            (_spanLowHz, _spanHighHz) = (live.LowHz, live.HighHz);
            SetView(_spanLowHz, _spanHighHz);
        }

        InvalidateVisual();
    }

    /// <summary>Shows the whole span of the stream.</summary>
    public void ZoomToFit() => SetView(_spanLowHz, _spanHighHz);

    /// <summary>Shows the given band, with a little either side.</summary>
    public void ZoomTo(double lowHz, double highHz)
    {
        var margin = (highHz - lowHz) * 0.1;
        SetView(lowHz - margin, highHz + margin);
    }

    private void SetView(double lowHz, double highHz)
    {
        if (_spanHighHz <= _spanLowHz)
        {
            return;
        }

        var span = _spanHighHz - _spanLowHz;
        var binWidth = _traces?.Live?.BinWidthHz ?? (span / 1024);
        var width = Math.Clamp(highHz - lowHz, Math.Min(span, binWidth * 16), span);
        var low = Math.Clamp(lowHz, _spanLowHz, _spanHighHz - width);
        if ((low, low + width) == (_viewLowHz, _viewHighHz))
        {
            return;
        }

        (_viewLowHz, _viewHighHz) = (low, low + width);
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private Rect Plot => new(LeftMargin, TopMargin, Math.Max(1, ActualWidth - LeftMargin - RightMargin), Math.Max(1, ActualHeight - TopMargin - BottomMargin));

    private double XToHz(double x)
    {
        var plot = Plot;
        return _viewLowHz + ((_viewHighHz - _viewLowHz) * Math.Clamp((x - plot.Left) / plot.Width, 0, 1));
    }

    private double HzToX(double hz)
    {
        var plot = Plot;
        return plot.Left + ((hz - _viewLowHz) / Math.Max(1e-9, _viewHighHz - _viewLowHz) * plot.Width);
    }

    private double DbToY(double db)
    {
        var plot = Plot;
        var y = plot.Top + ((RefLevelDb - db) / (Math.Max(0.1, DbPerDiv) * Divisions) * plot.Height);
        return Math.Clamp(y, plot.Top, plot.Bottom);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var plot = Plot;
        dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
        DrawGraticule(dc, plot);

        if (_viewHighHz <= _viewLowHz || _traces?.Live is null)
        {
            var text = Label("Waiting for samples…", 14, Brushes.Gray);
            dc.DrawText(text, new Point(plot.Left + ((plot.Width - text.Width) / 2), plot.Top + ((plot.Height - text.Height) / 2)));
            return;
        }

        DrawFrequencyScale(dc, plot);
        dc.PushClip(new RectangleGeometry(plot));
        DrawBand(dc, plot, _dragBand ?? _selection);

        // Holds behind, live in front.
        DrawTrace(dc, plot, TraceKind.MinHold, ShowMinHold);
        DrawTrace(dc, plot, TraceKind.MaxHold, ShowMaxHold);
        DrawTrace(dc, plot, TraceKind.Average, ShowAverage);
        DrawTrace(dc, plot, TraceKind.Live, ShowLive);

        DrawMarker(dc, plot, _marker2Hz, "2", Color.FromRgb(0xFF, 0xB0, 0x40));
        DrawMarker(dc, plot, _marker1Hz, "1", Colors.White);
        dc.Pop();

        var reference = Label($"Ref {RefLevelDb:0.#} dBFS   {DbPerDiv:0.#} dB/div", 11, Brushes.Gainsboro);
        dc.DrawText(reference, new Point(plot.Right - reference.Width - 6, plot.Top + 4));
    }

    private void DrawGraticule(DrawingContext dc, Rect plot)
    {
        for (var i = 0; i <= Divisions; i++)
        {
            var y = plot.Top + (i * plot.Height / Divisions);
            var x = plot.Left + (i * plot.Width / Divisions);
            dc.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            dc.DrawLine(GridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));

            var text = Label((RefLevelDb - (i * DbPerDiv)).ToString("0.#", CultureInfo.CurrentCulture), 10, Brushes.Gray);
            dc.DrawText(text, new Point(plot.Left - text.Width - 6, y - (text.Height / 2)));
        }

        dc.DrawRectangle(null, FramePen, plot);
    }

    private void DrawFrequencyScale(DrawingContext dc, Rect plot)
    {
        var span = _viewHighHz - _viewLowHz;
        var step = NiceStep(span / Math.Max(2, plot.Width / 100));
        for (var f = Math.Ceiling(_viewLowHz / step) * step; f <= _viewHighHz; f += step)
        {
            var x = HzToX(f);
            dc.DrawLine(FramePen, new Point(x, plot.Bottom), new Point(x, plot.Bottom + 4));
            var text = Label(FormatKhz(f, step), 10, Brushes.Gainsboro);
            dc.DrawText(text, new Point(Math.Clamp(x - (text.Width / 2), 0, ActualWidth - text.Width), plot.Bottom + 5));
        }
    }

    private void DrawBand(DrawingContext dc, Rect plot, (double Low, double High)? band)
    {
        if (band is not { } b)
        {
            return;
        }

        var x1 = HzToX(b.Low);
        var x2 = HzToX(b.High);
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
            new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)), 1),
            new Rect(x1, plot.Top, Math.Max(1, x2 - x1), plot.Height));
    }

    private void DrawTrace(DrawingContext dc, Rect plot, TraceKind kind, bool show)
    {
        if (!show || _traces?[kind] is not { } frame)
        {
            return;
        }

        var bins = frame.PowerDb;
        var bw = frame.BinWidthHz;
        var first = Math.Max(0, (int)Math.Floor((_viewLowHz - frame.LowHz) / bw) - 1);
        var last = Math.Min(bins.Length - 1, (int)Math.Ceiling((_viewHighHz - frame.LowHz) / bw));
        if (last <= first)
        {
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var started = false;
            void Add(double x, double db)
            {
                var p = new Point(x, DbToY(db));
                if (started)
                {
                    ctx.LineTo(p, true, false);
                }
                else
                {
                    ctx.BeginFigure(p, false, false);
                    started = true;
                }
            }

            var columns = (int)Math.Ceiling(plot.Width);
            if (last - first + 1 > columns)
            {
                // More bins than pixels: each column shows the extreme of the bins under it
                // (the highest, or the lowest for min hold), so no peak or null is lost.
                var lowest = kind == TraceKind.MinHold;
                for (var x = 0; x < columns; x++)
                {
                    var from = Math.Clamp((int)Math.Floor((XToHz(plot.Left + x) - frame.LowHz) / bw), 0, bins.Length - 1);
                    var to = Math.Clamp((int)Math.Floor((XToHz(plot.Left + x + 1) - frame.LowHz) / bw), from, bins.Length - 1);
                    var level = bins[from];
                    for (var i = from + 1; i <= to; i++)
                    {
                        level = lowest ? Math.Min(level, bins[i]) : Math.Max(level, bins[i]);
                    }

                    Add(plot.Left + x + 0.5, level);
                }
            }
            else
            {
                for (var i = first; i <= last; i++)
                {
                    Add(HzToX(frame.FrequencyOf(i)), bins[i]);
                }
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(TraceColors[kind]), 1), geometry);
    }

    private void DrawMarker(DrawingContext dc, Rect plot, double? hz, string name, Color color)
    {
        if (hz is not { } f || f < _viewLowHz || f > _viewHighHz)
        {
            return;
        }

        var frame = _traces?[MeasureTrace] ?? _traces?.Live;
        if (frame is null)
        {
            return;
        }

        var brush = new SolidColorBrush(color);
        var x = HzToX(f);
        var y = DbToY(SpectrumMeasure.LevelAt(frame, f));
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x50, color.R, color.G, color.B)), 1) { DashStyle = DashStyles.Dash },
            new Point(x, plot.Top), new Point(x, plot.Bottom));

        var diamond = new StreamGeometry();
        using (var ctx = diamond.Open())
        {
            ctx.BeginFigure(new Point(x, y - 6), true, true);
            ctx.LineTo(new Point(x + 5, y), true, false);
            ctx.LineTo(new Point(x, y + 6), true, false);
            ctx.LineTo(new Point(x - 5, y), true, false);
        }

        diamond.Freeze();
        dc.DrawGeometry(brush, new Pen(Brushes.Black, 1), diamond);
        var text = Label(name, 11, brush);
        dc.DrawText(text, new Point(x - (text.Width / 2), Math.Max(plot.Top, y - 8 - text.Height)));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_viewHighHz <= _viewLowHz)
        {
            return;
        }

        Focus();
        CaptureMouse();
        _dragStartHz = XToHz(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (_viewHighHz <= _viewLowHz)
        {
            return;
        }

        CaptureMouse();
        _panStart = e.GetPosition(this);
        _panView = (_viewLowHz, _viewHighHz);
        Cursor = Cursors.SizeWE;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var x = e.GetPosition(this).X;
        if (_panStart is { } start && e.RightButton == MouseButtonState.Pressed)
        {
            var shift = (start.X - x) / Plot.Width * (_panView.High - _panView.Low);
            SetView(_panView.Low + shift, _panView.High + shift);
        }
        else if (_dragStartHz is { } from && e.LeftButton == MouseButtonState.Pressed)
        {
            var hz = XToHz(x);
            _dragBand = Math.Abs(HzToX(hz) - HzToX(from)) > 4 ? (Math.Min(from, hz), Math.Max(from, hz)) : null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_panStart is null)
        {
            return;
        }

        _panStart = null;
        ReleaseMouseCapture();
        ClearValue(CursorProperty);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragStartHz is not { } from)
        {
            return;
        }

        ReleaseMouseCapture();
        _dragStartHz = null;
        _dragBand = null;
        var hz = XToHz(e.GetPosition(this).X);
        if (Math.Abs(HzToX(hz) - HzToX(from)) > 4)
        {
            _selection = (Math.Min(from, hz), Math.Max(from, hz));
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            _marker2Hz = hz;
        }
        else
        {
            _marker1Hz = hz;
        }

        InvalidateVisual();
        MarkersChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_viewHighHz <= _viewLowHz)
        {
            return;
        }

        var hz = XToHz(e.GetPosition(this).X);
        var factor = Math.Pow(0.8, e.Delta / 120.0);
        SetView(hz - ((hz - _viewLowHz) * factor), hz + ((_viewHighHz - hz) * factor));
        e.Handled = true;
    }

    private FormattedText Label(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelFace, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static string FormatKhz(double hz, double step) =>
        (hz / 1e3).ToString(step >= 1000 ? "N0" : step >= 100 ? "N1" : step >= 10 ? "N2" : "N3", CultureInfo.CurrentCulture);

    private static double NiceStep(double raw)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-3))));
        var normalised = raw / magnitude;
        return (normalised <= 1 ? 1 : normalised <= 2 ? 2 : normalised <= 5 ? 5 : 10) * magnitude;
    }

    private static T Freeze<T>(T freezable)
        where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
