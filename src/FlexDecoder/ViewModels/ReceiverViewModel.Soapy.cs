using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Soapy;

namespace FlexDecoder.ViewModels;

/// <summary>A SoapySDR device as the picker shows it.</summary>
public sealed record SoapyDeviceOption(string Args, string Name);

/// <summary>The SoapySDR part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    public ObservableCollection<SoapyDeviceOption> SoapyDevices { get; } = [];

    /// <summary>SoapySDR rates offered, kHz.</summary>
    public IReadOnlyList<double> SoapyRatesKhz { get; } = [.. SoapySdrSource.CommonSampleRates.Select(r => r / 1000.0)];

    /// <summary>Gains offered with automatic gain off, dB (clamped to the device's range).</summary>
    public IReadOnlyList<int> SoapyGainsDb { get; } = [.. Enumerable.Range(0, 15).Select(k => k * 5)];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoapyCommand))]
    private SoapyDeviceOption? _selectedSoapy;

    [ObservableProperty]
    private double _soapyRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSoapyCommand))]
    private string _soapyFrequencyKhz = "";

    [ObservableProperty]
    private string _soapyAntenna = "";

    [ObservableProperty]
    private string _soapySettings = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSoapyManualGain))]
    private bool _soapyAutomaticGain;

    [ObservableProperty]
    private int _soapyGainDb;

    [ObservableProperty]
    private string _soapyDeviceStatus = "";

    public bool IsSoapyManualGain => !SoapyAutomaticGain;

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitSoapy(ReceiverSettings r)
    {
        _soapyRateKhz = SoapySdrSource.CommonSampleRates.Contains(r.SoapySampleRate) ? r.SoapySampleRate / 1000.0 : SoapySdrSource.DefaultSampleRate / 1000.0;
        var centre = r.SoapyCenterHz is >= 1e3 and <= 6e9 ? r.SoapyCenterHz : SoapySdrSource.DefaultCenterFrequencyHz;
        _soapyFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _soapyAntenna = r.SoapyAntenna ?? "";
        _soapySettings = r.SoapySettings ?? "";
        _soapyAutomaticGain = r.SoapyAutomaticGain;
        _soapyGainDb = SoapyGainsDb.Contains(r.SoapyGainDb) ? r.SoapyGainDb : 30;
        if (!string.IsNullOrWhiteSpace(r.SoapyArgs))
        {
            SoapyDevices.Add(new SoapyDeviceOption(r.SoapyArgs, r.SoapyLabel ?? r.SoapyArgs));
            _selectedSoapy = SoapyDevices[0];
        }
    }
#pragma warning restore MVVMTK0034

    private bool TryParseSoapyFrequency(out double hz)
    {
        hz = 0;
        if (!double.TryParse(SoapyFrequencyKhz, NumberStyles.Float, CultureInfo.CurrentCulture, out var khz)
            && !double.TryParse(SoapyFrequencyKhz, NumberStyles.Float, CultureInfo.InvariantCulture, out khz))
        {
            return false;
        }

        hz = khz * 1e3;
        return hz is >= 1e3 and <= 6e9;
    }

    private bool CanStartSoapy() => !IsBusy && SelectedSoapy is not null && TryParseSoapyFrequency(out _);

    [RelayCommand]
    private async Task RefreshSoapyDevicesAsync()
    {
        try
        {
            var devices = await Task.Run(_receiver.ListSoapy);
            var selected = SelectedSoapy?.Args;
            SoapyDevices.Clear();
            foreach (var device in devices)
            {
                SoapyDevices.Add(new SoapyDeviceOption(device.ArgsString, $"{device.Label} ({device.Driver})"));
            }

            SelectedSoapy = SoapyDevices.FirstOrDefault(d => d.Args == selected) ?? SoapyDevices.FirstOrDefault();
            SoapyDeviceStatus = devices.Count switch
            {
                0 => "SoapySDR found no device: is it plugged in, and is the module for it installed?",
                1 => "1 device found.",
                var n => $"{n} devices found.",
            };
        }
        catch (InvalidOperationException ex)
        {
            SoapyDeviceStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartSoapy))]
    private async Task StartSoapyAsync()
    {
        if (SelectedSoapy is not { } device || !TryParseSoapyFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveSoapySettings(hz);
            var options = new SoapyOptions(device.Args, device.Name, (int)Math.Round(SoapyRateKhz * 1000), hz,
                string.IsNullOrWhiteSpace(SoapyAntenna) ? null : SoapyAntenna.Trim(),
                string.IsNullOrWhiteSpace(SoapySettings) ? null : SoapySettings.Trim(),
                SoapyAutomaticGain, SoapyGainDb);
            var stream = await _receiver.StartSoapyAsync(options);
            if (stream.Source is SoapySdrSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The SoapySDR device did not start.";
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

    private void SaveSoapySettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.SoapyArgs = SelectedSoapy?.Args;
        r.SoapyLabel = SelectedSoapy?.Name;
        r.SoapySampleRate = (int)Math.Round(SoapyRateKhz * 1000);
        if (centerHz is { } hz)
        {
            r.SoapyCenterHz = hz;
        }

        r.SoapyAntenna = string.IsNullOrWhiteSpace(SoapyAntenna) ? null : SoapyAntenna.Trim();
        r.SoapySettings = string.IsNullOrWhiteSpace(SoapySettings) ? null : SoapySettings.Trim();
        r.SoapyAutomaticGain = SoapyAutomaticGain;
        r.SoapyGainDb = SoapyGainDb;
        _settings.Save();
    }

    partial void OnSoapyAutomaticGainChanged(bool value) => ApplySoapyGain();

    partial void OnSoapyGainDbChanged(int value) => ApplySoapyGain();

    /// <summary>Gain changes take effect at once on every running SoapySDR stream.</summary>
    private async void ApplySoapyGain()
    {
        SaveSoapySettings();
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<SoapySdrSource>())
        {
            if (await source.SetGainAsync(SoapyAutomaticGain, SoapyGainDb) is { } error)
            {
                Error = error;
            }
        }
    }
}
