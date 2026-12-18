using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Bladerf;

namespace FlexDecoder.ViewModels;

/// <summary>The bladeRF part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    private static readonly SerialDeviceOption AnyBladerf = new(null, "First found");

    public ObservableCollection<SerialDeviceOption> BladerfDevices { get; } = [AnyBladerf];

    /// <summary>bladeRF rates offered, kHz.</summary>
    public IReadOnlyList<int> BladerfRatesKhz { get; } = [.. BladerfSource.CommonSampleRates.Select(r => r / 1000)];

    /// <summary>Gains offered with AGC off, dB (clamped to the board's range).</summary>
    public IReadOnlyList<int> BladerfGainsDb { get; } = [.. Enumerable.Range(0, 14).Select(k => k * 5)];

    [ObservableProperty]
    private SerialDeviceOption? _selectedBladerf;

    [ObservableProperty]
    private int _bladerfRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartBladerfCommand))]
    private string _bladerfFrequencyKhz = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBladerfManualGain))]
    private bool _bladerfAgc;

    [ObservableProperty]
    private int _bladerfGainDb;

    [ObservableProperty]
    private bool _bladerfXb200;

    [ObservableProperty]
    private string _bladerfDeviceStatus = "";

    public bool IsBladerfManualGain => !BladerfAgc;

    private BladerfGain BladerfGainSetting => new(BladerfAgc, BladerfGainDb);

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitBladerf(ReceiverSettings r)
    {
        _bladerfRateKhz = BladerfSource.CommonSampleRates.Contains(r.BladerfSampleRate) ? r.BladerfSampleRate / 1000 : BladerfSource.DefaultSampleRate / 1000;
        var centre = BladerfSource.IsTunable(r.BladerfCenterHz) ? r.BladerfCenterHz : BladerfSource.DefaultCenterFrequencyHz;
        _bladerfFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _bladerfAgc = r.BladerfAgc;
        _bladerfGainDb = BladerfGainsDb.Contains(r.BladerfGainDb) ? r.BladerfGainDb : 30;
        _bladerfXb200 = r.BladerfXb200;
        if (!string.IsNullOrWhiteSpace(r.BladerfSerial))
        {
            BladerfDevices.Add(BladerfOption(new BladerfDeviceInfo(r.BladerfSerial, "bladeRF")));
        }

        _selectedBladerf = BladerfDevices[^1];
    }
#pragma warning restore MVVMTK0034

    private static SerialDeviceOption BladerfOption(BladerfDeviceInfo d) => new(d.Serial, $"{d.Product} …{d.ShortSerial}");

    private bool TryParseBladerfFrequency(out double hz) => TryParseKhz(BladerfFrequencyKhz, out hz) && BladerfSource.IsTunable(hz);

    private bool CanStartBladerf() => !IsBusy && TryParseBladerfFrequency(out _);

    [RelayCommand]
    private async Task RefreshBladerfDevicesAsync()
    {
        try
        {
            var found = await Task.Run(_receiver.ListBladerf);
            BladerfDeviceStatus = RefreshSerialDevices(BladerfDevices, found.Select(BladerfOption).ToList(), SelectedBladerf, s => SelectedBladerf = s, "bladeRF");
        }
        catch (InvalidOperationException ex)
        {
            BladerfDeviceStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartBladerf))]
    private async Task StartBladerfAsync()
    {
        if (!TryParseBladerfFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveBladerfSettings(hz);
            var stream = await _receiver.StartBladerfAsync(SelectedBladerf?.Serial, BladerfRateKhz * 1000, hz, BladerfGainSetting, BladerfXb200);
            if (stream.Source is BladerfSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The bladeRF did not start.";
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

    private void SaveBladerfSettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.BladerfSerial = SelectedBladerf?.Serial;
        r.BladerfSampleRate = BladerfRateKhz * 1000;
        if (centerHz is { } hz)
        {
            r.BladerfCenterHz = hz;
        }

        r.BladerfAgc = BladerfAgc;
        r.BladerfGainDb = BladerfGainDb;
        r.BladerfXb200 = BladerfXb200;
        _settings.Save();
    }

    partial void OnBladerfAgcChanged(bool value) => ApplyBladerfGain();

    partial void OnBladerfGainDbChanged(int value) => ApplyBladerfGain();

    partial void OnBladerfXb200Changed(bool value) => SaveBladerfSettings();

    /// <summary>Gain changes take effect at once on every running bladeRF stream.</summary>
    private async void ApplyBladerfGain()
    {
        SaveBladerfSettings();
        var gain = BladerfGainSetting;
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<BladerfSource>())
        {
            if (await source.SetGainAsync(gain) is { } error)
            {
                Error = error;
            }
        }
    }
}
