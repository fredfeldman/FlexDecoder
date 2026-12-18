using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlexDecoder.Signal.Recording;

/// <summary>
/// One labelled stretch of a SigMF recording: a signal between two frequencies over a span of samples.
/// </summary>
/// <param name="SampleStart">First sample of the stretch.</param>
/// <param name="SampleCount">Its length in samples; null for "to the end".</param>
/// <param name="FreqLowerEdgeHz">Lower edge, absolute Hz.</param>
/// <param name="FreqUpperEdgeHz">Upper edge, absolute Hz.</param>
/// <param name="Label">Short name (core:label), e.g. the signal type.</param>
/// <param name="Comment">Free text (core:comment).</param>
/// <param name="Extra">Further fields, already namespaced (e.g. <c>flexdecoder:confidence</c>).</param>
public sealed record SigMfAnnotation(
    long SampleStart,
    long? SampleCount,
    double? FreqLowerEdgeHz,
    double? FreqUpperEdgeHz,
    string? Label,
    string? Comment = null,
    IReadOnlyDictionary<string, JsonNode?>? Extra = null);

/// <summary>A capture segment: from this sample on, the recording was tuned to this frequency.</summary>
public sealed record SigMfCapture(long SampleStart, double? FrequencyHz, DateTimeOffset? Time);

/// <summary>
/// The metadata of a SigMF recording (<c>.sigmf-meta</c>, JSON) whose samples sit in a
/// <c>.sigmf-data</c> file beside it: the open standard for I/Q recordings read by SigDigger,
/// inspectrum, URH, GNU Radio, SDRangel and the RF machine-learning datasets. See
/// https://github.com/sigmf/SigMF. Reading is lenient (unknown fields are ignored); writing
/// follows version 1.2.
/// </summary>
public sealed record SigMfMeta(
    string DataType,
    double SampleRate,
    IReadOnlyList<SigMfCapture> Captures,
    IReadOnlyList<SigMfAnnotation> Annotations,
    string? Description = null,
    string? Recorder = null,
    string? Hardware = null)
{
    public const string MetaExtension = ".sigmf-meta";
    public const string DataExtension = ".sigmf-data";
    public const string Version = "1.2.0";

    /// <summary>The namespace of FlexDecoder's own annotation fields, declared in core:extensions.</summary>
    public const string Extension = "flexdecoder";

    /// <summary>Whether the path names part of a SigMF recording (either file, or the archive name without extension).</summary>
    public static bool IsSigMf(string path) =>
        path.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase) || path.EndsWith(DataExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>The base name of the recording: the path without either SigMF extension.</summary>
    public static string BasePath(string path) =>
        IsSigMf(path) ? path[..^(path.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase) ? MetaExtension.Length : DataExtension.Length)] : path;

    public static string MetaPath(string path) => BasePath(path) + MetaExtension;

    public static string DataPath(string path) => BasePath(path) + DataExtension;

    /// <summary>Frequency of the first capture segment, if it gives one.</summary>
    public double? FrequencyHz => Captures.Count > 0 ? Captures[0].FrequencyHz : null;

    /// <summary>When the first sample was taken, if known.</summary>
    public DateTimeOffset? Time => Captures.Count > 0 ? Captures[0].Time : null;

    public static SigMfMeta Load(string path)
    {
        var metaPath = MetaPath(path);
        var root = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject
            ?? throw new InvalidDataException($"{metaPath} is not a SigMF metadata object.");
        var global = root["global"] as JsonObject ?? throw new InvalidDataException($"{metaPath} has no \"global\" object.");
        var dataType = (string?)global["core:datatype"] ?? throw new InvalidDataException($"{metaPath} gives no core:datatype.");
        var rate = Number(global["core:sample_rate"]) ?? throw new InvalidDataException($"{metaPath} gives no core:sample_rate.");

        var captures = new List<SigMfCapture>();
        foreach (var c in (root["captures"] as JsonArray ?? []).OfType<JsonObject>())
        {
            DateTimeOffset? time = DateTimeOffset.TryParse((string?)c["core:datetime"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
            captures.Add(new SigMfCapture((long?)Number(c["core:sample_start"]) ?? 0, Number(c["core:frequency"]), time));
        }

        var annotations = new List<SigMfAnnotation>();
        foreach (var a in (root["annotations"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var extra = a.Where(p => !p.Key.StartsWith("core:", StringComparison.Ordinal))
                .ToDictionary(p => p.Key, p => p.Value?.DeepClone());
            annotations.Add(new SigMfAnnotation((long?)Number(a["core:sample_start"]) ?? 0, (long?)Number(a["core:sample_count"]),
                Number(a["core:freq_lower_edge"]), Number(a["core:freq_upper_edge"]), (string?)a["core:label"], (string?)a["core:comment"],
                extra.Count > 0 ? extra : null));
        }

        return new SigMfMeta(dataType, rate, [.. captures.OrderBy(c => c.SampleStart)], annotations,
            (string?)global["core:description"], (string?)global["core:recorder"], (string?)global["core:hw"]);
    }

    /// <summary>Writes the metadata file of the recording (the data file is written separately).</summary>
    public void Save(string path)
    {
        var global = new JsonObject
        {
            ["core:datatype"] = DataType,
            ["core:sample_rate"] = SampleRate,
            ["core:version"] = Version,
        };
        if (Description is not null)
        {
            global["core:description"] = Description;
        }

        global["core:recorder"] = Recorder ?? "FlexDecoder";
        if (Hardware is not null)
        {
            global["core:hw"] = Hardware;
        }

        if (Annotations.Any(a => a.Extra?.Keys.Any(k => k.StartsWith(Extension + ":", StringComparison.Ordinal)) == true))
        {
            global["core:extensions"] = new JsonArray(new JsonObject { ["name"] = Extension, ["version"] = "1.0.0", ["optional"] = true });
        }

        var captures = new JsonArray();
        foreach (var c in Captures)
        {
            var o = new JsonObject { ["core:sample_start"] = c.SampleStart };
            if (c.FrequencyHz is { } f)
            {
                o["core:frequency"] = f;
            }

            if (c.Time is { } t)
            {
                o["core:datetime"] = t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            }

            captures.Add(o);
        }

        var annotations = new JsonArray();
        foreach (var a in Annotations.OrderBy(a => a.SampleStart))
        {
            var o = new JsonObject { ["core:sample_start"] = a.SampleStart };
            if (a.SampleCount is { } n)
            {
                o["core:sample_count"] = n;
            }

            if (a.FreqLowerEdgeHz is { } lo)
            {
                o["core:freq_lower_edge"] = lo;
            }

            if (a.FreqUpperEdgeHz is { } hi)
            {
                o["core:freq_upper_edge"] = hi;
            }

            if (a.Label is not null)
            {
                o["core:label"] = a.Label;
            }

            if (a.Comment is not null)
            {
                o["core:comment"] = a.Comment;
            }

            foreach (var (key, value) in a.Extra ?? new Dictionary<string, JsonNode?>())
            {
                o[key] = value?.DeepClone();
            }

            annotations.Add(o);
        }

        var root = new JsonObject { ["global"] = global, ["captures"] = captures, ["annotations"] = annotations };
        File.WriteAllText(MetaPath(path), root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
}

/// <summary>
/// The I/Q sample formats FlexDecoder can play: SigMF datatype names (complex only), converted to
/// interleaved float I/Q scaled to about ±1.
/// </summary>
public static class IqSampleFormat
{
    /// <summary>The native format of every recording FlexDecoder writes.</summary>
    public const string Cf32 = "cf32_le";

    /// <summary>Bytes per complex sample, or null if the format cannot be played.</summary>
    public static int? BytesPerSample(string dataType) => Normalise(dataType) switch
    {
        "cf32_le" => 8,
        "ci16_le" => 4,
        "ci8" or "cu8" => 2,
        _ => null,
    };

    /// <summary>
    /// The SigMF name for a format, accepting FlexDecoder's older sidecar spelling (<c>cf32le</c>).
    /// A real format (e.g. <c>rf32_le</c>) or a big-endian one gives its own name, which
    /// <see cref="BytesPerSample"/> then refuses.
    /// </summary>
    public static string Normalise(string dataType) => dataType.Trim().ToLowerInvariant() switch
    {
        "cf32le" or "cf32" => "cf32_le",
        "ci16le" or "ci16" => "ci16_le",
        var other => other,
    };

    /// <summary>Converts whole samples of <paramref name="bytes"/> to interleaved float I/Q.</summary>
    public static float[] ToFloat(ReadOnlySpan<byte> bytes, string dataType)
    {
        var size = BytesPerSample(dataType) ?? throw new NotSupportedException($"I/Q format {dataType} cannot be played (cf32_le, ci16_le, ci8 and cu8 can).");
        var pairs = bytes.Length / size;
        var output = new float[2 * pairs];
        switch (Normalise(dataType))
        {
            case "cf32_le":
                // Every platform .NET runs FlexDecoder on is little-endian.
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes[..(pairs * 8)]).CopyTo(output);
                break;
            case "ci16_le":
                for (var i = 0; i < 2 * pairs; i++)
                {
                    output[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(2 * i, 2)) / 32768f;
                }

                break;
            case "ci8":
                for (var i = 0; i < 2 * pairs; i++)
                {
                    output[i] = (sbyte)bytes[i] / 128f;
                }

                break;
            case "cu8":
                for (var i = 0; i < 2 * pairs; i++)
                {
                    output[i] = (bytes[i] - 127.5f) / 128f;
                }

                break;
        }

        return output;
    }
}
