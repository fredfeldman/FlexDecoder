using System.Globalization;
using System.Reflection;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The tables taken from the A/322 annexes, held as text resources (Tables/*.txt): lines starting
/// with '#' are comments, lines starting with '=' open a section.
/// </summary>
internal static class Atsc3Tables
{
    public static IEnumerable<string> Lines(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Atsc3." + name)
            ?? throw new InvalidOperationException($"Missing table {name}.");
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length > 0 && line[0] != '#')
                yield return line;
        }
    }

    public static int[] Integers(string line) =>
        Integers(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static int[] Integers(IEnumerable<string> fields) =>
        [.. fields.Select(f => int.Parse(f, CultureInfo.InvariantCulture))];

    public static double[] Doubles(string line) =>
        [.. line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(f => double.Parse(f, CultureInfo.InvariantCulture))];

    /// <summary>Sections as (header fields after '=', data lines).</summary>
    public static IEnumerable<(string[] Header, List<string> Data)> Sections(string name)
    {
        string[]? header = null;
        var data = new List<string>();
        foreach (var line in Lines(name))
        {
            if (line[0] == '=')
            {
                if (header is not null)
                    yield return (header, data);
                header = line[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                data = [];
            }
            else
                data.Add(line);
        }
        if (header is not null)
            yield return (header, data);
    }
}
