using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Airspy;

namespace FlexDecoder.ViewModels;

/// <summary>An Airspy HF+ as the device picker shows it; a null serial means "the first one found".</summary>
public sealed record AirspyDeviceOption(ulong? Serial, string Name);

/// <summary>The Airspy HF+ part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    private static readonly AirspyDeviceOption AnyAirspy = new(null, "First found");

    public ObservableCollection<AirspyDeviceOption> AirspyDevices { get; } = [AnyAirspy];

    /// <summary>Airspy rates offered, kHz.</summary>
    public IReadOnlyList<int> AirspyRatesKhz { get; } = [.. AirspyHfSource.CommonSampleRates.Select(r => r / 1000)];

    /// <summary>Attenuator steps offered with AGC off, dB.</summary>
    public IReadOnlyList<int> AirspyAttenuationsDb { get; } = [0, 6, 12, 18, 24, 30, 36, 42, 48];

    [ObservableProperty]
    private AirspyDeviceOption? _selectedAirspy;

    [ObservableProperty]
    private int _airspyRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartAirspyCommand))]
    private string _airspyFrequencyKhz = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAirspyManualGain))]
    private bool _airspyAgc;

    [ObservableProperty]
    private int _airspyAttenuationDb;

    [ObservableProperty]
    private bool _airspyLna;

    [ObservableProperty]
    private string _airspyDeviceStatus = "";

    public bool IsAirspyManualGain => !AirspyAgc;

    private AirspyHfGain AirspyGain => new(AirspyAgc, AgcHighThreshold: false, AirspyAttenuationDb, AirspyLna);

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitAirspy(ReceiverSettings r)
    {
        _airspyRateKhz = AirspyHfSource.CommonSampleRates.Contains(r.AirspySampleRate) ? r.AirspySampleRate / 1000 : AirspyHfSource.DefaultSampleRate / 1000;
        var centre = AirspyHfSource.IsTunable(r.AirspyCenterHz) ? r.AirspyCenterHz : AirspyHfSource.DefaultCenterFrequencyHz;
        _airspyFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _airspyAgc = r.AirspyAgc;
        _airspyAttenuationDb = AirspyAttenuationsDb.Contains(r.AirspyAttenuationDb) ? r.AirspyAttenuationDb : 0;
        _airspyLna = r.AirspyLna;
        if (ulong.TryParse(r.AirspySerial, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var serial))
        {
            AirspyDevices.Add(DeviceOption(serial));
        }

        _selectedAirspy = AirspyDevices[^1];
    }
#pragma warning restore MVVMTK0034

    private static AirspyDeviceOption DeviceOption(ulong serial) => new(serial, serial.ToString("X16", CultureInfo.InvariantCulture));

    private bool TryParseAirspyFrequency(out double hz)
    {
        hz = 0;
        if (!double.TryParse(AirspyFrequencyKhz, NumberStyles.Float, CultureInfo.CurrentCulture, out var khz)
            && !double.TryParse(AirspyFrequencyKhz, NumberStyles.Float, CultureInfo.InvariantCulture, out khz))
        {
            return false;
        }

        hz = khz * 1e3;
        return AirspyHfSource.IsTunable(hz);
    }

    private bool CanStartAirspy() => !IsBusy && TryParseAirspyFrequency(out _);

    [RelayCommand]
    private async Task RefreshAirspyDevicesAsync()
    {
        try
        {
            var serials = await Task.Run(_receiver.ListAirspyHf);
            var selected = SelectedAirspy?.Serial;
            for (var i = AirspyDevices.Count - 1; i >= 1; i--)
            {
                if (!serials.Contains(AirspyDevices[i].Serial!.Value))
                {
                    AirspyDevices.RemoveAt(i);
                }
            }

            foreach (var serial in serials.Where(s => AirspyDevices.All(d => d.Serial != s)))
            {
                AirspyDevices.Add(DeviceOption(serial));
            }

            SelectedAirspy = AirspyDevices.FirstOrDefault(d => d.Serial == selected) ?? AirspyDevices[0];
            AirspyDeviceStatus = serials.Count switch
            {
                0 => "No Airspy HF+ is plugged in.",
                1 => "1 receiver found.",
                var n => $"{n} receivers found.",
            };
        }
        catch (InvalidOperationException ex)
        {
            AirspyDeviceStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartAirspy))]
    private async Task StartAirspyAsync()
    {
        if (!TryParseAirspyFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveAirspySettings(hz);
            var stream = await _receiver.StartAirspyHfAsync(SelectedAirspy?.Serial, AirspyRateKhz * 1000, hz, AirspyGain);
            if (stream.Source is AirspyHfSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The Airspy HF+ did not start.";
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

    private void SaveAirspySettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.AirspySerial = SelectedAirspy?.Serial?.ToString("X16", CultureInfo.InvariantCulture);
        r.AirspySampleRate = AirspyRateKhz * 1000;
        if (centerHz is { } hz)
        {
            r.AirspyCenterHz = hz;
        }

        r.AirspyAgc = AirspyAgc;
        r.AirspyAttenuationDb = AirspyAttenuationDb;
        r.AirspyLna = AirspyLna;
        _settings.Save();
    }

    partial void OnAirspyAgcChanged(bool value) => ApplyAirspyGain();

    partial void OnAirspyAttenuationDbChanged(int value) => ApplyAirspyGain();

    partial void OnAirspyLnaChanged(bool value) => ApplyAirspyGain();

    /// <summary>Gain changes take effect at once on every running Airspy stream.</summary>
    private async void ApplyAirspyGain()
    {
        SaveAirspySettings();
        var gain = AirspyGain;
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<AirspyHfSource>())
        {
            if (await source.SetGainAsync(gain) is { } error)
            {
                Error = error;
            }
        }
    }
}
