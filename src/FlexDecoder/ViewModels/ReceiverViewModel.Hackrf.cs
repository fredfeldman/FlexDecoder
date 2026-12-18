using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Hackrf;

namespace FlexDecoder.ViewModels;

/// <summary>A USB receiver known by a serial-number string, as a device picker shows it; a null serial means "the first one found".</summary>
public sealed record SerialDeviceOption(string? Serial, string Name);

/// <summary>The HackRF part of the Receiver page: HackRF One and HackRF Pro.</summary>
public sealed partial class ReceiverViewModel
{
    private static readonly SerialDeviceOption AnyHackrf = new(null, "First found");

    /// <summary>Board names by serial, as last listed ("HackRF One", "HackRF Pro", or "HackRF" when the list could not say).</summary>
    private readonly Dictionary<string, string> _hackrfBoards = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<SerialDeviceOption> HackrfDevices { get; } = [AnyHackrf];

    /// <summary>HackRF rates offered, kHz.</summary>
    public IReadOnlyList<int> HackrfRatesKhz { get; } = [.. HackrfSource.CommonSampleRates.Select(r => r / 1000)];

    /// <summary>The LNA steps of the HackRF chosen: three on a HackRF Pro, six on a HackRF One (and when not known).</summary>
    public IReadOnlyList<int> HackrfLnaGainsDb => HackrfGain.LnaStepsFor(SelectedHackrfModel ?? HackrfModel.One);

    /// <summary>
    /// The model of the HackRF chosen, from the last device list: for "First found", the first listed. Null when not
    /// known; then any frequency either model tunes is accepted, and the receiver's board decides on start.
    /// </summary>
    public HackrfModel? SelectedHackrfModel
    {
        get
        {
            var serial = SelectedHackrf?.Serial ?? (HackrfDevices.Count > 1 ? HackrfDevices[1].Serial : null);
            return serial is not null && _hackrfBoards.TryGetValue(serial, out var board) ? HackrfModels.FromBoard(board) : null;
        }
    }

    /// <summary>Tooltip of the frequency box: the range of the HackRF chosen.</summary>
    public string HackrfFrequencyToolTip => SelectedHackrfModel is { } model
        ? $"Centre frequency, kHz ({HackrfModels.Name(model)}: {HackrfModels.RangeText(model)})"
        : $"Centre frequency, kHz ({HackrfModels.OneName}: {HackrfModels.RangeText(HackrfModel.One)}; {HackrfModels.ProName}: {HackrfModels.RangeText(HackrfModel.Pro)})";

    public IReadOnlyList<int> HackrfVgaGainsDb => HackrfGain.VgaSteps;

    [ObservableProperty]
    private SerialDeviceOption? _selectedHackrf;

    [ObservableProperty]
    private int _hackrfRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartHackrfCommand))]
    private string _hackrfFrequencyKhz = "";

    [ObservableProperty]
    private int _hackrfLnaDb;

    [ObservableProperty]
    private int _hackrfVgaDb;

    [ObservableProperty]
    private bool _hackrfAmp;

    [ObservableProperty]
    private string _hackrfDeviceStatus = "";

    private HackrfGain HackrfGainSetting => new(HackrfLnaDb, HackrfVgaDb, HackrfAmp);

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitHackrf(ReceiverSettings r)
    {
        _hackrfRateKhz = HackrfSource.CommonSampleRates.Contains(r.HackrfSampleRate) ? r.HackrfSampleRate / 1000 : HackrfSource.DefaultSampleRate / 1000;
        var savedModel = string.IsNullOrWhiteSpace(r.HackrfSerial) ? null : HackrfModels.FromBoard(r.HackrfBoard);
        var centre = HackrfSource.IsTunable(r.HackrfCenterHz, savedModel ?? HackrfModel.Pro) ? r.HackrfCenterHz : HackrfSource.DefaultCenterFrequencyHz;
        _hackrfFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        var gain = new HackrfGain(r.HackrfLnaDb, r.HackrfVgaDb, r.HackrfAmp).NormalisedFor(savedModel ?? HackrfModel.One);
        _hackrfLnaDb = gain.LnaDb;
        _hackrfVgaDb = gain.VgaDb;
        _hackrfAmp = gain.Amp;
        if (!string.IsNullOrWhiteSpace(r.HackrfSerial))
        {
            var saved = new HackrfDeviceInfo(r.HackrfSerial, savedModel is { } m ? HackrfModels.Name(m) : "HackRF");
            _hackrfBoards[saved.Serial] = saved.Board;
            HackrfDevices.Add(HackrfOption(saved));
        }

        _selectedHackrf = HackrfDevices[^1];
    }
#pragma warning restore MVVMTK0034

    private static SerialDeviceOption HackrfOption(HackrfDeviceInfo d) => new(d.Serial, $"{d.Board} …{d.ShortSerial}");

    /// <summary>The kHz box as hertz, within the range of the HackRF chosen (either model's, when not known).</summary>
    private bool TryParseHackrfFrequency(out double hz) => TryParseKhz(HackrfFrequencyKhz, out hz) && HackrfSource.IsTunable(hz, SelectedHackrfModel ?? HackrfModel.Pro);

    /// <summary>Reads a kHz box in the user's culture or the invariant one; returns hertz.</summary>
    private static bool TryParseKhz(string text, out double hz)
    {
        hz = 0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var khz)
            && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out khz))
        {
            return false;
        }

        hz = khz * 1e3;
        return true;
    }

    private bool CanStartHackrf() => !IsBusy && TryParseHackrfFrequency(out _);

    [RelayCommand]
    private async Task RefreshHackrfDevicesAsync()
    {
        try
        {
            var found = await Task.Run(_receiver.ListHackrf);
            foreach (var device in found)
            {
                _hackrfBoards[device.Serial] = device.Board;
            }

            HackrfDeviceStatus = RefreshSerialDevices(HackrfDevices, found.Select(HackrfOption).ToList(), SelectedHackrf, s => SelectedHackrf = s, "HackRF");
            OnHackrfModelChanged();
        }
        catch (InvalidOperationException ex)
        {
            HackrfDeviceStatus = ex.Message;
        }
    }

    /// <summary>Replaces all but "First found" with <paramref name="found"/>, keeps the selection where it can, and says what was found.</summary>
    private static string RefreshSerialDevices(ObservableCollection<SerialDeviceOption> devices, IReadOnlyList<SerialDeviceOption> found,
        SerialDeviceOption? selected, Action<SerialDeviceOption> select, string kind)
    {
        var serial = selected?.Serial;
        while (devices.Count > 1)
        {
            devices.RemoveAt(devices.Count - 1);
        }

        foreach (var option in found)
        {
            devices.Add(option);
        }

        select(devices.FirstOrDefault(d => d.Serial == serial) ?? devices[0]);
        return found.Count switch
        {
            0 => $"No {kind} is plugged in.",
            1 => $"1 {kind} found.",
            var n => $"{n} {kind}s found.",
        };
    }

    [RelayCommand(CanExecute = nameof(CanStartHackrf))]
    private async Task StartHackrfAsync()
    {
        if (!TryParseHackrfFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveHackrfSettings(hz);
            // For "First found" the service lists again and takes that receiver's model.
            var model = SelectedHackrf?.Serial is null ? null : SelectedHackrfModel;
            var stream = await _receiver.StartHackrfAsync(SelectedHackrf?.Serial, HackrfRateKhz * 1000, hz, HackrfGainSetting, model);
            if (stream.Source is HackrfSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The HackRF did not start.";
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

    private void SaveHackrfSettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.HackrfSerial = SelectedHackrf?.Serial;
        r.HackrfBoard = SelectedHackrf?.Serial is { } serial && _hackrfBoards.TryGetValue(serial, out var board) && HackrfModels.FromBoard(board) is not null ? board : null;
        r.HackrfSampleRate = HackrfRateKhz * 1000;
        if (centerHz is { } hz)
        {
            r.HackrfCenterHz = hz;
        }

        r.HackrfLnaDb = HackrfLnaDb;
        r.HackrfVgaDb = HackrfVgaDb;
        r.HackrfAmp = HackrfAmp;
        _settings.Save();
    }

    partial void OnSelectedHackrfChanged(SerialDeviceOption? value) => OnHackrfModelChanged();

    /// <summary>Puts the LNA gain on the steps of the HackRF now chosen, and rechecks the frequency against its range.</summary>
    private void OnHackrfModelChanged()
    {
        OnPropertyChanged(nameof(SelectedHackrfModel));
        OnPropertyChanged(nameof(HackrfLnaGainsDb));
        OnPropertyChanged(nameof(HackrfFrequencyToolTip));
        StartHackrfCommand.NotifyCanExecuteChanged();
        if (SelectedHackrfModel is { } model)
        {
            var lna = HackrfGainSetting.NormalisedFor(model).LnaDb;
            if (lna != HackrfLnaDb)
            {
                HackrfLnaDb = lna;
            }
        }
    }

    partial void OnHackrfLnaDbChanged(int value) => ApplyHackrfGain();

    partial void OnHackrfVgaDbChanged(int value) => ApplyHackrfGain();

    partial void OnHackrfAmpChanged(bool value) => ApplyHackrfGain();

    /// <summary>Gain changes take effect at once on every running HackRF stream.</summary>
    private async void ApplyHackrfGain()
    {
        SaveHackrfSettings();
        var gain = HackrfGainSetting;
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<HackrfSource>())
        {
            if (await source.SetGainAsync(gain) is { } error)
            {
                Error = error;
            }
        }
    }
}
