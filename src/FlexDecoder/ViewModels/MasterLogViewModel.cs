using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Storage;

namespace FlexDecoder.ViewModels;

/// <summary>A type in the list on the left; <see cref="Type"/> null is "All types".</summary>
public sealed class LogTypeRow(string? type, string name, long count, long frequencies, DateTimeOffset? last)
{
    public string? Type { get; } = type;

    public string Name { get; } = name;

    public string CountText { get; } = count.ToString("N0", CultureInfo.InvariantCulture);

    public string FrequenciesText { get; } = frequencies.ToString("N0", CultureInfo.InvariantCulture);

    public string LastText { get; } = last is { } t ? t.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
}

/// <summary>A type on a frequency, over all time.</summary>
public sealed class LogFrequencyRow(LogFrequency f)
{
    public LogFrequency Frequency { get; } = f;

    public string FrequencyText { get; } = (f.FrequencyHz / 1e3).ToString("0.0", CultureInfo.InvariantCulture);

    public string Name { get; } = f.Name;

    public string FirstText { get; } = f.First.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string LastText { get; } = f.Last.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string CountText { get; } = f.Count.ToString("N0", CultureInfo.InvariantCulture);

    public string SnrText { get; } = f.BestSnrDb is { } s ? $"{s:0}" : "";

    /// <summary>"12 decoded · 3 identified · 40 imported", only the non-zero parts.</summary>
    public string HowText { get; } = string.Join(" · ", new[]
    {
        f.Decoded > 0 ? $"{f.Decoded:N0} decoded" : null,
        f.Identified > 0 ? $"{f.Identified:N0} identified" : null,
        f.Imported > 0 ? $"{f.Imported:N0} imported" : null,
    }.Where(s => s is not null));

    public string LastSummary { get; } = f.LastSummary;
}

/// <summary>One entry of the history.</summary>
public sealed class LogEntryRow(LogEntry e)
{
    public LogEntry Entry { get; } = e;

    public string TimeText { get; } = e.Time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string FrequencyText { get; } = (e.FrequencyHz / 1e3).ToString("0.000", CultureInfo.InvariantCulture);

    public string Name { get; } = e.Name;

    public string OriginText { get; } = e.Origin.ToString().ToLowerInvariant();

    public string SnrText { get; } = e.SnrDb is { } s ? $"{s:0}" : "";

    public string Source { get; } = e.Source;

    public string Summary { get; } = e.Summary.ReplaceLineEndings(" ");
}

/// <summary>
/// The master log: every type ever heard, the frequencies each was heard on, and the full
/// history of each, filtered by type, frequency and text.
/// </summary>
public sealed partial class MasterLogViewModel : ObservableObject
{
    private const int HistoryShown = 2000;

    private readonly MasterLog _log;
    private readonly DispatcherTimer _refresh;
    private bool _dirty;
    private int _query;

    // Set while the lists are rebuilt: clearing a list clears its grid's selection, which must not start another refresh.
    private bool _updating;

    // The last import's result, kept in the status line until the next import.
    private string _note = "";

    public MasterLogViewModel(MasterLog log)
    {
        _log = log;
        _log.Committed += (_, _) => _dirty = true;

        // New entries arrive in bursts (HFDL); refresh at most every few seconds.
        _refresh = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, async (_, _) =>
        {
            if (_dirty)
            {
                _dirty = false;
                await RefreshAsync();
            }
        }, Dispatcher.CurrentDispatcher);
        _refresh.Start();
        _ = RefreshAsync();
    }

    public ObservableCollection<LogTypeRow> Types { get; } = [];

    public ObservableCollection<LogFrequencyRow> Frequencies { get; } = [];

    public ObservableCollection<LogEntryRow> History { get; } = [];

    [ObservableProperty]
    private LogTypeRow? _selectedType;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AllFrequenciesCommand))]
    private LogFrequencyRow? _selectedFrequency;

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _historyTitle = "History";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportHfdlClientCommand))]
    private bool _isImporting;

    partial void OnSelectedTypeChanged(LogTypeRow? value)
    {
        if (!_updating)
        {
            _ = RefreshAsync(keepFrequency: false);
        }
    }

    partial void OnSelectedFrequencyChanged(LogFrequencyRow? value)
    {
        if (!_updating)
        {
            _ = RefreshHistoryAsync();
        }
    }

    partial void OnSearchChanged(string value) => _ = RefreshAsync(keepFrequency: false);

    [RelayCommand]
    private Task RefreshAsync() => RefreshAsync(keepFrequency: true);

    private bool HasFrequency() => SelectedFrequency is not null;

    /// <summary>Back from one frequency's history to the whole type's.</summary>
    [RelayCommand(CanExecute = nameof(HasFrequency))]
    private void AllFrequencies() => SelectedFrequency = null;

    private async Task RefreshAsync(bool keepFrequency)
    {
        var query = ++_query;
        var type = SelectedType?.Type;
        var text = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();
        var (types, frequencies, total) = await Task.Run(() => (_log.Types(), _log.Frequencies(type, text), _log.Count()));
        if (query != _query)
        {
            return;
        }

        // Types: keep the selection by type id.
        var selectedType = SelectedType?.Type;
        var selected = keepFrequency ? SelectedFrequency?.Frequency : null;
        _updating = true;
        var rows = new List<LogTypeRow> { new(null, "All types", total, types.Sum(t => t.Frequencies), types.Count > 0 ? types.Max(t => t.Last) : null) };
        rows.AddRange(types.Select(t => new LogTypeRow(t.Type, t.Name, t.Count, t.Frequencies, t.Last)));
        Replace(Types, rows);
        SetProperty(ref _selectedType, Types.FirstOrDefault(t => t.Type == selectedType) ?? Types[0], nameof(SelectedType));

        Replace(Frequencies, frequencies.Select(f => new LogFrequencyRow(f)));
        var again = selected is null ? null
            : Frequencies.FirstOrDefault(r => r.Frequency.Type == selected.Type && MasterLog.Bin(r.Frequency.FrequencyHz) == MasterLog.Bin(selected.FrequencyHz));
        SetProperty(ref _selectedFrequency, again, nameof(SelectedFrequency));
        _updating = false;
        AllFrequenciesCommand.NotifyCanExecuteChanged();

        Status = _note + (total == 0
            ? "Nothing logged yet. Every decode, every identified signal and imported history lands here, kept for good."
            : $"{total:N0} entries · {types.Count} type{(types.Count == 1 ? "" : "s")} · {types.Sum(t => t.Frequencies):N0} frequencies");
        await RefreshHistoryAsync();
    }

    private async Task RefreshHistoryAsync()
    {
        var query = ++_query;
        var f = SelectedFrequency?.Frequency;
        var type = f?.Type ?? SelectedType?.Type;
        var text = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();
        var entries = await Task.Run(() => _log.History(new LogQuery(type, f?.FrequencyHz, text, Limit: HistoryShown)));
        if (query != _query)
        {
            return;
        }

        Replace(History, entries.Select(e => new LogEntryRow(e)));
        var what = f is not null ? $"{f.Name} on {f.FrequencyHz / 1e3:0.0} kHz" : SelectedType is { Type: not null } t ? t.Name : "all types";
        HistoryTitle = $"History: {what}" + (entries.Count >= HistoryShown ? $" (newest {HistoryShown:N0})" : $" ({entries.Count:N0})");
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> rows)
    {
        target.Clear();
        foreach (var r in rows)
        {
            target.Add(r);
        }
    }

    private bool CanImport() => !IsImporting;

    /// <summary>Reads the HFDL Client's decode history (its log files) into the master log; each decode once.</summary>
    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportHfdlClientAsync()
    {
        var folder = HfdlClientHistory.DefaultFolder;
        if (!Directory.Exists(folder))
        {
            Status = $"No HFDL Client history found in {folder}.";
            return;
        }

        IsImporting = true;
        Status = $"Reading the HFDL Client history in {folder}…";
        try
        {
            var (read, before, after) = await Task.Run(async () =>
            {
                var before = _log.Count();
                var read = 0;
                foreach (var entry in HfdlClientHistory.Read(folder))
                {
                    _log.Add(entry);
                    read++;
                }

                await _log.FlushAsync().ConfigureAwait(false);
                return (read, before, _log.Count());
            });
            _note = $"HFDL Client: {read:N0} decode{(read == 1 ? "" : "s")} found, {after - before:N0} new. ";
            await RefreshAsync(keepFrequency: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not read the HFDL Client history: {ex.Message}";
        }
        finally
        {
            IsImporting = false;
        }
    }

    /// <summary>Saves the history shown (type, frequency and search as selected) as CSV.</summary>
    [RelayCommand]
    private void Export()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export the master log",
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"flexdecoder-masterlog-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var f = SelectedFrequency?.Frequency;
            var text = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();
            var entries = _log.History(new LogQuery(f?.Type ?? SelectedType?.Type, f?.FrequencyHz, text, Limit: int.MaxValue));
            File.WriteAllText(dialog.FileName, MasterLog.ToCsv(entries.Reverse()), new UTF8Encoding(true));
            Status = $"Exported {entries.Count:N0} entries to {dialog.FileName}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not export: {ex.Message}";
        }
    }
}
