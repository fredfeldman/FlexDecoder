using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Storage;

namespace FlexDecoder.ViewModels;

/// <summary>One frequency in the database.</summary>
public sealed class FrequencyRecordRow(FrequencyRecord record, DateTimeOffset now)
{
    public FrequencyRecord Record => record;

    public string FrequencyText => record.FrequencyText;

    public string Type => record.Type;

    public string Name => record.Name;

    public string CategoryText => record.Category?.ToString() ?? "";

    public string OriginText => record.Origin switch
    {
        FrequencyOrigin.Bundled => "Listed",
        FrequencyOrigin.Bookmark => "Bookmark",
        FrequencyOrigin.Learned => "Learned",
        _ => "Found",
    };

    public string LastHeardText => Time(record.LastHeard);

    public string AgoText => record.LastHeard is { } t ? Ago(now - t) : "never";

    public string FirstHeardText => Time(record.FirstHeard);

    public string HeardText => record.Heard == 0 ? "" : record.Heard.ToString("N0", CultureInfo.InvariantCulture);

    public string LastReportedText => Time(record.LastReported);

    public string Note => record.Note;

    private static string Time(DateTimeOffset? t) => t is { } v ? v.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";

    private static string Ago(TimeSpan span) => span.TotalMinutes < 1 ? "just now"
        : span.TotalHours < 1 ? $"{span.TotalMinutes:0} min"
        : span.TotalDays < 2 ? $"{span.TotalHours:0} h"
        : $"{span.TotalDays:0} d";
}

/// <summary>
/// The frequency database: every known frequency (listed, HFDL system table and learned, voice
/// frequencies from messages, bookmarks) and every frequency something was heard on, with when it
/// was first and last heard.
/// </summary>
public sealed partial class FrequenciesViewModel : ObservableObject
{
    public static IReadOnlyList<string> ShowChoices { get; } = ["All", "Heard", "Never heard", "Found on the air", "Learned", "Bookmarks"];

    private readonly IFrequencyDatabase _database;
    private readonly MasterLog _log;
    private IReadOnlyList<FrequencyRecord> _records = [];
    private bool _dirty = true;

    public FrequenciesViewModel(IFrequencyDatabase database, MasterLog log)
    {
        _database = database;
        _log = log;
        _database.Changed += (_, _) => _dirty = true;
        _log.Committed += (_, _) => _dirty = true;
        new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, async (_, _) =>
        {
            if (_dirty)
            {
                await RefreshAsync();
            }
        }, Dispatcher.CurrentDispatcher).Start();
    }

    public ObservableCollection<FrequencyRecordRow> Rows { get; } = [];

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty]
    private string _show = "All";

    [ObservableProperty]
    private string _status = "Loading…";

    partial void OnSearchChanged(string value) => Filter();

    partial void OnShowChanged(string value) => Filter();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _dirty = false;
        var known = _database.All;
        try
        {
            _records = await Task.Run(() => FrequencyDirectory.Build(known, _log.Frequencies(limit: int.MaxValue), _log.NotedFrequencies()));
        }
        catch (Exception ex)
        {
            Status = $"Could not read the master log: {ex.Message}";
            return;
        }

        Filter();
    }

    [RelayCommand]
    private void Export()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export the frequency database",
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"flexdecoder-frequencies-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var shown = Rows.Select(r => r.Record).ToList();
            File.WriteAllText(dialog.FileName, FrequencyDirectory.ToCsv(shown), new UTF8Encoding(true));
            Status = $"Exported {shown.Count:N0} frequencies to {dialog.FileName}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not export: {ex.Message}";
        }
    }

    private void Filter()
    {
        var text = Search.Trim();
        var now = DateTimeOffset.UtcNow;
        var shown = _records.Where(r => Show switch
        {
            "Heard" => r.LastHeard is not null,
            "Never heard" => r.LastHeard is null,
            "Found on the air" => r.Origin == FrequencyOrigin.Found,
            "Learned" => r.Origin == FrequencyOrigin.Learned,
            "Bookmarks" => r.Origin == FrequencyOrigin.Bookmark,
            _ => true,
        }).Where(r => text.Length == 0
            || r.FrequencyText.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Type.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Note.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();

        Rows.Clear();
        foreach (var r in shown)
        {
            Rows.Add(new FrequencyRecordRow(r, now));
        }

        var heard = _records.Count(r => r.LastHeard is not null);
        var found = _records.Count(r => r.Origin == FrequencyOrigin.Found);
        var learned = _records.Count(r => r.Origin == FrequencyOrigin.Learned);
        var day = _records.Count(r => r.LastHeard is { } t && now - t < TimeSpan.FromDays(1));
        Status = $"{_records.Count:N0} frequencies · {heard:N0} heard ({day:N0} in the last 24 h) · {found:N0} found on the air · {learned:N0} learned"
            + (shown.Count != _records.Count ? $" · showing {shown.Count:N0}" : "");
    }
}
