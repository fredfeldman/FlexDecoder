using System.Text.Json;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Identify;

/// <summary>One signal heard: where, when, what it was taken for.</summary>
public sealed record ActivityEntry(
    DateTimeOffset Time,
    string Source,
    double FrequencyHz,
    double BandwidthHz,
    double SnrDb,
    string SignatureId,
    string Name,
    double Confidence,
    bool Confirmed);

/// <summary>Signals heard over time, kept in a JSON-lines file (newest last).</summary>
public sealed class ActivityLog
{
    private const int Kept = 5000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string? _path;
    private readonly Lock _lock = new();
    private readonly List<ActivityEntry> _entries = [];

    /// <param name="path">File to keep the log in; null keeps it in memory only.</param>
    public ActivityLog(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path))
        {
            return;
        }

        foreach (var line in File.ReadLines(path).TakeLast(Kept))
        {
            try
            {
                if (JsonSerializer.Deserialize<ActivityEntry>(line, JsonOptions) is { } e)
                {
                    _entries.Add(e);
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    public event EventHandler<ActivityEntry>? Added;

    public IReadOnlyList<ActivityEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(ActivityEntry entry)
    {
        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > Kept * 2)
            {
                _entries.RemoveRange(0, _entries.Count - Kept);
                Rewrite();
            }
            else if (_path is not null && !SimulatedStream.Is(entry.Source))
            {
                // Simulated signals are shown but not kept.
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    File.AppendAllText(_path, JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine);
                }
                catch (IOException)
                {
                }
            }
        }

        Added?.Invoke(this, entry);
    }

    /// <summary>
    /// For each signal type and frequency (rounded to 1 kHz), how often it was heard in each UTC
    /// hour of the day.
    /// </summary>
    public IReadOnlyList<(string Name, double FrequencyKhz, int[] ByHour)> ByHour()
    {
        lock (_lock)
        {
            return [.. _entries
                .GroupBy(e => (e.Name, Khz: Math.Round(e.FrequencyHz / 1e3)))
                .Select(g =>
                {
                    var hours = new int[24];
                    foreach (var e in g)
                    {
                        hours[e.Time.UtcDateTime.Hour]++;
                    }

                    return (g.Key.Name, g.Key.Khz, hours);
                })
                .OrderBy(x => x.Khz)];
        }
    }

    private void Rewrite()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            File.WriteAllLines(_path, _entries.Where(e => !SimulatedStream.Is(e.Source)).Select(e => JsonSerializer.Serialize(e, JsonOptions)));
        }
        catch (IOException)
        {
        }
    }
}
