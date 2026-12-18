using System.Globalization;
using System.Text.RegularExpressions;

namespace FlexDecoder.Storage;

/// <summary>
/// Reads the HFDL Client's decode history from its log files (it keeps no message database):
/// each decoded burst is a line like
/// <c>2026-12-08 09:52:53.480 -06:00 [INF] HFDL_Client.Services.HfdlService: HFDL 13276 kHz: SPDU, CRC OK, 300 bps, 1.8 s interleaver, +1.0 Hz, SNR 9 dB</c>.
/// Only bursts that passed their CRC are taken. Read-only: nothing in the HFDL Client's folder is changed.
/// </summary>
public static partial class HfdlClientHistory
{
    public const string Source = "HFDL Client";

    /// <summary>Where the HFDL Client keeps its files (%APPDATA%\HFDL Client).</summary>
    public static string DefaultFolder { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HFDL Client");

    [GeneratedRegex(@"^(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d) \[\w+\] [\w.]+: HFDL (?<khz>[\d.]+) kHz: (?<kind>[^,]+), CRC OK(?<rest>.*)$")]
    private static partial Regex DecodeLine();

    [GeneratedRegex(@"SNR (?<snr>-?\d+(\.\d+)?) dB")]
    private static partial Regex Snr();

    /// <summary>The decodes in one log line, or null for any other line.</summary>
    public static LogEntry? Parse(string line, string name = "HFDL")
    {
        var m = DecodeLine().Match(line);
        if (!m.Success
            || !DateTimeOffset.TryParseExact(m.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)
            || !double.TryParse(m.Groups["khz"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var khz))
        {
            return null;
        }

        var rest = m.Groups["rest"].Value.TrimStart(',', ' ');
        double? snr = Snr().Match(rest) is { Success: true } s ? double.Parse(s.Groups["snr"].Value, CultureInfo.InvariantCulture) : null;
        var summary = $"{m.Groups["kind"].Value.Trim()}, {rest}".TrimEnd(',', ' ');
        return new LogEntry(time, "hfdl", name, khz * 1e3, Source, LogOrigin.Imported, summary, snr,
            Key: $"hfdlclient:{time.ToUnixTimeMilliseconds()}:{khz}:{m.Groups["kind"].Value.Trim()}");
    }

    /// <summary>Every decode in the log files under <paramref name="folder"/> (its <c>logs</c> folder, or the folder itself).</summary>
    public static IEnumerable<LogEntry> Read(string folder, string name = "HFDL")
    {
        var logs = Directory.Exists(System.IO.Path.Combine(folder, "logs")) ? System.IO.Path.Combine(folder, "logs") : folder;
        foreach (var file in Directory.EnumerateFiles(logs, "*.log").Order(StringComparer.Ordinal))
        {
            // The client may be running and writing the file: share it.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (Parse(line, name) is { } entry)
                {
                    yield return entry;
                }
            }
        }
    }
}
