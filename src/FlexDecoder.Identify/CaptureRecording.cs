using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlexDecoder.Signal.Recording;

namespace FlexDecoder.Identify;

/// <summary>
/// Saves an identifier capture as a SigMF recording, with one annotation per signal identified on
/// it: the band it occupies, its type as the label, and the confidence, trial decode and measured
/// features in FlexDecoder's own fields. SigDigger and inspectrum show the labels on the
/// waterfall; the files also make a labelled corpus for training a classifier.
/// </summary>
public static class CaptureRecording
{
    private static readonly JsonSerializerOptions FeatureJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>Writes the capture and its labels into <paramref name="folder"/>; returns the path of the metadata file.</summary>
    public static string Save(SignalCapture capture, IEnumerable<Identification> results, string folder)
    {
        Directory.CreateDirectory(folder);
        var name = $"identify-{capture.Start.UtcDateTime:yyyyMMdd-HHmmss}Z-{capture.CentreHz / 1e3:0}kHz";
        var basePath = Path.Combine(folder, name);
        for (var n = 2; File.Exists(SigMfMeta.MetaPath(basePath + SigMfMeta.MetaExtension)); n++)
        {
            basePath = Path.Combine(folder, $"{name}-{n}");
        }

        var dataPath = basePath + SigMfMeta.DataExtension;
        File.WriteAllBytes(dataPath, MemoryMarshal.AsBytes(capture.Samples.AsSpan()).ToArray());
        Describe(capture, results).Save(dataPath);
        return SigMfMeta.MetaPath(dataPath);
    }

    /// <summary>The SigMF description of the capture with an annotation for each identified signal.</summary>
    public static SigMfMeta Describe(SignalCapture capture, IEnumerable<Identification> results)
    {
        var count = capture.Samples.Length / 2;
        var annotations = results
            .Where(r => !r.OnlyNoiseFloor)
            .OrderBy(r => r.Features.CentreHz)
            .Select(r => Annotate(r, count))
            .ToList();
        return new SigMfMeta(IqSampleFormat.Cf32, capture.Rate, [new SigMfCapture(0, capture.CentreHz, capture.Start)], annotations,
            $"FlexDecoder signal identifier capture, {annotations.Count} signal{(annotations.Count == 1 ? "" : "s")} labelled",
            "FlexDecoder", capture.Source);
    }

    private static SigMfAnnotation Annotate(Identification r, long count)
    {
        var f = r.Features;

        // The band the signal occupies, as measured; the searched band if that falls outside it.
        var low = f.CentreHz - (f.BandwidthHz / 2);
        var high = f.CentreHz + (f.BandwidthHz / 2);
        if (low < r.LowHz - 1 || high > r.HighHz + 1)
        {
            (low, high) = (r.LowHz, r.HighHz);
        }

        var best = r.Best;
        var comment = best is null
            ? "Not recognised."
            : string.Create(CultureInfo.InvariantCulture,
                $"{best.Confidence:P0} confidence{(r.Confirmed ? ", confirmed by a trial decode" : "")}; {f.BandwidthHz:0} Hz wide, SNR {f.SnrDb:0} dB");
        var extra = new Dictionary<string, JsonNode?>
        {
            [$"{SigMfMeta.Extension}:signature"] = best?.Signature.Id,
            [$"{SigMfMeta.Extension}:modulation"] = best?.Signature.Modulation.ToString(),
            [$"{SigMfMeta.Extension}:confidence"] = best is null ? null : Math.Round(best.Confidence, 3),
            [$"{SigMfMeta.Extension}:confirmed"] = r.Confirmed,
            [$"{SigMfMeta.Extension}:candidates"] = new JsonArray([.. r.Candidates.Take(3).Select(c => (JsonNode)new JsonObject
            {
                ["signature"] = c.Signature.Id,
                ["match"] = Math.Round(c.Match, 3),
                ["confidence"] = Math.Round(c.Confidence, 3),
            })]),
            [$"{SigMfMeta.Extension}:features"] = JsonSerializer.SerializeToNode(f, FeatureJson),
        };
        return new SigMfAnnotation(0, count, Math.Round(low, 1), Math.Round(high, 1), best?.Signature.Name ?? "unknown", comment, extra);
    }

    /// <summary>
    /// Reads the start of an I/Q recording (SigMF in cf32, ci16, ci8 or cu8, or an older .cf32)
    /// as a capture, for identifying it offline: at most <paramref name="maxSeconds"/>.
    /// </summary>
    public static SignalCapture Load(string path, double maxSeconds = 60)
    {
        var meta = IqRecording.Load(path);
        var size = IqSampleFormat.BytesPerSample(meta.SampleFormat)
            ?? throw new InvalidDataException($"I/Q format {meta.SampleFormat} cannot be read.");
        var samples = (long)(maxSeconds * meta.SampleRate);
        if (meta.SampleCount is { } limit)
        {
            samples = Math.Min(samples, limit);
        }

        using var file = IqRecording.OpenSamples(IqRecording.SamplesPath(path));
        var bytes = new byte[Math.Min(file.Length, samples * size)];
        var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return new SignalCapture(IqSampleFormat.ToFloat(bytes.AsSpan(0, read - (read % size)), meta.SampleFormat), meta.SampleRate,
            meta.CenterFrequencyHz, meta.StartedAt, meta.Source);
    }
}
