using System.Text.Json;

namespace FlexDecoder.Modes.Acars.Fans;

/// <summary>ASN.1 type kinds used by the FANS-1/A CPDLC module.</summary>
public enum AsnKind
{
    Integer,
    Enumerated,
    Boolean,
    Null,
    Ia5String,
    NumericString,
    Sequence,
    SequenceOf,
    Choice,
}

/// <summary>A PER-visible constraint: value range (or character range) and size range, with their bit widths.</summary>
public sealed record PerRange(bool Constrained, int Bits, long Lower, long Upper);

public sealed record AsnMember(string Name, string Type, bool Optional);

/// <summary>A type with aliases resolved: what to read and how many bits.</summary>
/// <param name="Names">The type's own name, then the names it aliases, most specific first.</param>
public sealed record AsnType(
    IReadOnlyList<string> Names,
    AsnKind Kind,
    PerRange? Value,
    PerRange? Size,
    IReadOnlyList<AsnMember> Members,
    IReadOnlyList<string> EnumNames,
    IReadOnlyList<char>? Alphabet)
{
    public string Name => Names[0];
}

/// <summary>Text label and value format libacars uses for a type.</summary>
public sealed record FansFormat(string Format, string? Label);

/// <summary>
/// The FANS-1/A CPDLC (RTCA DO-258) PER grammar, loaded from the embedded schema that
/// tools/FansAsnExtract builds from libacars' asn1c output (MIT, Copyright (c) 2018-2026 Tomasz Lemiech).
/// </summary>
public sealed class FansSchema
{
    private static readonly Lazy<FansSchema> Instance = new(Load);

    private readonly Dictionary<string, RawType> _raw;
    private readonly Dictionary<string, AsnType> _resolved = [];
    private readonly Lock _lock = new();

    private FansSchema(Dictionary<string, RawType> raw, IReadOnlyDictionary<string, string> templates, IReadOnlyDictionary<string, FansFormat> formats)
    {
        _raw = raw;
        Templates = templates;
        Formats = formats;
    }

    public static FansSchema Default => Instance.Value;

    /// <summary>Standard message text per element alternative, e.g. uM20Altitude → "CLIMB TO AND MAINTAIN [altitude]".</summary>
    public IReadOnlyDictionary<string, string> Templates { get; }

    public IReadOnlyDictionary<string, FansFormat> Formats { get; }

    public AsnType this[string name]
    {
        get
        {
            lock (_lock)
            {
                if (!_resolved.TryGetValue(name, out var t))
                {
                    t = Resolve(name);
                    _resolved[name] = t;
                }

                return t;
            }
        }
    }

    /// <summary>The first format defined along the type's alias chain.</summary>
    public FansFormat? FormatOf(AsnType type)
    {
        foreach (var n in type.Names)
        {
            if (Formats.TryGetValue(n, out var f))
            {
                return f;
            }
        }

        return null;
    }

    private AsnType Resolve(string name)
    {
        var names = new List<string>();
        PerRange? value = null;
        PerRange? size = null;
        var current = name;
        while (true)
        {
            var raw = _raw.TryGetValue(current, out var r) ? r : throw new InvalidDataException($"FANS schema has no type {current}");
            names.Add(current);
            value ??= raw.Value;
            size ??= raw.Size;
            if (raw.Kind is null)
            {
                current = raw.Base!;
                continue;
            }

            return new AsnType(names, raw.Kind.Value, value, size, raw.Members, raw.EnumNames, raw.Alphabet);
        }
    }

    private static FansSchema Load()
    {
        using var stream = typeof(FansSchema).Assembly.GetManifestResourceStream("fans-cpdlc.json")
            ?? throw new InvalidOperationException("fans-cpdlc.json is not embedded.");
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        var types = new Dictionary<string, RawType>();
        foreach (var t in root.GetProperty("types").EnumerateObject())
        {
            var v = t.Value;
            var kindText = v.GetProperty("kind").GetString();
            AsnKind? kind = kindText switch
            {
                "integer" => AsnKind.Integer,
                "enumerated" => AsnKind.Enumerated,
                "boolean" => AsnKind.Boolean,
                "null" => AsnKind.Null,
                "ia5" => AsnKind.Ia5String,
                "numeric" => AsnKind.NumericString,
                "sequence" => AsnKind.Sequence,
                "sequenceOf" => AsnKind.SequenceOf,
                "choice" => AsnKind.Choice,
                "alias" => null,
                _ => throw new InvalidDataException($"Unknown kind {kindText}"),
            };

            PerRange? valueRange = null;
            PerRange? sizeRange = null;
            if (v.TryGetProperty("per", out var per) && per.ValueKind == JsonValueKind.Object)
            {
                valueRange = Range(per.GetProperty("value"));
                sizeRange = Range(per.GetProperty("size"));
                if (valueRange?.Constrained == false)
                {
                    valueRange = null;
                }

                if (sizeRange?.Constrained == false)
                {
                    sizeRange = null;
                }
            }

            var members = v.TryGetProperty("members", out var m)
                ? m.EnumerateArray().Select(x => new AsnMember(x.GetProperty("name").GetString()!, x.GetProperty("type").GetString()!, x.GetProperty("optional").GetBoolean())).ToList()
                : [];
            var enumNames = v.TryGetProperty("enum", out var e)
                ? e.EnumerateObject().Select(x => (Value: int.Parse(x.Name), Name: x.Value.GetString()!)).OrderBy(x => x.Value).Select(x => x.Name).ToList()
                : [];
            var alphabet = v.TryGetProperty("alphabet", out var a)
                ? a.EnumerateArray().Select(x => (char)x.GetInt32()).ToList()
                : null;
            types[t.Name] = new RawType(kind, v.TryGetProperty("base", out var b) ? b.GetString() : null, valueRange, sizeRange, members, enumNames, alphabet);
        }

        var templates = root.GetProperty("templates").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!);
        var formats = root.GetProperty("formats").EnumerateObject().ToDictionary(
            x => x.Name,
            x => new FansFormat(x.Value.GetProperty("format").GetString()!, x.Value.GetProperty("label").GetString()));
        return new FansSchema(types, templates, formats);
    }

    private static PerRange? Range(JsonElement r)
    {
        var flags = r.GetProperty("flags").GetString()!;
        if (flags.Contains("EXTENSIBLE", StringComparison.Ordinal) || flags.Contains("SEMI", StringComparison.Ordinal))
        {
            throw new InvalidDataException("The FANS schema is expected to have no extensible or semi-constrained types.");
        }

        return new PerRange(flags == "APC_CONSTRAINED", r.GetProperty("bits").GetInt32(), r.GetProperty("lb").GetInt64(), r.GetProperty("ub").GetInt64());
    }

    private sealed record RawType(
        AsnKind? Kind,
        string? Base,
        PerRange? Value,
        PerRange? Size,
        IReadOnlyList<AsnMember> Members,
        IReadOnlyList<string> EnumNames,
        IReadOnlyList<char>? Alphabet);
}
