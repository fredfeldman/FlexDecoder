using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Sdrplay;

namespace FlexDecoder.ViewModels;

/// <summary>An RSP as the device picker shows it; a null serial means "the first one found".</summary>
public sealed record SdrplayDeviceOption(string? Serial, string Name);

/// <summary>An antenna input as the picker shows it.</summary>
public sealed record SdrplayAntennaOption(SdrplayAntenna Antenna, string Name);

/// <summary>The SDRplay part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    private static readonly SdrplayDeviceOption AnySdrplay = new(null, "First found");

    public ObservableCollection<SdrplayDeviceOption> SdrplayDevices { get; } = [AnySdrplay];

    /// <summary>RSP rates offered, kHz.</summary>
    public IReadOnlyList<int> SdrplayRatesKhz { get; } = [.. SdrplayModels.SampleRates.Select(r => r / 1000)];

    public IReadOnlyList<SdrplayAntennaOption> SdrplayAntennas { get; } =
    [
        new(SdrplayAntenna.Default, "Default"),
        new(SdrplayAntenna.A, "Antenna A"),
        new(SdrplayAntenna.B, "Antenna B (RSPduo: tuner 2)"),
        new(SdrplayAntenna.C, "Antenna C (RSPdx)"),
        new(SdrplayAntenna.HiZ, "Hi-Z (RSP2, RSPduo)"),
    ];

    /// <summary>IF gain reductions offered with AGC off, dB.</summary>
    public IReadOnlyList<int> SdrplayGainReductionsDb { get; } = [.. Enumerable.Range(20, 40)];

    /// <summary>LNA states offered: the highest valid one depends on the model and band.</summary>
    public IReadOnlyList<int> SdrplayLnaStates { get; } = [.. Enumerable.Range(0, 10)];

    [ObservableProperty]
    private SdrplayDeviceOption? _selectedSdrplay;

    [ObservableProperty]
    private int _sdrplayRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSdrplayCommand))]
    private string _sdrplayFrequencyKhz = "";

    [ObservableProperty]
    private SdrplayAntenna _sdrplayAntenna;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSdrplayManualGain))]
    private bool _sdrplayAgc;

    [ObservableProperty]
    private int _sdrplayGainReductionDb;

    [ObservableProperty]
    private int _sdrplayLnaState;

    [ObservableProperty]
    private string _sdrplayDeviceStatus = "";

    public bool IsSdrplayManualGain => !SdrplayAgc;

    private SdrplayGain SdrplayGain => new(SdrplayAgc, SdrplayGainReductionDb, SdrplayLnaState);

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitSdrplay(ReceiverSettings r)
    {
        _sdrplayRateKhz = SdrplayModels.SampleRates.Contains(r.SdrplaySampleRate) ? r.SdrplaySampleRate / 1000 : SdrplayModels.DefaultSampleRate / 1000;
        var centre = SdrplayModels.IsTunable(r.SdrplayCenterHz) ? r.SdrplayCenterHz : SdrplaySource.DefaultCenterFrequencyHz;
        _sdrplayFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _sdrplayAntenna = Enum.TryParse<SdrplayAntenna>(r.SdrplayAntenna, out var antenna) ? antenna : SdrplayAntenna.Default;
        _sdrplayAgc = r.SdrplayAgc;
        _sdrplayGainReductionDb = Math.Clamp(r.SdrplayGainReductionDb, 20, 59);
        _sdrplayLnaState = Math.Clamp(r.SdrplayLnaState, 0, 9);
        if (!string.IsNullOrWhiteSpace(r.SdrplaySerial))
        {
            SdrplayDevices.Add(new SdrplayDeviceOption(r.SdrplaySerial, r.SdrplaySerial));
        }

        _selectedSdrplay = SdrplayDevices[^1];
    }
#pragma warning restore MVVMTK0034

    private bool TryParseSdrplayFrequency(out double hz)
    {
        hz = 0;
        if (!double.TryParse(SdrplayFrequencyKhz, NumberStyles.Float, CultureInfo.CurrentCulture, out var khz)
            && !double.TryParse(SdrplayFrequencyKhz, NumberStyles.Float, CultureInfo.InvariantCulture, out khz))
        {
            return false;
        }

        hz = khz * 1e3;
        return SdrplayModels.IsTunable(hz);
    }

    private bool CanStartSdrplay() => !IsBusy && TryParseSdrplayFrequency(out _);

    [RelayCommand]
    private async Task RefreshSdrplayDevicesAsync()
    {
        try
        {
            var devices = await Task.Run(_receiver.ListSdrplay);
            var selected = SelectedSdrplay?.Serial;
            for (var i = SdrplayDevices.Count - 1; i >= 1; i--)
            {
                SdrplayDevices.RemoveAt(i);
            }

            foreach (var device in devices)
            {
                SdrplayDevices.Add(new SdrplayDeviceOption(device.Serial, device.DisplayName));
            }

            SelectedSdrplay = SdrplayDevices.FirstOrDefault(d => d.Serial == selected) ?? SdrplayDevices[0];
            SdrplayDeviceStatus = devices.Count switch
            {
                0 => "No free RSP: none is plugged in, or another program has it open.",
                1 => "1 RSP found.",
                var n => $"{n} RSPs found.",
            };
        }
        catch (InvalidOperationException ex)
        {
            SdrplayDeviceStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartSdrplay))]
    private async Task StartSdrplayAsync()
    {
        if (!TryParseSdrplayFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveSdrplaySettings(hz);
            var stream = await _receiver.StartSdrplayAsync(SelectedSdrplay?.Serial, SdrplayRateKhz * 1000, hz, SdrplayGain, SdrplayAntenna);
            if (stream.Source is SdrplaySource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The RSP did not start.";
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

    private void SaveSdrplaySettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.SdrplaySerial = SelectedSdrplay?.Serial;
        r.SdrplaySampleRate = SdrplayRateKhz * 1000;
        if (centerHz is { } hz)
        {
            r.SdrplayCenterHz = hz;
        }

        r.SdrplayAntenna = SdrplayAntenna.ToString();
        r.SdrplayAgc = SdrplayAgc;
        r.SdrplayGainReductionDb = SdrplayGainReductionDb;
        r.SdrplayLnaState = SdrplayLnaState;
        _settings.Save();
    }

    partial void OnSdrplayAgcChanged(bool value) => ApplySdrplayGain();

    partial void OnSdrplayGainReductionDbChanged(int value) => ApplySdrplayGain();

    partial void OnSdrplayLnaStateChanged(int value) => ApplySdrplayGain();

    /// <summary>Gain changes take effect at once on every running RSP stream.</summary>
    private async void ApplySdrplayGain()
    {
        SaveSdrplaySettings();
        var gain = SdrplayGain;
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<SdrplaySource>())
        {
            if (await source.SetGainAsync(gain) is { } error)
            {
                Error = error;
            }
        }
    }
}
