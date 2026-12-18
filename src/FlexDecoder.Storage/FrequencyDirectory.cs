using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;

namespace FlexDecoder.Storage;

/// <summary>Where a frequency in the directory comes from.</summary>
public enum FrequencyOrigin
{
    /// <summary>Bundled with the app (published lists, the HFDL system table).</summary>
    Bundled,

    /// <summary>Added by the user.</summary>
    Bookmark,

    /// <summary>Learned on the air: an HFDL station heard off its list, a voice frequency in a message.</summary>
    Learned,

    /// <summary>Not in any list, but something was decoded or identified there.</summary>
    Found,
}

/// <summary>One frequency, known or found, and when it was last heard.</summary>
/// <param name="FrequencyHz">Published (dial) frequency for known entries; where it was heard for found ones.</param>
/// <param name="Type">Mode or signal type id.</param>
/// <param name="LastHeard">Last decode, identification, import or transmission heard there.</param>
/// <param name="Heard">How many times (decodes, identifications, imports and noted transmissions).</param>
/// <param name="LastReported">Last time a station said it is in use or a message gave it.</param>
/// <param name="Note">Where it was learned from, or the latest decode there.</param>
public sealed record FrequencyRecord(
    double FrequencyHz,
    string Type,
    string Name,
    ModeCategory? Category,
    FrequencyOrigin Origin,
    DateTimeOffset? FirstHeard,
    DateTimeOffset? LastHeard,
    long Heard,
    DateTimeOffset? LastReported,
    string Note)
{
    public string FrequencyText => (FrequencyHz / 1e3).ToString("0.0##", CultureInfo.InvariantCulture);
}

/// <summary>
/// Joins every known frequency with what the master log and the frequency notes hold, and adds
/// the frequencies something was heard on that no list has.
/// </summary>
public static class FrequencyDirectory
{
    /// <summary>A log or note within this of a known entry (its published frequency or its centre) belongs to it.</summary>
    public const double MatchHz = 150;

    public static IReadOnlyList<FrequencyRecord> Build(IEnumerable<KnownFrequency> known, IEnumerable<LogFrequency> logged, IEnumerable<NotedFrequency> noted)
    {
        var log = logged.ToList();
        var notes = noted.ToList();
        var usedLog = new HashSet<LogFrequency>();
        var usedNotes = new HashSet<NotedFrequency>();
        var records = new List<FrequencyRecord>();

        foreach (var k in known)
        {
            bool Near(string type, double hz) => string.Equals(type, k.ModeId, StringComparison.OrdinalIgnoreCase)
                && (Math.Abs(hz - k.FrequencyHz) <= MatchHz || Math.Abs(hz - k.CentreHz) <= Math.Max(MatchHz, k.BandwidthHz / 2));
            var l = log.Where(x => Near(x.Type, x.FrequencyHz)).ToList();
            var n = notes.Where(x => Near(x.Type, x.FrequencyHz)).ToList();
            usedLog.UnionWith(l);
            usedNotes.UnionWith(n);
            var heardNotes = n.Where(x => x.Evidence == FrequencyEvidence.Heard).ToList();
            var reported = n.Where(x => x.Evidence != FrequencyEvidence.Heard).ToList();
            var origin = k.IsBookmark ? FrequencyOrigin.Bookmark : k.LearnedFrom is not null ? FrequencyOrigin.Learned : FrequencyOrigin.Bundled;
            var latest = l.OrderByDescending(x => x.Last).FirstOrDefault();
            records.Add(new FrequencyRecord(
                k.FrequencyHz, k.ModeId, k.Name, k.Category, origin,
                Min(l.Select(x => x.First).Concat(heardNotes.Select(x => x.First))),
                Max(l.Select(x => x.Last).Concat(heardNotes.Select(x => x.Last))),
                l.Sum(x => x.Count) + heardNotes.Sum(x => x.Count),
                Max(reported.Select(x => x.Last)),
                k.LearnedFrom ?? latest?.LastSummary ?? reported.OrderByDescending(x => x.Last).FirstOrDefault()?.Note ?? ""));
        }

        // Heard where no list has anything: one record per type and 100 Hz bin.
        foreach (var l in log.Where(x => !usedLog.Contains(x)))
        {
            records.Add(new FrequencyRecord(l.FrequencyHz, l.Type, l.Name, null, FrequencyOrigin.Found, l.First, l.Last, l.Count, null, l.LastSummary));
        }

        foreach (var group in notes.Where(x => !usedNotes.Contains(x)).GroupBy(x => (x.Type, MasterLog.Bin(x.FrequencyHz))))
        {
            var heard = group.Where(x => x.Evidence == FrequencyEvidence.Heard).ToList();
            var reported = group.Where(x => x.Evidence != FrequencyEvidence.Heard).ToList();
            var first = group.OrderByDescending(x => x.Last).First();
            records.Add(new FrequencyRecord(first.FrequencyHz, first.Type, first.Name, null, FrequencyOrigin.Found,
                Min(heard.Select(x => x.First)), Max(heard.Select(x => x.Last)), heard.Sum(x => x.Count), Max(reported.Select(x => x.Last)), first.Note));
        }

        return [.. records.OrderBy(r => r.FrequencyHz).ThenBy(r => r.Type, StringComparer.Ordinal)];
    }

    /// <summary>The directory as CSV (UTC times, kHz).</summary>
    public static string ToCsv(IEnumerable<FrequencyRecord> records)
    {
        var text = new System.Text.StringBuilder("khz,type,name,category,origin,first_heard_utc,last_heard_utc,heard,last_reported_utc,note\n");
        static string T(DateTimeOffset? t) => t is { } v ? v.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "";
        static string Csv(string s) => s.IndexOfAny([',', '"', '\n', '\r']) < 0 ? s : "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        foreach (var r in records)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{r.FrequencyText},{Csv(r.Type)},{Csv(r.Name)},{r.Category},{r.Origin},{T(r.FirstHeard)},{T(r.LastHeard)},{r.Heard},{T(r.LastReported)},{Csv(r.Note)}\n");
        }

        return text.ToString();
    }

    private static DateTimeOffset? Min(IEnumerable<DateTimeOffset> times) => times.Select(t => (DateTimeOffset?)t).Min();

    private static DateTimeOffset? Max(IEnumerable<DateTimeOffset> times) => times.Select(t => (DateTimeOffset?)t).Max();
}
