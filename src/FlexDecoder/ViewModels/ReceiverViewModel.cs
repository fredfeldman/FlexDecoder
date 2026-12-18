using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Services;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Flex;

namespace FlexDecoder.ViewModels;

public enum FlexStreamKind
{
    DaxIq,
    DaxAudio,
}

/// <summary>A stream type as the picker shows it.</summary>
public sealed record FlexStreamKindOption(FlexStreamKind Kind, string Name);

public sealed partial class ReceiverViewModel : ObservableObject
{
    private readonly ReceiverService _receiver;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public ReceiverViewModel(ReceiverService receiver, ISettingsService settings)
    {
        _receiver = receiver;
        _settings = settings;
        var r = settings.Current.Receiver;
        _host = r.FlexHost ?? "";
        _daxIqChannel = Math.Clamp(r.FlexDaxIqChannel, 1, 4);
        _daxAudioChannel = Math.Clamp(r.FlexDaxAudioChannel, 1, 8);
        _daxIqRateKhz = FlexDaxIqSource.SupportedDaxIqRates.Contains(r.FlexDaxIqRate) ? r.FlexDaxIqRate / 1000 : FlexDaxIqSource.DefaultDaxIqRate / 1000;
        _recordingFolder = r.RecordingFolder ?? receiver.DefaultRecordingFolder;
        InitAirspy(r);
        InitSdrplay(r);
        InitKiwi(r);
        InitSpyServer(r);
        InitSoapy(r);
        InitRtlSdr(r);
        InitHackrf(r);
        InitBladerf(r);
        InitOpenHpsdr(r);
        InitSoundCard(r);

        _receiver.Changed += (_, _) => _dispatcher.InvokeAsync(Refresh);
        _receiver.Discovery.RadioSeen += (_, _) => _dispatcher.InvokeAsync(RefreshRadios);
        new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Refresh(), _dispatcher).Start();
        Refresh();
    }

    public ObservableCollection<FlexRadioInfo> Radios { get; } = [];

    public ObservableCollection<StreamItemViewModel> Streams { get; } = [];

    public IReadOnlyList<FlexStreamKindOption> StreamKinds { get; } = [new(FlexStreamKind.DaxIq, "DAX IQ"), new(FlexStreamKind.DaxAudio, "DAX audio")];

    public IReadOnlyList<int> DaxIqChannels { get; } = [1, 2, 3, 4];

    public IReadOnlyList<int> DaxAudioChannels { get; } = [1, 2, 3, 4, 5, 6, 7, 8];

    /// <summary>DAX IQ rates offered, kHz.</summary>
    public IReadOnlyList<int> DaxIqRatesKhz { get; } = [.. FlexDaxIqSource.SupportedDaxIqRates.Select(r => r / 1000)];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private string _host;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDaxIq))]
    private FlexStreamKind _streamKind = FlexStreamKind.DaxIq;

    [ObservableProperty]
    private int _daxIqChannel;

    [ObservableProperty]
    private int _daxAudioChannel;

    [ObservableProperty]
    private int _daxIqRateKhz;

    [ObservableProperty]
    private FlexRadioInfo? _selectedRadio;

    [ObservableProperty]
    private string _recordingFolder;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(PlayRecordingCommand), nameof(StartAirspyCommand), nameof(StartSdrplayCommand), nameof(StartKiwiCommand), nameof(StartSpyServerCommand), nameof(StartSoapyCommand), nameof(StartRtlSdrCommand), nameof(StartHackrfCommand), nameof(StartBladerfCommand), nameof(StartOpenHpsdrCommand), nameof(StartSoundCardCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _error = "";

    /// <summary>Drives the error bar at the top of the page; closing the bar clears the error.</summary>
    public bool HasError
    {
        get => Error.Length > 0;
        set
        {
            if (!value)
            {
                Error = "";
            }
        }
    }

    /// <summary>A stream that came up faulted (no radio at the address, DAX refused…): say why where the user is looking.</summary>
    private void ReportIfFaulted(ReceiverStream stream)
    {
        if (stream.Source.State == SignalSourceState.Faulted)
        {
            Error = $"{stream.Name} did not start: {stream.Source.StatusMessage ?? "no reason was given."}";
        }
    }

    public bool IsDaxIq => StreamKind == FlexStreamKind.DaxIq;

    public bool HasNoRadios => Radios.Count == 0;

    public bool HasNoStreams => Streams.Count == 0;

    partial void OnSelectedRadioChanged(FlexRadioInfo? value)
    {
        if (value is not null)
        {
            Host = value.Address.ToString();
        }
    }

    private bool CanStart() => !IsBusy && !string.IsNullOrWhiteSpace(Host);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        IsBusy = true;
        Error = "";
        try
        {
            var host = Host.Trim();
            var r = _settings.Current.Receiver;
            r.FlexHost = host;
            r.FlexDaxIqChannel = DaxIqChannel;
            r.FlexDaxAudioChannel = DaxAudioChannel;
            r.FlexDaxIqRate = DaxIqRateKhz * 1000;
            _settings.Save();
            var stream = IsDaxIq
                ? await _receiver.StartFlexDaxIqAsync(host, DaxIqChannel, DaxIqRateKhz * 1000)
                : await _receiver.StartFlexDaxAudioAsync(host, DaxAudioChannel);
            ReportIfFaulted(stream);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private bool CanPlayRecording() => !IsBusy;

    /// <summary>Plays an I/Q recording in real time through the decoders, as another stream.</summary>
    [RelayCommand(CanExecute = nameof(CanPlayRecording))]
    private async Task PlayRecordingAsync()
    {
        var folder = string.IsNullOrWhiteSpace(RecordingFolder) ? _receiver.DefaultRecordingFolder : RecordingFolder;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Play I/Q recording",
            Filter = "I/Q recordings (*.sigmf-meta;*.sigmf-data;*.cf32)|*.sigmf-meta;*.sigmf-data;*.cf32|SigMF (*.sigmf-meta)|*.sigmf-meta|Older FlexDecoder recordings (*.cf32)|*.cf32",
            InitialDirectory = Directory.Exists(folder) ? folder : null,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            ReportIfFaulted(await _receiver.StartPlaybackAsync(dialog.FileName));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    [RelayCommand]
    private async Task StopStreamAsync(StreamItemViewModel? item)
    {
        if (item is not null)
        {
            await _receiver.StopStreamAsync(item.Stream);
            Refresh();
        }
    }

    [RelayCommand]
    private void StartRecording(StreamItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var folder = string.IsNullOrWhiteSpace(RecordingFolder) ? null : RecordingFolder.Trim();
        _settings.Current.Receiver.RecordingFolder =
            folder is null || string.Equals(folder, _receiver.DefaultRecordingFolder, StringComparison.OrdinalIgnoreCase) ? null : folder;
        _settings.Save();
        try
        {
            _receiver.StartRecording(item.Stream, folder);
            Error = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Error = $"Cannot record: {ex.Message}";
        }

        Refresh();
    }

    [RelayCommand]
    private void StopRecording(StreamItemViewModel? item)
    {
        if (item is not null)
        {
            _receiver.StopRecording(item.Stream);
            Refresh();
        }
    }

    [RelayCommand]
    private void OpenRecordingFolder()
    {
        var folder = string.IsNullOrWhiteSpace(RecordingFolder) ? _receiver.DefaultRecordingFolder : RecordingFolder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private void RefreshRadios()
    {
        var current = _receiver.Discovery.Radios;
        for (var i = Radios.Count - 1; i >= 0; i--)
        {
            if (!current.Any(r => SameRadio(r, Radios[i])))
            {
                Radios.RemoveAt(i);
            }
        }

        foreach (var radio in current)
        {
            var index = Radios.ToList().FindIndex(r => SameRadio(r, radio));
            if (index < 0)
            {
                Radios.Add(radio);
                if (string.IsNullOrWhiteSpace(Host))
                {
                    SelectedRadio = radio;
                }
            }
            else if (Radios[index] with { Fields = radio.Fields } != radio)
            {
                var wasSelected = SelectedRadio == Radios[index];
                Radios[index] = radio;
                if (wasSelected)
                {
                    SelectedRadio = radio;
                }
            }
        }

        OnPropertyChanged(nameof(HasNoRadios));
    }

    private static bool SameRadio(FlexRadioInfo a, FlexRadioInfo b) =>
        string.IsNullOrEmpty(a.Serial) ? a.Address.Equals(b.Address) : a.Serial == b.Serial;

    private void Refresh()
    {
        RefreshRadios();

        var streams = _receiver.Streams;
        for (var i = Streams.Count - 1; i >= 0; i--)
        {
            if (!streams.Contains(Streams[i].Stream))
            {
                Streams.RemoveAt(i);
            }
        }

        foreach (var stream in streams.Where(s => Streams.All(v => v.Stream != s)))
        {
            Streams.Add(new StreamItemViewModel(stream));
        }

        foreach (var item in Streams)
        {
            item.Refresh();
        }

        OnPropertyChanged(nameof(HasNoStreams));
    }
}
