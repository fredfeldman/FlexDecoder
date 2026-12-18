using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlexDecoder.Signal.Recording;

/// <summary>
/// Description of an I/Q recording. Two layouts are read:
/// <list type="bullet">
/// <item>SigMF (what FlexDecoder writes): <c>&lt;name&gt;.sigmf-data</c> holding the samples and
/// <c>&lt;name&gt;.sigmf-meta</c> describing them (see <see cref="SigMfMeta"/>);</item>
/// <item>FlexDecoder's earlier layout: raw <c>.cf32</c> samples with a <c>&lt;name&gt;.json</c> sidecar.</item>
/// </list>
/// Either way, cf32 samples are raw little-endian float32 I/Q, which dumphfdl can also read, e.g.
/// <c>dumphfdl --iq-file x.sigmf-data --sample-format CF32 --sample-rate R --centerfreq F_kHz ...</c>.
/// </summary>
/// <param name="SampleFormat">SigMF datatype (<c>cf32_le</c>, <c>ci16_le</c>, <c>ci8</c>, <c>cu8</c>); older sidecars say <c>cf32le</c>.</param>
/// <param name="SampleCount">Samples to play, when the file holds more than one tuning: up to where the frequency first changes.</param>
public sealed record IqRecording(
    double SampleRate,
    double CenterFrequencyHz,
    DateTimeOffset StartedAt,
    string Source,
    string SampleFormat = IqSampleFormat.Cf32,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SampleCount = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string SidecarPath(string samplesPath) => Path.ChangeExtension(samplesPath, ".json");

    /// <summary>The file holding the samples: the <c>.sigmf-data</c> of a SigMF recording (whichever of its files is named), else the path itself.</summary>
    public static string SamplesPath(string path) => SigMfMeta.IsSigMf(path) ? SigMfMeta.DataPath(path) : path;

    /// <summary>
    /// Opens a samples file for reading, also while <see cref="IqRecorder"/> is still writing it:
    /// a plain <see cref="File.OpenRead"/> refuses a file another handle has open for writing.
    /// A recording in progress can end part-way through a sample, so read whole samples only.
    /// </summary>
    public static FileStream OpenSamples(string samplesPath, int bufferSize = 4096, bool useAsync = false) =>
        new(samplesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, useAsync);

    /// <summary>Writes the description beside the samples: SigMF metadata for a <c>.sigmf-data</c> file, else a <c>.json</c> sidecar.</summary>
    public void Save(string samplesPath)
    {
        if (SigMfMeta.IsSigMf(samplesPath))
        {
            new SigMfMeta(IqSampleFormat.Normalise(SampleFormat), SampleRate, [new SigMfCapture(0, CenterFrequencyHz, StartedAt)], [],
                Recorder: "FlexDecoder", Hardware: Source).Save(samplesPath);
        }
        else
        {
            File.WriteAllText(SidecarPath(samplesPath), JsonSerializer.Serialize(this, JsonOptions));
        }
    }

    public static IqRecording Load(string samplesPath)
    {
        if (!SigMfMeta.IsSigMf(samplesPath))
        {
            return JsonSerializer.Deserialize<IqRecording>(File.ReadAllText(SidecarPath(samplesPath)), JsonOptions)
                ?? throw new InvalidDataException($"{SidecarPath(samplesPath)} is empty.");
        }

        var meta = SigMfMeta.Load(samplesPath);
        if (IqSampleFormat.BytesPerSample(meta.DataType) is null)
        {
            throw new InvalidDataException($"{Path.GetFileName(SigMfMeta.MetaPath(samplesPath))}: I/Q format {meta.DataType} cannot be played (cf32_le, ci16_le, ci8 and cu8 can).");
        }

        // One tuning per stream: stop where a later segment moves the frequency.
        var first = meta.FrequencyHz;
        long? count = meta.Captures.Skip(1).FirstOrDefault(c => c.FrequencyHz is { } f && f != first)?.SampleStart;
        var started = meta.Time ?? new DateTimeOffset(File.GetLastWriteTimeUtc(SigMfMeta.DataPath(samplesPath)), TimeSpan.Zero);
        return new IqRecording(meta.SampleRate, first ?? 0, started, meta.Hardware ?? meta.Recorder ?? "SigMF recording",
            IqSampleFormat.Normalise(meta.DataType), count);
    }
}
