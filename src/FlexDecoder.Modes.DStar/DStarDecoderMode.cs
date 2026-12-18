using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.Aprs;

namespace FlexDecoder.Modes.DStar;

/// <summary>
/// D-STAR DV (JARL D-STAR specification) on amateur FM channels: every transmission with its
/// callsigns, route (direct, through a repeater, or through a gateway), flags, the 20-character
/// message and GPS positions (NMEA, and D-PRS read as APRS), and how long it lasted. Voice is not
/// decoded: AMBE is proprietary. The published frequency is the carrier; the channel keeps ±8 kHz
/// at 24 kHz. D-STAR repeaters differ from town to town, so no frequencies are bundled: every
/// "dstar" frequency in the database (a bookmark with the mode set) that a stream covers is decoded
/// while <see cref="DStarSettings.Enabled"/> is on.
/// </summary>
public sealed class DStarDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "dstar";

    public string Id => ModeId;

    public string DisplayName => "D-STAR";

    public ModeCategory Category => ModeCategory.Amateur;

    public string Description => "D-STAR digital voice (4800 bit/s GMSK): callsigns, repeater and gateway route, text message and GPS/D-PRS position of each transmission. No voice.";

    public ChannelSpec Channel { get; } = new(0, 8_000, 24_000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.DStar.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread for every transmission heard on a live channel.</summary>
    public event EventHandler<DStarReception>? TransmissionDecoded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new DStarChannelDecoder(this, context);

    internal void Report(ChannelContext context, DateTimeOffset time, DStarTransmission t)
    {
        var reception = new DStarReception(time, context.FrequencyHz, t, ReadPositions(t.GpsLines));
        context.Emit(ToMessage(reception, context.Source));
        if (!context.IsProbe)
        {
            TransmissionDecoded?.Invoke(this, reception);
        }
    }

    /// <summary>The message the channel list shows.</summary>
    public static DecodedMessage ToMessage(DStarReception r, string source)
    {
        var t = r.Transmission;
        var h = t.Header;
        var fields = new List<KeyValuePair<string, string>>();
        string summary;
        if (h is not null)
        {
            fields.Add(new("From", h.From));
            fields.Add(new("To", h.Your.Trim()));
            fields.Add(new("Route", Route(h)));
            if (h.ViaRepeater)
            {
                fields.Add(new("Repeater 1 (departure)", h.Rpt1.Trim()));
                fields.Add(new("Repeater 2 (destination)", h.Rpt2.Trim()));
            }

            var flags = Flags(h);
            if (flags.Length > 0)
            {
                fields.Add(new("Flags", flags));
            }

            fields.Add(new("Header", t.HeaderSource == DStarHeaderSource.Radio
                ? t.Corrected > 0 ? $"radio header, {t.Corrected} coded bit(s) corrected" : "radio header"
                : "repeated in slow data (radio header missed)"));
            summary = $"{h.From} → {h.Your.Trim()}{(h.ViaRepeater ? $" via {h.Rpt1.Trim()}" : "")}";
        }
        else
        {
            fields.Add(new("Header", "not received (joined after the start)"));
            summary = "D-STAR voice, callsign not received";
        }

        if (t.Message is { Length: > 0 } message)
        {
            fields.Add(new("Message", t.MessageComplete ? message : message + " (part)"));
            summary += $", \"{message}\"";
        }

        foreach (var p in r.Positions)
        {
            fields.Add(new("Position", $"{p.Position} ({p.Source})"));
        }

        if (r.Positions.Count > 0)
        {
            summary += $", at {r.Positions[^1].Position}";
        }

        foreach (var line in t.GpsLines)
        {
            fields.Add(new("GPS data", line));
        }

        fields.Add(new("Duration", $"{t.Duration.TotalSeconds:0.0} s ({t.Frames} frames)"));
        fields.Add(new("Ended", t.End switch
        {
            DStarEnd.EndPattern => "end of transmission",
            DStarEnd.LostSync => "signal lost",
            _ => "recording ended",
        }));
        if (t.Inverted)
        {
            fields.Add(new("Polarity", "inverted"));
        }

        summary += $", {t.Duration.TotalSeconds:0.0} s";
        var raw = new StringBuilder();
        if (h is not null)
        {
            raw.Append(CultureInfo.InvariantCulture, $"RPT2={h.Rpt2} RPT1={h.Rpt1} UR={h.Your} MY={h.My}/{h.Suffix} flags={h.Flag1:X2} {h.Flag2:X2} {h.Flag3:X2}");
        }

        foreach (var line in t.GpsLines)
        {
            raw.AppendLine().Append(line);
        }

        var snr = t.SnrDb is { } s ? Math.Round(s, 1) : (double?)null;
        return new DecodedMessage(ModeId, r.Time, r.FrequencyHz, source, summary, fields, raw.ToString(), snr);
    }

    private static string Route(DStarHeader h) =>
        !h.ViaRepeater ? "direct (simplex)" : h.ViaGateway ? $"through gateway {h.Rpt2.Trim()}" : $"through repeater {h.Rpt1.Trim()}";

    private static string Flags(DStarHeader h)
    {
        var flags = new List<string>();
        if (h.IsData)
        {
            flags.Add("data");
        }

        if (h.Urgent)
        {
            flags.Add("urgent (emergency)");
        }

        if (h.Interrupted)
        {
            flags.Add("interruption");
        }

        if (h.Control)
        {
            flags.Add("control");
        }

        if (h.Function is { } f)
        {
            flags.Add(f);
        }

        return string.Join(", ", flags);
    }

    /// <summary>Positions in the GPS lines: D-PRS (APRS) lines and NMEA RMC/GGA/GLL sentences.</summary>
    public static IReadOnlyList<DStarPosition> ReadPositions(IEnumerable<string> lines)
    {
        var positions = new List<DStarPosition>();
        foreach (var line in lines)
        {
            if (line.StartsWith("$$CRC", StringComparison.Ordinal) && Dprs(line) is { } d)
            {
                positions.Add(d);
            }
            else if (line.StartsWith('$') && Nmea(line) is { } n)
            {
                positions.Add(new DStarPosition(n, "GPS"));
            }
        }

        return positions;
    }

    /// <summary>
    /// A D-PRS line, "$$CRCxxxx," then an APRS packet in monitor form; the CRC (four hex digits) is
    /// the D-STAR CRC of the rest of the line.
    /// </summary>
    internal static DStarPosition? Dprs(string line)
    {
        var comma = line.IndexOf(',');
        if (comma != 9)
        {
            return null;
        }

        var packet = line[10..];
        var crcOk = ushort.TryParse(line.AsSpan(5, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var crc)
            && crc == DStar.Crc(Encoding.ASCII.GetBytes(packet + "\r"));
        try
        {
            var aprs = AprsParser.Parse(Ax25Frame.ParseMonitor(packet, lenient: true));
            return aprs.Position is { } p ? new DStarPosition(p, crcOk ? "D-PRS" : "D-PRS, CRC not confirmed") { Aprs = aprs } : null;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Latitude and longitude from an NMEA RMC, GGA or GLL sentence whose checksum agrees.</summary>
    internal static GeoPosition? Nmea(string line)
    {
        var star = line.LastIndexOf('*');
        if (star < 0 || star + 3 > line.Length)
        {
            return null;
        }

        byte sum = 0;
        foreach (var c in line.AsSpan(1, star - 1))
        {
            sum ^= (byte)c;
        }

        if (!byte.TryParse(line.AsSpan(star + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var given) || given != sum)
        {
            return null;
        }

        var f = line[1..star].Split(',');
        if (f[0].Length < 5)
        {
            return null;
        }

        var kind = f[0][^3..];
        var (lat, ns, lon, ew) = kind switch
        {
            "RMC" when f.Length > 6 && f[2] == "A" => (f[3], f[4], f[5], f[6]),
            "GGA" when f.Length > 6 && f[6] != "0" => (f[2], f[3], f[4], f[5]),
            "GLL" when f.Length > 6 && f[6] == "A" => (f[1], f[2], f[3], f[4]),
            _ => ("", "", "", ""),
        };
        if (Degrees(lat, 2) is not { } la || Degrees(lon, 3) is not { } lo)
        {
            return null;
        }

        la = ns == "S" ? -la : la;
        lo = ew == "W" ? -lo : lo;
        return la is >= -90 and <= 90 && lo is >= -180 and <= 180 ? new GeoPosition(la, lo) : null;
    }

    private static double? Degrees(string text, int degreeDigits) =>
        text.Length > degreeDigits && int.TryParse(text.AsSpan(0, degreeDigits), NumberStyles.None, CultureInfo.InvariantCulture, out var d)
            && double.TryParse(text.AsSpan(degreeDigits), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m < 60
            ? d + (m / 60)
            : null;
}

/// <summary>A position from a transmission's GPS data, and where it came from ("GPS" for NMEA, "D-PRS").</summary>
public sealed record DStarPosition(GeoPosition Position, string Source)
{
    /// <summary>The APRS reading of a D-PRS line.</summary>
    public AprsPacket? Aprs { get; init; }
}

/// <summary>One transmission heard: when, on which frequency, what, and the positions it carried.</summary>
public sealed record DStarReception(DateTimeOffset Time, double FrequencyHz, DStarTransmission Transmission, IReadOnlyList<DStarPosition> Positions);

internal sealed class DStarChannelDecoder(DStarDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    private readonly DStarReceiver _receiver = new(context.SampleRate);
    private readonly List<DStarTransmission> _found = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;

    public ChannelDecoderStats Stats => new(_receiver.SnrDb, _receiver.InTransmission, _receiver.Found, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _found.Clear();
        _receiver.Process(iq, _found);
        Report();
    }

    public void Flush()
    {
        _found.Clear();
        _receiver.Flush(_found);
        Report();
        _origin = null;
    }

    private void Report()
    {
        foreach (var t in _found)
        {
            if (_origin is { } origin)
            {
                Interlocked.Increment(ref _decoded);
                mode.Report(context, origin + TimeSpan.FromSeconds((t.StartSample - _offset) / context.SampleRate), t);
            }
        }
    }

    public void Dispose()
    {
    }
}
