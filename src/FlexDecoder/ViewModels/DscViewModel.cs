using System.Collections.ObjectModel;
using System.Globalization;
using System.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Fsk.Dsc;

namespace FlexDecoder.ViewModels;

/// <summary>One DSC call in the list.</summary>
public sealed class DscRow(DscReception r)
{
    public DscReception Reception { get; } = r;

    public DscCall Call => Reception.Call;

    public string TimeText => Reception.Time.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string FrequencyText => Reception.FrequencyKhz.ToString("0.0", CultureInfo.InvariantCulture);

    public string Priority => Call.Priority;

    public string Format => Call.FormatName;

    public string From => DscCall.Station(Call.From);

    public string To => Call.To is null ? "" : Call.Format == 102 ? $"area {Call.To}" : DscCall.Station(Call.To);

    public string Summary => Call.Summary;

    public bool Alert => Call.IsDistress || Call.IsUrgency;

    public string Details => string.Join(Environment.NewLine,
        DscDecoderMode.ToMessage(Reception).Fields.Select(f => $"{f.Key}: {f.Value}"))
        + Environment.NewLine + "Symbols: " + DscDecoderMode.ToMessage(Reception).Raw;
}

public sealed partial class DscViewModel : ObservableObject
{
    private const int MaxRows = 1000;

    private readonly DecoderEngine _engine;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public DscViewModel(DscDecoderMode dsc, VhfDscDecoderMode vhfDsc, DecoderEngine engine, ISettingsService settings)
    {
        _engine = engine;
        _settings = settings;
        _alertSound = settings.Current.Dsc.AlertSound;
        dsc.CallDecoded += (_, r) => _dispatcher.InvokeAsync(() => Add(r));
        vhfDsc.CallDecoded += (_, r) => _dispatcher.InvokeAsync(() => Add(r));
        new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshStatus(), _dispatcher).Start();
        RefreshStatus();
    }

    public ObservableCollection<DscRow> Calls { get; } = [];

    /// <summary>Distress calls carrying a position, oldest first, for the map; Clear leaves them.</summary>
    public ObservableCollection<DscReception> DistressPositions { get; } = [];

    [ObservableProperty]
    private DscRow? _selected;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _alertSound;

    public bool IsListEmpty => Calls.Count == 0;

    partial void OnAlertSoundChanged(bool value)
    {
        _settings.Current.Dsc.AlertSound = value;
        _settings.Save();
    }

    [RelayCommand]
    private void Clear()
    {
        Calls.Clear();
        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void Add(DscReception r)
    {
        var row = new DscRow(r);
        Calls.Insert(0, row);
        if (Calls.Count > MaxRows)
        {
            Calls.RemoveAt(Calls.Count - 1);
        }

        if (r.Call.IsDistress && r.Call.Position is not null)
        {
            DistressPositions.Add(r);
            if (DistressPositions.Count > 50)
            {
                DistressPositions.RemoveAt(0);
            }
        }

        if (row.Alert && AlertSound)
        {
            SystemSounds.Exclamation.Play();
        }

        OnPropertyChanged(nameof(IsListEmpty));
    }

    private void RefreshStatus()
    {
        var running = _engine.GetChannelStatuses()
            .Where(c => c.ModeId is DscDecoderMode.ModeId or VhfDscDecoderMode.ModeId && c.State == ChannelState.Running)
            .OrderBy(c => c.FrequencyHz).ToList();
        Status = running.Count == 0
            ? "No DSC frequency (2187.5, 4207.5, 6312, 8414.5, 12577, 16804.5 kHz, or VHF channel 70 on 156.525 MHz) is inside a running stream. Switch DSC and VHF DSC in Settings."
            : "Listening on " + string.Join(", ", running.Select(c => $"{c.FrequencyHz / 1e3:0.0} kHz")) + $" · {Calls.Count} calls";
    }
}
