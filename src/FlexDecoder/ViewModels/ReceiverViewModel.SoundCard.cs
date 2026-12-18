using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Cat;
using FlexDecoder.Signal.SoundCard;

namespace FlexDecoder.ViewModels;

/// <summary>A recording device as the picker shows it; a null id is Windows' default.</summary>
public sealed record SoundCardOption(string? Id, string Name);

/// <summary>A CAT choice as the picker shows it.</summary>
public sealed record CatKindOption(CatKind Kind, string Name);

/// <summary>A channel choice as the picker shows it.</summary>
public sealed record SoundCardModeOption(SoundCardMode Mode, string Name);

/// <summary>The sound-card part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    private static readonly SoundCardOption DefaultSoundCard = new(null, "Default recording device");

    public ObservableCollection<SoundCardOption> SoundCards { get; } = [];

    public IReadOnlyList<SoundCardModeOption> SoundCardModes { get; } =
    [
        new(SoundCardMode.Left, "Audio, left"),
        new(SoundCardMode.Right, "Audio, right"),
        new(SoundCardMode.Mix, "Audio, both"),
        new(SoundCardMode.IQ, "I/Q (left I)"),
        new(SoundCardMode.IQSwapped, "I/Q (left Q)"),
    ];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoundCardCommand))]
    private SoundCardOption? _selectedSoundCard;

    [ObservableProperty]
    private SoundCardModeOption? _selectedSoundCardMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoundCardCommand), nameof(SetSoundCardFrequencyCommand))]
    private string _soundCardFrequencyKhz = "";

    [ObservableProperty]
    private string _soundCardDeviceStatus = "";

    public IReadOnlyList<CatKindOption> CatKinds { get; } =
    [
        new(CatKind.None, "No CAT"),
        new(CatKind.Rigctld, "Hamlib rigctld"),
        new(CatKind.Kenwood, "Kenwood serial"),
        new(CatKind.Icom, "Icom CI-V"),
    ];

    public IReadOnlyList<int> CatBaudRates => CatOptions.BaudRates;

    public ObservableCollection<string> CatPorts { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoundCardCommand))]
    [NotifyPropertyChangedFor(nameof(IsRigctldCat), nameof(IsSerialCat), nameof(IsIcomCat))]
    private CatKindOption? _selectedCatKind;

    /// <summary>Hamlib rigctld address ("localhost:4532").</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoundCardCommand))]
    private string _soundCardCat = "";

    /// <summary>Serial port for Kenwood or Icom CAT.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoundCardCommand))]
    private string _soundCardCatPort = "";

    [ObservableProperty]
    private int _soundCardCatBaud;

    /// <summary>Icom CI-V address in hex ("A2", the IC-9700's).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoundCardCommand))]
    private string _soundCardCivAddress = "";

    public bool IsRigctldCat => SelectedCatKind?.Kind == CatKind.Rigctld;

    /// <summary>Kenwood or Icom: a serial port and its speed.</summary>
    public bool IsSerialCat => SelectedCatKind?.Kind is CatKind.Kenwood or CatKind.Icom;

    public bool IsIcomCat => SelectedCatKind?.Kind == CatKind.Icom;

    /// <summary>The CAT link the page describes, or null for none.</summary>
    private CatOptions? SoundCardCatOptions => SelectedCatKind?.Kind switch
    {
        CatKind.Rigctld => new CatOptions(CatKind.Rigctld, SoundCardCat.Trim()),
        CatKind.Kenwood => new CatOptions(CatKind.Kenwood, SoundCardCatPort.Trim(), SoundCardCatBaud),
        CatKind.Icom => CatOptions.TryParseCivAddress(SoundCardCivAddress, out var civ)
            ? new CatOptions(CatKind.Icom, SoundCardCatPort.Trim(), SoundCardCatBaud, civ)
            : new CatOptions(CatKind.Icom, SoundCardCatPort.Trim(), SoundCardCatBaud, 0),
        _ => null,
    };

    partial void OnSelectedCatKindChanged(CatKindOption? value)
    {
        if (value?.Kind is CatKind.Kenwood or CatKind.Icom)
        {
            RefreshCatPorts();
        }

        if (value?.Kind == CatKind.Icom && string.IsNullOrWhiteSpace(SoundCardCivAddress))
        {
            SoundCardCivAddress = IcomCivClient.Ic9700Address.ToString("X2", CultureInfo.InvariantCulture);
        }
    }

    [RelayCommand]
    private void RefreshCatPorts()
    {
        var current = SoundCardCatPort;
        CatPorts.Clear();
        foreach (var port in SerialCatPort.PortNames())
        {
            CatPorts.Add(port);
        }

        if (string.IsNullOrWhiteSpace(current) && CatPorts.Count > 0)
        {
            SoundCardCatPort = CatPorts[^1];
        }
    }

#pragma warning disable MVVMTK0034
    private void InitSoundCard(ReceiverSettings r)
    {
        SoundCards.Add(DefaultSoundCard);
        if (!string.IsNullOrEmpty(r.SoundCardId))
        {
            SoundCards.Add(new SoundCardOption(r.SoundCardId, r.SoundCardName ?? r.SoundCardId));
        }

        _selectedSoundCard = SoundCards[^1];
        var mode = Enum.TryParse<SoundCardMode>(r.SoundCardMode, out var m) ? m : SoundCardMode.Left;
        _selectedSoundCardMode = SoundCardModes.First(o => o.Mode == mode);
        var hz = r.SoundCardFrequencyHz is >= 0 and <= 6e9 ? r.SoundCardFrequencyHz : 10_000_000;
        _soundCardFrequencyKhz = (hz / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _soundCardCat = r.SoundCardCat ?? "";
        _soundCardCatPort = r.SoundCardCatPort ?? "";
        _soundCardCatBaud = CatOptions.BaudRates.Contains(r.SoundCardCatBaud) ? r.SoundCardCatBaud : CatOptions.DefaultBaudRate;
        _soundCardCivAddress = CatOptions.TryParseCivAddress(r.SoundCardCivAddress, out var civ)
            ? civ.ToString("X2", CultureInfo.InvariantCulture)
            : IcomCivClient.Ic9700Address.ToString("X2", CultureInfo.InvariantCulture);
        var kind = Enum.TryParse<CatKind>(r.SoundCardCatKind, out var k) ? k
            : string.IsNullOrWhiteSpace(r.SoundCardCat) ? CatKind.None : CatKind.Rigctld;
        _selectedCatKind = CatKinds.First(o => o.Kind == kind);
        if (kind is CatKind.Kenwood or CatKind.Icom)
        {
            foreach (var port in SerialCatPort.PortNames())
            {
                CatPorts.Add(port);
            }
        }
    }
#pragma warning restore MVVMTK0034

    private bool TryParseSoundCardFrequency(out double hz)
    {
        hz = 0;
        if (!double.TryParse(SoundCardFrequencyKhz, NumberStyles.Float, CultureInfo.CurrentCulture, out var khz)
            && !double.TryParse(SoundCardFrequencyKhz, NumberStyles.Float, CultureInfo.InvariantCulture, out khz))
        {
            return false;
        }

        hz = khz * 1e3;
        return hz is >= 0 and <= 6e9;
    }

    private bool CanStartSoundCard() => !IsBusy && SelectedSoundCard is not null && TryParseSoundCardFrequency(out _)
        && SoundCardCatOptions?.Problem is null;

    private bool CanSetSoundCardFrequency() => TryParseSoundCardFrequency(out _);

    [RelayCommand]
    private async Task RefreshSoundCardsAsync()
    {
        try
        {
            var devices = await Task.Run(_receiver.ListSoundCards);
            var selected = SelectedSoundCard?.Id;
            SoundCards.Clear();
            SoundCards.Add(DefaultSoundCard);
            foreach (var device in devices)
            {
                SoundCards.Add(new SoundCardOption(device.Id, device.Name));
            }

            SelectedSoundCard = SoundCards.FirstOrDefault(d => d.Id == selected) ?? DefaultSoundCard;
            SoundCardDeviceStatus = devices.Count switch
            {
                0 => "Windows has no active recording device.",
                1 => "1 recording device found.",
                var n => $"{n} recording devices found.",
            };
        }
        catch (InvalidOperationException ex)
        {
            SoundCardDeviceStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartSoundCard))]
    private async Task StartSoundCardAsync()
    {
        if (SelectedSoundCard is not { } device || !TryParseSoundCardFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            var mode = SelectedSoundCardMode?.Mode ?? SoundCardMode.Left;
            SaveSoundCardSettings(hz);
            var stream = await _receiver.StartSoundCardAsync(new SoundCardOptions(device.Id, device.Name, mode, hz, SoundCardCatOptions));
            if (stream.Source is SoundCardSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The sound card did not start.";
            }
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

    /// <summary>
    /// Running sound-card streams take the frequency: with CAT the radio is tuned to it, without
    /// it labels a radio retuned by hand.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSetSoundCardFrequency))]
    private async Task SetSoundCardFrequencyAsync()
    {
        if (!TryParseSoundCardFrequency(out var hz))
        {
            return;
        }

        SaveSoundCardSettings(hz);
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<SoundCardSource>())
        {
            var result = source.CanRetune ? await source.RetuneAsync(hz) : await source.SetFrequencyAsync(hz);
            if (result is { } error)
            {
                Error = error;
            }
        }

        Refresh();
    }

    private void SaveSoundCardSettings(double hz)
    {
        var r = _settings.Current.Receiver;
        r.SoundCardId = SelectedSoundCard?.Id;
        r.SoundCardName = SelectedSoundCard?.Id is null ? null : SelectedSoundCard.Name;
        r.SoundCardMode = (SelectedSoundCardMode?.Mode ?? SoundCardMode.Left).ToString();
        r.SoundCardFrequencyHz = hz;
        r.SoundCardCat = string.IsNullOrWhiteSpace(SoundCardCat) ? null : SoundCardCat.Trim();
        r.SoundCardCatKind = (SelectedCatKind?.Kind ?? CatKind.None).ToString();
        r.SoundCardCatPort = string.IsNullOrWhiteSpace(SoundCardCatPort) ? null : SoundCardCatPort.Trim();
        r.SoundCardCatBaud = SoundCardCatBaud;
        r.SoundCardCivAddress = CatOptions.TryParseCivAddress(SoundCardCivAddress, out var civ)
            ? civ.ToString("X2", CultureInfo.InvariantCulture)
            : null;
        _settings.Save();
    }
}
