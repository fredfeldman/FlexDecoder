using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlexDecoder.Dsp;

namespace FlexDecoder.Controls;

/// <summary>What a marker on the spectrum stands for; sets its colour.</summary>
public enum MarkerKind
{
    /// <summary>A bundled or bookmarked frequency.</summary>
    Known,

    /// <summary>A channel being decoded.</summary>
    ActiveChannel,

    /// <summary>A channel that is configured but not running (disabled or failed).</summary>
    IdleChannel,

    /// <summary>A signal the identifier found (best guess, or confirmed by a trial decode).</summary>
    Identified,
}

/// <summary>A band to mark on the spectrum: [LowHz, HighHz], labelled.</summary>
public sealed record SpectrumMarker(double LowHz, double HighHz, string Label, MarkerKind Kind);

/// <summary>
/// Spectrum (top) and scrolling waterfall (below) of one stream, with a frequency scale,
/// markers for known frequencies and channels, a click cursor and a drag selection.
/// Fed frame by frame with <see cref="AddFrame"/> on the UI thread.
/// </summary>
public sealed class WaterfallView : FrameworkElement
{
    private const int Columns = 1024;
    private const int Rows = 300;
    private const double ScaleHeight = 22;
    private const double SpectrumFraction = 0.32;

    private static readonly int[] Palette = BuildPalette();
    private static readonly Typeface LabelFace = new("Segoe UI");

    private readonly WriteableBitmap _bitmap = new(Columns, Rows, 96, 96, PixelFormats.Bgra32, null);
    private readonly int[] _pixels = new int[Columns * Rows];
    private float[] _line = [];
    private double _lowHz;
    private double _highHz;
    private double? _cursorHz;
    private double? _dragStartHz;
    private (double Low, double High)? _selection;
    private double _autoFloor = double.NaN;
    private IReadOnlyList<SpectrumMarker> _markers = [];

    public WaterfallView()
    {
        ClipToBounds = true;
        Focusable = true;
        Clear();
    }

    /// <summary>Bottom of the colour scale, dBFS (used when <see cref="AutoFloor"/> is off).</summary>
    public double FloorDb { get; set; } = -120;

    /// <summary>Colour scale range, dB.</summary>
    public double RangeDb { get; set; } = 60;

    /// <summary>Follow the noise floor automatically.</summary>
    public bool AutoFloor { get; set; } = true;

    /// <summary>Floor in use now (the automatic one when <see cref="AutoFloor"/> is on).</summary>
    public double EffectiveFloorDb => AutoFloor && double.IsFinite(_autoFloor) ? _autoFloor : FloorDb;

    public double LowHz => _lowHz;

    public double HighHz => _highHz;

    public double? CursorHz => _cursorHz;

    public (double Low, double High)? Selection => _selection;

    /// <summary>Raised when the user clicks (cursor) or finishes dragging (selection).</summary>
    public event EventHandler? CursorChanged;

    /// <summary>Raised when the displayed span changes (stream retuned or switched).</summary>
    public event EventHandler? SpanChanged;

    public IReadOnlyList<SpectrumMarker> Markers
    {
        get => _markers;
        set
        {
            _markers = value;
            InvalidateVisual();
        }
    }

    /// <summary>Clears the waterfall, e.g. when switching streams.</summary>
    public void Clear()
    {
        Array.Fill(_pixels, Palette[0]);
        _bitmap.WritePixels(new Int32Rect(0, 0, Columns, Rows), _pixels, Columns * 4, 0);
        _line = [];
        _autoFloor = double.NaN;
        InvalidateVisual();
    }

    public void AddFrame(SpectrumFrame frame)
    {
        if (frame.LowHz != _lowHz || frame.HighHz != _highHz)
        {
            _lowHz = frame.LowHz;
            _highHz = frame.HighHz;
            Clear();
            _selection = null;
            _cursorHz = null;
            SpanChanged?.Invoke(this, EventArgs.Empty);
        }

        _line = Resample(frame.PowerDb, Columns);
        UpdateAutoFloor(frame.PowerDb);

        // Scroll down one row and paint the new row at the top.
        Array.Copy(_pixels, 0, _pixels, Columns, Columns * (Rows - 1));
        var floor = EffectiveFloorDb;
        var range = Math.Max(1, RangeDb);
        for (var x = 0; x < Columns; x++)
        {
            var level = (_line[x] - floor) / range;
            _pixels[x] = Palette[Math.Clamp((int)(level * (Palette.Length - 1)), 0, Palette.Length - 1)];
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, Columns, Rows), _pixels, Columns * 4, 0);
        InvalidateVisual();
    }

    private void UpdateAutoFloor(float[] powerDb)
    {
        var sorted = (float[])powerDb.Clone();
        Array.Sort(sorted);
        var noise = sorted[sorted.Length / 4] - 3; // a little under the lower quartile

        // When much of the span is empty (a slice's audio filter stopband), the quartile is far
        // below the signal: raise the floor so the strongest tenth of bins sits at 60% of the scale.
        var strong = sorted[Math.Min(sorted.Length - 1, sorted.Length * 9 / 10)];
        if (float.IsFinite(strong))
        {
            noise = Math.Max(noise, strong - (0.6f * (float)Math.Max(1, RangeDb)));
        }

        _autoFloor = double.IsFinite(_autoFloor) ? (0.9 * _autoFloor) + (0.1 * noise) : noise;
    }

    /// <summary>Peak-preserving resample: each column shows the strongest bin under it.</summary>
    private static float[] Resample(float[] bins, int columns)
    {
        var line = new float[columns];
        for (var x = 0; x < columns; x++)
        {
            var from = (int)((long)x * bins.Length / columns);
            var to = Math.Max(from + 1, (int)((long)(x + 1) * bins.Length / columns));
            var max = float.NegativeInfinity;
            for (var i = from; i < to && i < bins.Length; i++)
            {
                max = Math.Max(max, bins[i]);
            }

            line[x] = max;
        }

        return line;
    }

    private double XToHz(double x) => _lowHz + ((_highHz - _lowHz) * Math.Clamp(x / Math.Max(1, ActualWidth), 0, 1));

    private double HzToX(double hz) => (hz - _lowHz) / Math.Max(1, _highHz - _lowHz) * ActualWidth;

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18));
        dc.DrawRectangle(background, null, new Rect(0, 0, width, height));

        var spectrumTop = ScaleHeight;
        var spectrumHeight = Math.Max(40, (height - ScaleHeight) * SpectrumFraction);
        var waterfallTop = spectrumTop + spectrumHeight;
        var spectrumRect = new Rect(0, spectrumTop, width, spectrumHeight);

        dc.DrawImage(_bitmap, new Rect(0, waterfallTop, width, Math.Max(0, height - waterfallTop)));
        DrawScale(dc, width);
        DrawLevelGrid(dc, spectrumRect);
        DrawMarkers(dc, spectrumRect);
        DrawSpectrum(dc, spectrumRect);
        DrawCursor(dc, height);

        if (_highHz <= _lowHz)
        {
            var text = Label("Waiting for samples…", 14, Brushes.Gray);
            dc.DrawText(text, new Point((width - text.Width) / 2, (height - text.Height) / 2));
        }
    }

    private void DrawScale(DrawingContext dc, double width)
    {
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1C, 0x1F, 0x27)), null, new Rect(0, 0, width, ScaleHeight));
        if (_highHz <= _lowHz)
        {
            return;
        }

        var span = _highHz - _lowHz;
        var step = NiceStep(span / Math.Max(2, width / 90));
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)), 1);
        for (var f = Math.Ceiling(_lowHz / step) * step; f <= _highHz; f += step)
        {
            var x = HzToX(f);
            dc.DrawLine(pen, new Point(x, ScaleHeight - 5), new Point(x, ScaleHeight));
            var text = Label(FormatKhz(f, step), 11, Brushes.Gainsboro);
            dc.DrawText(text, new Point(x - (text.Width / 2), 2));
        }
    }

    private void DrawLevelGrid(DrawingContext dc, Rect area)
    {
        var floor = EffectiveFloorDb;
        var range = Math.Max(1, RangeDb);
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1);
        for (var db = Math.Ceiling(floor / 10) * 10; db <= floor + range; db += 10)
        {
            var y = area.Bottom - ((db - floor) / range * area.Height);
            dc.DrawLine(pen, new Point(0, y), new Point(area.Width, y));
            dc.DrawText(Label($"{db:0}", 10, Brushes.Gray), new Point(3, y - 13));
        }
    }

    private void DrawSpectrum(DrawingContext dc, Rect area)
    {
        if (_line.Length == 0)
        {
            return;
        }

        var floor = EffectiveFloorDb;
        var range = Math.Max(1, RangeDb);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var x = 0; x < _line.Length; x++)
            {
                var px = x * area.Width / (_line.Length - 1);
                var level = Math.Clamp((_line[x] - floor) / range, 0, 1);
                var py = area.Bottom - (level * area.Height);
                if (x == 0)
                {
                    ctx.BeginFigure(new Point(px, py), false, false);
                }
                else
                {
                    ctx.LineTo(new Point(px, py), true, false);
                }
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(0x7F, 0xD8, 0xFF)), 1), geometry);
    }

    private void DrawMarkers(DrawingContext dc, Rect area)
    {
        if (_highHz <= _lowHz)
        {
            return;
        }

        var lastLabelRight = new double[] { double.MinValue, double.MinValue, double.MinValue, double.MinValue };
        foreach (var marker in _markers.OrderBy(m => m.LowHz))
        {
            if (marker.HighHz < _lowHz || marker.LowHz > _highHz)
            {
                continue;
            }

            var color = marker.Kind switch
            {
                MarkerKind.ActiveChannel => Color.FromRgb(0x4C, 0xD9, 0x64),
                MarkerKind.IdleChannel => Color.FromRgb(0xFF, 0xB0, 0x40),
                MarkerKind.Identified => Color.FromRgb(0x40, 0xC8, 0xFF),
                _ => Color.FromRgb(0xC0, 0xA0, 0xFF),
            };
            var x1 = HzToX(marker.LowHz);
            var x2 = Math.Max(x1 + 2, HzToX(marker.HighHz));
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(marker.Kind == MarkerKind.Known ? (byte)0x28 : (byte)0x40, color.R, color.G, color.B)),
                null, new Rect(x1, area.Top, x2 - x1, area.Height));
            dc.DrawLine(new Pen(new SolidColorBrush(color), 1), new Point(x1, area.Top), new Point(x2, area.Top));

            // Stack labels in up to four rows so neighbours do not overwrite each other.
            var text = Label(marker.Label, 10, new SolidColorBrush(color));
            var labelRow = Array.FindIndex(lastLabelRight, r => r < x1);
            if (labelRow < 0)
            {
                continue;
            }

            dc.DrawText(text, new Point(x1 + 2, area.Top + 2 + (labelRow * 12)));
            lastLabelRight[labelRow] = x1 + text.Width + 6;
        }
    }

    private void DrawCursor(DrawingContext dc, double height)
    {
        if (_selection is { } sel)
        {
            var x1 = HzToX(sel.Low);
            var x2 = HzToX(sel.High);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
                new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)), 1), new Rect(x1, ScaleHeight, Math.Max(1, x2 - x1), height - ScaleHeight));
        }

        if (_cursorHz is { } hz)
        {
            var x = HzToX(hz);
            dc.DrawLine(new Pen(Brushes.OrangeRed, 1), new Point(x, ScaleHeight), new Point(x, height));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_highHz <= _lowHz)
        {
            return;
        }

        Focus();
        CaptureMouse();
        _dragStartHz = XToHz(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragStartHz is not { } start || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var hz = XToHz(e.GetPosition(this).X);
        if (Math.Abs(HzToX(hz) - HzToX(start)) > 4)
        {
            _selection = (Math.Min(start, hz), Math.Max(start, hz));
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragStartHz is not { } start)
        {
            return;
        }

        ReleaseMouseCapture();
        _dragStartHz = null;
        var hz = XToHz(e.GetPosition(this).X);
        if (Math.Abs(HzToX(hz) - HzToX(start)) > 4)
        {
            _selection = (Math.Min(start, hz), Math.Max(start, hz));
            _cursorHz = (_selection.Value.Low + _selection.Value.High) / 2;
        }
        else
        {
            _selection = null;
            _cursorHz = hz;
        }

        InvalidateVisual();
        CursorChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private FormattedText Label(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelFace, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static string FormatKhz(double hz, double step) =>
        (hz / 1e3).ToString(step >= 1000 ? "N0" : step >= 100 ? "N1" : "N2", CultureInfo.CurrentCulture);

    private static double NiceStep(double raw)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1))));
        var normalised = raw / magnitude;
        return (normalised <= 1 ? 1 : normalised <= 2 ? 2 : normalised <= 5 ? 5 : 10) * magnitude;
    }

    /// <summary>Black → blue → cyan → yellow → red → white, as BGRA ints.</summary>
    private static int[] BuildPalette()
    {
        (double At, byte R, byte G, byte B)[] stops =
        [
            (0.00, 0x08, 0x08, 0x14),
            (0.20, 0x10, 0x20, 0x90),
            (0.40, 0x10, 0xA0, 0xE0),
            (0.60, 0xF0, 0xE0, 0x30),
            (0.80, 0xF0, 0x40, 0x20),
            (1.00, 0xFF, 0xFF, 0xFF),
        ];
        var palette = new int[256];
        for (var i = 0; i < palette.Length; i++)
        {
            var t = i / 255.0;
            var k = 0;
            while (k < stops.Length - 2 && t > stops[k + 1].At)
            {
                k++;
            }

            var (a, b) = (stops[k], stops[k + 1]);
            var u = (t - a.At) / (b.At - a.At);
            var r = (byte)(a.R + ((b.R - a.R) * u));
            var g = (byte)(a.G + ((b.G - a.G) * u));
            var bl = (byte)(a.B + ((b.B - a.B) * u));
            palette[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | bl;
        }

        return palette;
    }
}
