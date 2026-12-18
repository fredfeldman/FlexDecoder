namespace FlexDecoder.Modes.Acars.Fans;

/// <summary>A decoded ASN.1 value.</summary>
/// <param name="Member">Its member name in the parent (empty for SEQUENCE OF items and the root).</param>
/// <param name="Children">SEQUENCE: the members present, in order. SEQUENCE OF: the items. CHOICE: the chosen alternative.</param>
public sealed record AsnValue(
    AsnType Type,
    string Member,
    long Integer = 0,
    string? Text = null,
    bool Boolean = false,
    IReadOnlyList<AsnValue>? Children = null)
{
    public IReadOnlyList<AsnValue> Items => Children ?? [];

    /// <summary>CHOICE: the chosen alternative.</summary>
    public AsnValue? Chosen => Type.Kind == AsnKind.Choice ? Items[0] : null;

    /// <summary>SEQUENCE: a member by name, or null if absent.</summary>
    public AsnValue? this[string member] => Items.FirstOrDefault(c => c.Member == member);
}

/// <summary>One CPDLC message element: its alternative (e.g. uM20Altitude), standard text and value.</summary>
/// <param name="Id">Alternative name, e.g. "uM20Altitude" or "dM48PositionReport".</param>
/// <param name="Template">Standard message text with placeholders, e.g. "CLIMB TO AND MAINTAIN [altitude]".</param>
/// <param name="Value">The element's data; its type is NULL for elements without data.</param>
public sealed record CpdlcElement(string Id, string Template, AsnValue Value)
{
    /// <summary>Element number, e.g. 20 for uM20.</summary>
    public int Number => int.Parse(new string([.. Id.Skip(2).TakeWhile(char.IsDigit)]));

    public bool Uplink => Id.StartsWith("uM", StringComparison.Ordinal);
}

/// <summary>A decoded FANS-1/A CPDLC message.</summary>
/// <param name="Error">Why decoding failed; the other fields are then incomplete.</param>
/// <param name="Timestamp">Optional time in the header.</param>
public sealed record CpdlcMessage(
    bool Downlink,
    int? MessageId,
    int? ReferenceId,
    TimeSpan? Timestamp,
    IReadOnlyList<CpdlcElement> Elements,
    string? Error)
{
    /// <summary>An empty payload (as in some connect and disconnect messages) is not an error.</summary>
    public bool IsEmpty => Error is null && Elements.Count == 0 && MessageId is null;

    /// <summary>The aircraft's position from a position report (dM48) given as latitude and longitude.</summary>
    public CpdlcPosition? Position
    {
        get
        {
            var report = Elements.FirstOrDefault(e => e.Id == "dM48PositionReport")?.Value;
            var place = report?["positioncurrent"]?.Chosen;
            if (place is not { Member: "latitudeLongitude" } || place.Items.Count < 2)
            {
                return null;
            }

            var altitude = report!["altitude"]?.Chosen;
            int? feet = altitude?.Member switch
            {
                "altitudeFlightLevel" => (int)altitude.Integer * 100,
                "altitudeQNH" or "altitudeQFE" => (int)altitude.Integer * 10,
                "altitudeGNSSFeet" => (int)altitude.Integer,
                "altitudeQNHMeters" or "altitudeQFEMeters" or "altitudeGNSSMeters" => (int)Math.Round(altitude.Integer / 0.3048),
                "altitudeFlightLevelMetric" => (int)Math.Round(altitude.Integer * 10 / 0.3048),
                _ => null,
            };
            var time = report["timeatpositioncurrent"] is { } t && t.Items.Count >= 2
                ? new TimeSpan((int)t.Items[0].Integer, (int)t.Items[1].Integer, 0)
                : (TimeSpan?)null;
            return new CpdlcPosition(Degrees(place.Items[0]), Degrees(place.Items[1]), feet, time);
        }
    }

    private static double Degrees(AsnValue v)
    {
        var degrees = v.Items[0].Integer + (v["minutesLatLon"]?.Integer ?? 0) / 600.0;
        return v.Items[^1].Text is "south" or "west" ? -degrees : degrees;
    }
}

/// <summary>Position from a CPDLC position report; <paramref name="Time"/> is UTC hours and minutes.</summary>
public sealed record CpdlcPosition(double Latitude, double Longitude, int? AltitudeFt, TimeSpan? Time);

/// <summary>Decodes FANS-1/A CPDLC (unaligned PER) using <see cref="FansSchema"/>.</summary>
public static class Cpdlc
{
    public static CpdlcMessage Decode(ReadOnlySpan<byte> payload, bool downlink, FansSchema? schema = null)
    {
        if (payload.IsEmpty)
        {
            return new CpdlcMessage(downlink, null, null, null, [], null);
        }

        schema ??= FansSchema.Default;
        var reader = new PerReader(payload);
        AsnValue root;
        try
        {
            root = Read(schema, downlink ? "FANSATCDownlinkMessage" : "FANSATCUplinkMessage", "", ref reader);
        }
        catch (Exception ex) when (ex is PerException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return new CpdlcMessage(downlink, null, null, null, [], $"cannot decode: {ex.Message}");
        }

        // The encoding is padded to whole octets. libacars rejects anything beyond that; some
        // ground systems append zero octets to an otherwise complete message, so those pass.
        var usedOctets = (reader.Position + 7) / 8;
        if (usedOctets < payload.Length && payload[usedOctets..].ContainsAnyExcept((byte)0))
        {
            return new CpdlcMessage(downlink, null, null, null, [], $"cannot decode: {payload.Length - usedOctets} octet(s) left after the message");
        }

        var header = root.Items[0];
        var id = (int?)header["msgIdentificationNumber"]?.Integer;
        var reference = (int?)header["msgReferenceNumber"]?.Integer;
        TimeSpan? time = header["timestamp"] is { } ts
            ? new TimeSpan((int)ts.Items[0].Integer, (int)ts.Items[1].Integer, (int)ts.Items[2].Integer)
            : null;

        var elements = new List<CpdlcElement>();
        foreach (var part in root.Items.Skip(1))
        {
            var list = part.Type.Kind == AsnKind.SequenceOf ? part.Items : [part];
            foreach (var choice in list)
            {
                var chosen = choice.Chosen!;
                elements.Add(new CpdlcElement(chosen.Member, schema.Templates.GetValueOrDefault(chosen.Member, chosen.Member), chosen));
            }
        }

        return new CpdlcMessage(downlink, id, reference, time, elements, null);
    }

    /// <summary>Reads one value of the named type.</summary>
    internal static AsnValue Read(FansSchema schema, string typeName, string member, ref PerReader r)
    {
        var t = schema[typeName];
        switch (t.Kind)
        {
            case AsnKind.Integer:
                return new AsnValue(t, member, Integer: Constrained(t.Value, ref r, typeName));
            case AsnKind.Enumerated:
                var index = Constrained(t.Value, ref r, typeName);
                if (index < 0 || index >= t.EnumNames.Count)
                {
                    throw new PerException($"{typeName}: no enumeration {index}");
                }

                return new AsnValue(t, member, Integer: index, Text: t.EnumNames[(int)index]);
            case AsnKind.Boolean:
                return new AsnValue(t, member, Boolean: r.Read(1) != 0);
            case AsnKind.Null:
                return new AsnValue(t, member);
            case AsnKind.Ia5String or AsnKind.NumericString:
                var length = (int)Constrained(t.Size, ref r, typeName + " size");
                var chars = new char[length];
                var v = t.Value ?? throw new PerException($"{typeName}: no character constraint");
                for (var i = 0; i < length; i++)
                {
                    var code = r.Read(v.Bits);
                    chars[i] = t.Alphabet is { } alphabet
                        ? (code < (ulong)alphabet.Count ? alphabet[(int)code] : throw new PerException($"{typeName}: character code {code}"))
                        : v.Upper < (1L << v.Bits) ? (char)code : (char)((long)code + v.Lower);
                }

                return new AsnValue(t, member, Text: new string(chars));
            case AsnKind.SequenceOf:
                var count = (int)Constrained(t.Size, ref r, typeName + " size");
                var items = new List<AsnValue>(count);
                for (var i = 0; i < count; i++)
                {
                    items.Add(Read(schema, t.Members[0].Type, "", ref r));
                }

                return new AsnValue(t, member, Children: items);
            case AsnKind.Sequence:
                var optional = t.Members.Count(m => m.Optional);
                var present = optional > 0 ? r.Read(optional) : 0;
                var bit = optional;
                var children = new List<AsnValue>(t.Members.Count);
                foreach (var m in t.Members)
                {
                    if (m.Optional && ((present >> --bit) & 1) == 0)
                    {
                        continue;
                    }

                    children.Add(Read(schema, m.Type, m.Name, ref r));
                }

                return new AsnValue(t, member, Children: children);
            case AsnKind.Choice:
                var alternative = (int)Constrained(t.Value, ref r, typeName);
                if (alternative < 0 || alternative >= t.Members.Count)
                {
                    throw new PerException($"{typeName}: no alternative {alternative}");
                }

                var chosenMember = t.Members[alternative];
                return new AsnValue(t, member, Children: [Read(schema, chosenMember.Type, chosenMember.Name, ref r)]);
            default:
                throw new PerException($"{typeName}: unsupported kind {t.Kind}");
        }
    }

    /// <summary>A constrained whole number: <c>Bits</c> bits added to the lower bound (no bits for a single value).</summary>
    private static long Constrained(PerRange? range, ref PerReader r, string what)
    {
        if (range is null)
        {
            throw new PerException($"{what}: unconstrained values are not used by FANS-1/A");
        }

        var value = range.Lower + (long)r.Read(range.Bits);
        return value > range.Upper ? throw new PerException($"{what}: {value} is above {range.Upper}") : value;
    }
}

public sealed class PerException(string message) : Exception(message);

/// <summary>Reads bits most-significant first, as unaligned PER packs them.</summary>
internal ref struct PerReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Position { get; private set; }

    public ulong Read(int bits)
    {
        if (bits == 0)
        {
            return 0;
        }

        if (Position + bits > _data.Length * 8)
        {
            throw new PerException($"needs {bits} bits at bit {Position}, but the payload has {_data.Length * 8}");
        }

        ulong v = 0;
        for (var i = 0; i < bits; i++, Position++)
        {
            v = (v << 1) | (uint)((_data[Position >> 3] >> (7 - (Position & 7))) & 1);
        }

        return v;
    }
}
