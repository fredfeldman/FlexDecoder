using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Engine;
using FlexDecoder.Services;
using FlexDecoder.Storage;

namespace FlexDecoder.ViewModels;

/// <summary>One row of the message list.</summary>
public sealed record MessageRow(DecodedMessage Message, string ModeName)
{
    public string TimeText => Message.Time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string FrequencyText => (Message.FrequencyHz / 1e3).ToString("0.0##", CultureInfo.InvariantCulture);

    public string SnrText => Message.SnrDb is { } snr ? snr.ToString("0", CultureInfo.InvariantCulture) : "";

    public string Summary => Message.Summary;

    public string Details
    {
        get
        {
            var m = Message;
            var text = new StringBuilder()
                .AppendLine(CultureInfo.InvariantCulture, $"{m.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss.fff} UTC   {ModeName}   {m.FrequencyHz / 1e3:0.0##} kHz   {(m.SnrDb is { } s ? $"SNR {s:0.0} dB" : "")}")
                .AppendLine(CultureInfo.InvariantCulture, $"Source: {m.Source}")
                .AppendLine()
                .AppendLine(m.Summary);
            if (m.Fields.Count > 0)
            {
                text.AppendLine();
                var width = m.Fields.Max(f => f.Key.Length);
                foreach (var (key, value) in m.Fields)
                {
                    text.AppendLine(CultureInfo.InvariantCulture, $"{key.PadRight(width)}  {value}");
                }
            }

            if (!string.IsNullOrEmpty(m.Raw))
            {
                text.AppendLine().AppendLine("Raw:").AppendLine(m.Raw);
            }

            return text.ToString();
        }
    }
}

/// <summary>A choice in the mode filter: null ID means every mode.</summary>
public sealed record ModeFilterOption(string? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class MessagesViewModel : ObservableObject
{
    private const int MaxRows = 5000;

    private readonly MessageService _messages;
    private readonly DecoderEngine _engine;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private int _held;
    private int _reloadVersion;

    public MessagesViewModel(MessageService messages, DecoderEngine engine)
    {
        _messages = messages;
        _engine = engine;
        _modeFilter = ModeFilters[0];
        _messages.EventReceived += (_, e) =>
        {
            // Image lines (WEFAX) come several a second and are drawn by their own page.
            if (e is not DecodedImage)
            {
                _dispatcher.InvokeAsync(() => OnEvent(e));
            }
        };
    }

    public ObservableCollection<MessageRow> Messages { get; } = [];

    public ObservableCollection<ModeFilterOption> ModeFilters { get; } = [new(null, "All modes")];

    /// <summary>Raised after a live row is added, so the view can scroll to it.</summary>
    public event EventHandler<MessageRow>? RowAdded;

    [ObservableProperty]
    private ModeFilterOption _modeFilter;

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _autoScroll = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDetails))]
    private MessageRow? _selectedMessage;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _lastDecoderStatus = "";

    public string SelectedDetails => SelectedMessage?.Details ?? "Select a message to see everything it carried.";

    public bool IsListEmpty => Messages.Count == 0;

    partial void OnModeFilterChanged(ModeFilterOption value) => _ = ReloadAsync();

    partial void OnSearchTextChanged(string value) => _ = ReloadAsync();

    partial void OnIsPausedChanged(bool value)
    {
        if (!value && _held > 0)
        {
            _ = ReloadAsync();
        }
    }

    /// <summary>Loads the newest matching messages from the history. Called when the page opens and when filters change.</summary>
    public async Task ReloadAsync()
    {
        RefreshModeFilters();
        if (_messages.Store is not { } store)
        {
            return;
        }

        var version = ++_reloadVersion;
        var query = new MessageQuery(ModeFilter.Id, string.IsNullOrWhiteSpace(SearchText) ? null : SearchText, Limit: MaxRows);
        IReadOnlyList<StoredMessage> rows;
        try
        {
            await store.FlushAsync();
            rows = await Task.Run(() => store.Query(query));
        }
        catch (Exception ex)
        {
            Status = $"Could not read the history: {ex.Message}";
            return;
        }

        if (version != _reloadVersion)
        {
            return; // a newer reload started meanwhile
        }

        _held = 0;
        Messages.Clear();
        foreach (var row in rows)
        {
            Messages.Add(ToRow(row.Message));
        }

        UpdateStatus();
        if (Messages.Count > 0)
        {
            RowAdded?.Invoke(this, Messages[^1]);
        }
    }

    private void OnEvent(DecodeEvent e)
    {
        if (e is DecoderStatus status)
        {
            LastDecoderStatus = $"{status.Time.UtcDateTime:HH:mm:ss} {status.ModeId} {status.FrequencyHz / 1e3:0.0##} kHz: {status.Text}";
            return;
        }

        if (e is not DecodedMessage message || !Matches(message))
        {
            return;
        }

        if (IsPaused)
        {
            _held++;
            UpdateStatus();
            return;
        }

        var row = ToRow(message);
        Messages.Add(row);
        while (Messages.Count > MaxRows)
        {
            Messages.RemoveAt(0);
        }

        UpdateStatus();
        RowAdded?.Invoke(this, row);
    }

    private bool Matches(DecodedMessage m)
    {
        if (ModeFilter.Id is { } mode && m.ModeId != mode)
        {
            return false;
        }

        var text = SearchText.Trim();
        return text.Length == 0
            || m.Summary.Contains(text, StringComparison.OrdinalIgnoreCase)
            || (m.Raw?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
            || m.Fields.Any(f => f.Key.Contains(text, StringComparison.OrdinalIgnoreCase) || f.Value.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    private MessageRow ToRow(DecodedMessage m) => new(m, _engine.FindMode(m.ModeId)?.DisplayName ?? m.ModeId);

    private void UpdateStatus()
    {
        Status = $"{Messages.Count:N0} shown" + (IsPaused && _held > 0 ? $", {_held:N0} new while paused" : "");
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void RefreshModeFilters()
    {
        var ids = _engine.Modes.Select(m => m.Id).Concat(_messages.Store?.StoredModes() ?? []).Distinct();
        foreach (var id in ids.Where(id => ModeFilters.All(f => f.Id != id)))
        {
            ModeFilters.Add(new ModeFilterOption(id, _engine.FindMode(id)?.DisplayName ?? id));
        }
    }

    [RelayCommand]
    private void ClearView()
    {
        Messages.Clear();
        _held = 0;
        UpdateStatus();
    }

    [RelayCommand]
    private void Export()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export messages",
            Filter = "CSV (*.csv)|*.csv|JSON (*.json)|*.json",
            FileName = $"flexdecoder-messages-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var rows = Messages.Select(r => r.Message).ToList();
        try
        {
            using var stream = File.Create(dialog.FileName);
            if (dialog.FilterIndex == 2)
            {
                MessageExport.WriteJson(stream, rows);
            }
            else
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(true));
                MessageExport.WriteCsv(writer, rows);
            }

            Status = $"Exported {rows.Count:N0} message(s) to {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Export failed: {ex.Message}";
        }
    }
}
