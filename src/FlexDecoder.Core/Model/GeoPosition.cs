using System.Globalization;

namespace FlexDecoder.Core.Model;

/// <summary>A WGS-84 latitude/longitude in decimal degrees.</summary>
public readonly record struct GeoPosition
{
    public GeoPosition(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || latitude is < -90 or > 90)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), latitude, "Latitude must be between -90 and 90.");
        }

        if (double.IsNaN(longitude) || longitude is < -180 or > 180)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), longitude, "Longitude must be between -180 and 180.");
        }

        Latitude = latitude;
        Longitude = longitude;
    }

    public double Latitude { get; }

    public double Longitude { get; }

    /// <summary>Formats as e.g. <c>51.47° N, 0.45° W</c>.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Math.Abs(Latitude):0.00}° {(Latitude >= 0 ? 'N' : 'S')}, {Math.Abs(Longitude):0.00}° {(Longitude >= 0 ? 'E' : 'W')}");
}
