using System.Globalization;

namespace FlexDecoder.Signal.Flex;

/// <summary>
/// A status line split into its object words and <c>key=value</c> fields, e.g.
/// <c>display pan 0x40000000 center=8.9 bandwidth=0.192 daxiq_channel=1</c> gives
/// object "display pan", ID 0x40000000 and three fields.
/// </summary>
public sealed record FlexStatus(string Object, uint? Id, IReadOnlyDictionary<string, string> Fields)
{
    public static FlexStatus Parse(string text)
    {
        var words = new List<string>();
        uint? id = null;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq > 0)
            {
                fields[token[..eq]] = token[(eq + 1)..];
            }
            else if (id is null && fields.Count == 0 && token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                     && uint.TryParse(token[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
            {
                id = parsed;
            }
            else if (fields.Count == 0 && id is null)
            {
                words.Add(token);
            }
        }

        return new FlexStatus(string.Join(' ', words), id, fields);
    }

    public int? GetInt(string key) =>
        Fields.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    public double? GetDouble(string key) =>
        Fields.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}
