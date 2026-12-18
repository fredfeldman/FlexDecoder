using System.Globalization;
using System.Windows.Data;

namespace FlexDecoder.Converters;

/// <summary>Hz (double) → "13,276.0" style kHz text.</summary>
public sealed class HzToKhzConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double hz ? (hz / 1e3).ToString("#,0.0##", culture) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
