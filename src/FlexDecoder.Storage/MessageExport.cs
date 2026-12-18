using System.Globalization;
using System.Text;
using System.Text.Json;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Storage;

/// <summary>Writes messages to CSV or JSON for use elsewhere.</summary>
public static class MessageExport
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>CSV (RFC 4180, UTF-8): time (UTC, ISO 8601), mode, frequency kHz, SNR, source, summary, fields, raw.</summary>
    public static void WriteCsv(TextWriter writer, IEnumerable<DecodedMessage> messages)
    {
        writer.WriteLine("time_utc,mode,frequency_khz,snr_db,source,summary,fields,raw");
        foreach (var m in messages)
        {
            var fields = string.Join("; ", m.Fields.Select(f => $"{f.Key}={f.Value}"));
            writer.WriteLine(string.Join(',',
                m.Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                Csv(m.ModeId),
                (m.FrequencyHz / 1e3).ToString("0.###", CultureInfo.InvariantCulture),
                m.SnrDb is { } snr ? snr.ToString("0.0", CultureInfo.InvariantCulture) : "",
                Csv(m.Source),
                Csv(m.Summary),
                Csv(fields),
                Csv(m.Raw ?? "")));
        }
    }

    /// <summary>A JSON array of messages, fields as an object.</summary>
    public static void WriteJson(Stream stream, IEnumerable<DecodedMessage> messages)
    {
        var rows = messages.Select(m => new
        {
            time = m.Time.UtcDateTime,
            mode = m.ModeId,
            frequencyHz = m.FrequencyHz,
            snrDb = m.SnrDb,
            source = m.Source,
            summary = m.Summary,
            fields = m.Fields.GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.Last().Value),
            raw = m.Raw,
        });
        JsonSerializer.Serialize(stream, rows, JsonOptions);
    }

    private static string Csv(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
}
