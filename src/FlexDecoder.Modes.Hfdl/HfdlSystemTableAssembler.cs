using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Puts an HFDL system table back together from its parts (System Table HFNPDUs, which may be
/// heard on any frequency and in any order) and decodes it.
/// </summary>
/// <remarks>
/// The joined payload is a run of ground-station entries:
/// <code>
/// octet 0      bit 7 UTC sync, bits 0–6 ground-station ID
/// octets 1–5   latitude (20 bits, octets 1, 2 and the low nibble of 3) then longitude (20 bits:
///              the high nibble of 3, octets 4, 5), both signed, 180° full scale
/// octet 6      bits 0–2 squitter format version, bits 3–7 number of frequencies n
/// then n × 4   frequency as 6 BCD digits in units of 100 Hz (least significant digit in the low
///              nibble of the first octet), then the master-frame slot (low nibble)
/// </code>
/// </remarks>
public sealed class HfdlSystemTableAssembler
{
    private const int EntryHeader = 7;
    private const int FrequencyField = 4;

    /// <summary>Squitter frequency masks have 20 bits: no station has more.</summary>
    public const int MaxFrequencies = 20;

    private readonly Lock _lock = new();
    private int _version = -1;
    private byte[]?[] _parts = [];

    /// <summary>Adds a part.</summary>
    /// <returns>The table when this part completed it and it decoded; null otherwise.</returns>
    public SystemTable? Add(HfnSystemTable part)
    {
        if (part.PartCount < 1 || part.PartNumber >= part.PartCount)
        {
            return null;
        }

        byte[] joined;
        lock (_lock)
        {
            // A part of another version or set size starts the set over.
            if (part.Version != _version || part.PartCount != _parts.Length)
            {
                _version = part.Version;
                _parts = new byte[]?[part.PartCount];
            }

            _parts[part.PartNumber] = part.Payload;
            if (_parts.Any(p => p is null))
            {
                return null;
            }

            joined = [.. _parts.SelectMany(p => p!)];
            _parts = [];
            _version = -1;
        }

        return Decode(part.Version, joined);
    }

    /// <summary>Decodes a complete (joined) system table.</summary>
    /// <returns>Null when it does not parse: a bad digit, too many frequencies, a cut-off entry or a repeated ID.</returns>
    public static SystemTable? Decode(int version, ReadOnlySpan<byte> b)
    {
        var stations = new List<SystemTableStation>();
        var at = 0;
        while (b.Length - at > EntryHeader)
        {
            var id = b[at] & 0x7F;
            var utc = (b[at] & 0x80) != 0;
            var lat = Coordinate(b[at + 1] | (b[at + 2] << 8) | ((b[at + 3] & 0xF) << 16));
            var lon = Coordinate((b[at + 3] >> 4) | (b[at + 4] << 4) | (b[at + 5] << 12));
            var spdu = b[at + 6] & 7;
            var count = b[at + 6] >> 3;
            at += EntryHeader;
            if (id == 0 || count > MaxFrequencies || b.Length - at < count * FrequencyField || stations.Any(s => s.Id == id))
            {
                return null;
            }

            var khz = new double[count];
            var slots = new int[count];
            for (var i = 0; i < count; i++, at += FrequencyField)
            {
                if (Frequency(b.Slice(at, 3)) is not { } hz)
                {
                    return null;
                }

                khz[i] = hz / 1e3;
                slots[i] = b[at + 3] & 0xF;
            }

            stations.Add(new SystemTableStation(id, utc, new GeoPosition(lat, lon), spdu, khz, slots));
        }

        return stations.Count > 0 ? new SystemTable(version, stations) : null;
    }

    /// <summary>Six BCD digits, units of 100 Hz, least significant first; null if a digit is over 9.</summary>
    private static double? Frequency(ReadOnlySpan<byte> b)
    {
        double hz = 0, unit = 100;
        for (var i = 0; i < 3; i++)
        {
            int low = b[i] & 0xF, high = b[i] >> 4;
            if (low > 9 || high > 9)
            {
                return null;
            }

            hz += (low + 10 * high) * unit;
            unit *= 100;
        }

        return hz;
    }

    private static double Coordinate(int raw20) => ((raw20 << 12) >> 12) * 180.0 / 0x7FFFF;
}
