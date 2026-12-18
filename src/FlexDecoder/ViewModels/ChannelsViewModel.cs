using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Engine;

namespace FlexDecoder.ViewModels;

/// <summary>One row of the channel list.</summary>
public sealed partial class ChannelRowViewModel(DecoderEngine engine, ChannelStatus status) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FrequencyText), nameof(StateText), nameof(StreamText), nameof(SnrText), nameof(CountsText), nameof(ModeName))]
    private ChannelStatus _status = status;

    public int Id => Status.Id;

    public string ModeName => Status.Auto ? $"{Status.ModeName} (auto)" : Status.ModeName;

    /// <summary>Added by the user, so it can be switched off or removed (a mode's own channels follow its settings).</summary>
    public bool IsUserChannel => !Status.Auto;

    public string FrequencyText => (Status.FrequencyHz / 1e3).ToString("0.0##", CultureInfo.InvariantCulture);

    public string StateText => Status.State switch
    {
        ChannelState.Running => Status.DroppedBlocks > 0 ? $"Running ({Status.DroppedBlocks:N0} blocks lost)" : "Running",
        ChannelState.NotCovered => "No stream",
        ChannelState.Disabled => "Off",
        ChannelState.Failed => $"Failed: {Status.Error}",
        ChannelState.UnknownMode => "Mode not installed",
        _ => Status.State.ToString(),
    };

    public string StreamText => Status.Stream ?? "";

    public string SnrText => Status.Stats.SnrDb is { } snr ? snr.ToString("0", CultureInfo.InvariantCulture) : "";

    public string CountsText => Status.State == ChannelState.Running ? $"{Status.Stats.Decoded:N0} / {Status.Stats.Found:N0}" : "";

    public bool Enabled
    {
        get => Status.Enabled;
        set
        {
            if (value != Status.Enabled)
            {
                engine.SetEnabled(Status.Id, value);
            }
        }
    }

    public void Update(ChannelStatus status)
    {
        var enabledChanged = status.Enabled != Status.Enabled;
        Status = status;
        if (enabledChanged)
        {
            OnPropertyChanged(nameof(Enabled));
        }
    }
}

public sealed partial class ChannelsViewModel : ObservableObject
{
    private readonly DecoderEngine _engine;
    private readonly IFrequencyDatabase _frequencies;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public ChannelsViewModel(DecoderEngine engine, IFrequencyDatabase frequencies)
    {
        _engine = engine;
        _frequencies = frequencies;
        Modes = engine.Modes;
        _selectedMode = Modes.FirstOrDefault();
        engine.ChannelsChanged += (_, _) => _dispatcher.InvokeAsync(Refresh);
        frequencies.Changed += (_, _) => _dispatcher.InvokeAsync(FilterKnown);
        new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), _dispatcher).Start();
        Refresh();
        FilterKnown();
    }

    public IReadOnlyList<IDecoderMode> Modes { get; }

    public ObservableCollection<ChannelRowViewModel> Channels { get; } = [];

    public ObservableCollection<KnownFrequency> KnownFrequencies { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    private IDecoderMode? _selectedMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    private string _frequencyKhz = "";

    [ObservableProperty]
    private string _knownFilter = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddKnownCommand), nameof(RemoveBookmarkCommand))]
    private KnownFrequency? _selectedKnown;

    [ObservableProperty]
    private string _message = "";

    public bool HasNoChannels => Channels.Count == 0;

    partial void OnKnownFilterChanged(string value) => FilterKnown();

    private bool CanAdd() => SelectedMode is not null && TryParseKhz(FrequencyKhz, out _);

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add()
    {
        if (SelectedMode is { } mode && TryParseKhz(FrequencyKhz, out var khz))
        {
            _engine.AddChannel(mode.Id, khz * 1e3);
            Message = $"Added {mode.DisplayName} on {khz:0.0##} kHz.";
            FrequencyKhz = "";
        }
    }

    private bool CanAddKnown() => SelectedKnown is not null;

    /// <summary>Adds the selected known frequency as a channel, with its own mode if installed, else the selected mode.</summary>
    [RelayCommand(CanExecute = nameof(CanAddKnown))]
    private void AddKnown()
    {
        if (SelectedKnown is not { } known)
        {
            return;
        }

        var mode = _engine.FindMode(known.ModeId) ?? SelectedMode;
        if (mode is null)
        {
            return;
        }

        _engine.AddChannel(mode.Id, known.FrequencyHz);
        Message = _engine.FindMode(known.ModeId) is null
            ? $"No {known.ModeId.ToUpperInvariant()} decoder yet; added {known.Name} with {mode.DisplayName}."
            : $"Added {known.Name} ({mode.DisplayName}).";
    }

    private bool CanRemoveBookmark() => SelectedKnown is { IsBookmark: true };

    [RelayCommand(CanExecute = nameof(CanRemoveBookmark))]
    private void RemoveBookmark()
    {
        if (SelectedKnown is { IsBookmark: true } known && _frequencies.RemoveBookmark(known))
        {
            Message = $"Removed bookmark {known.Name}.";
        }
    }

    [RelayCommand]
    private void Remove(ChannelRowViewModel? row)
    {
        if (row is not null)
        {
            _engine.RemoveChannel(row.Id);
        }
    }

    private void Refresh()
    {
        var statuses = _engine.GetChannelStatuses();
        var ids = statuses.Select(s => s.Id).ToHashSet();
        for (var i = Channels.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(Channels[i].Id))
            {
                Channels.RemoveAt(i);
            }
        }

        for (var i = 0; i < statuses.Count; i++)
        {
            var status = statuses[i];
            var row = Channels.FirstOrDefault(c => c.Id == status.Id);
            if (row is null)
            {
                Channels.Insert(Math.Min(i, Channels.Count), new ChannelRowViewModel(_engine, status));
            }
            else
            {
                row.Update(status);
            }
        }

        OnPropertyChanged(nameof(HasNoChannels));
    }

    private void FilterKnown()
    {
        var filter = KnownFilter.Trim();
        KnownFrequencies.Clear();
        foreach (var f in _frequencies.All.Where(f => filter.Length == 0
                     || f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                     || f.ModeId.Contains(filter, StringComparison.OrdinalIgnoreCase)
                     || (f.FrequencyHz / 1e3).ToString("0.0##", CultureInfo.InvariantCulture).StartsWith(filter, StringComparison.Ordinal)))
        {
            KnownFrequencies.Add(f);
        }
    }

    /// <summary>Up to 6 GHz: VHF channels such as APRS on 144.390 MHz need more than HF.</summary>
    private static bool TryParseKhz(string text, out double khz) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out khz) && khz is > 0 and < 6_000_000;
}
