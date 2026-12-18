using System.Text.Json;
using System.Text.Json.Serialization;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Identify;

/// <summary>The signal types the identifier knows: bundled ones, replaced or added to by the installed modes.</summary>
public sealed class SignatureDatabase
{
    private const string ResourceName = "FlexDecoder.Identify.signatures.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SignatureDatabase(IEnumerable<IDecoderMode> modes)
        : this(Bundled, modes.SelectMany(m => m.Signatures))
    {
    }

    public SignatureDatabase(IEnumerable<SignalSignature> bundled, IEnumerable<SignalSignature> fromModes)
    {
        var all = bundled.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var s in fromModes)
        {
            all[s.Id] = s;
        }

        All = [.. all.Values.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public IReadOnlyList<SignalSignature> All { get; }

    public SignalSignature? Find(string id) => All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The signatures shipped with the identifier.</summary>
    public static IReadOnlyList<SignalSignature> Bundled { get; } = Load();

    private static List<SignalSignature> Load()
    {
        using var stream = typeof(SignatureDatabase).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        return JsonSerializer.Deserialize<FileModel>(stream, JsonOptions)?.Signatures
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is empty.");
    }

    private sealed record FileModel(List<SignalSignature> Signatures);
}
