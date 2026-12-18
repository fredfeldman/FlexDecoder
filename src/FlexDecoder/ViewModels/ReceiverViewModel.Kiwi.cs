using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.Kiwi;

namespace FlexDecoder.ViewModels;

/// <summary>The KiwiSDR part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    /// <summary>Manual gains offered with AGC off, dB.</summary>
    public IReadOnlyList<int> KiwiManualGainsDb { get; } = [.. Enumerable.Range(0, 13).Select(k => k * 10)];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartKiwiCommand))]
    private string _kiwiAddress = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartKiwiCommand))]
    private string _kiwiFrequencyKhz = "";

    /// <summary>Only for Kiwis that need one; never saved.</summary>
    [ObservableProperty]
    private string _kiwiPassword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKiwiManualGain))]
    private bool _kiwiAgc;

    [ObservableProperty]
    private int _kiwiManualGainDb;

    public bool IsKiwiManualGain => !KiwiAgc;

    // Sets the backing fields, as a constructor would, so loading settings does not send gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitKiwi(ReceiverSettings r)
    {
        _kiwiAddress = r.KiwiAddress ?? "";
        var centre = r.KiwiCenterHz is > 0 and <= 32e6 ? r.KiwiCenterHz : KiwiSdrSource.DefaultCenterFrequencyHz;
        _kiwiFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _kiwiAgc = r.KiwiAgc;
        _kiwiManualGainDb = KiwiManualGainsDb.Contains(r.KiwiManualGainDb) ? r.KiwiManualGainDb : 50;
    }
#pragma warning restore MVVMTK0034

    private bool TryParseKiwiFrequency(out double hz)
    {
        hz = 0;
        if (!double.TryParse(KiwiFrequencyKhz, NumberStyles.Float, CultureInfo.CurrentCulture, out var khz)
            && !double.TryParse(KiwiFrequencyKhz, NumberStyles.Float, CultureInfo.InvariantCulture, out khz))
        {
            return false;
        }

        hz = khz * 1e3;
        return hz is > 0 and <= 32e6;
    }

    private bool CanStartKiwi() => !IsBusy && KiwiProtocol.TryParseAddress(KiwiAddress, out _, out _) && TryParseKiwiFrequency(out _);

    [RelayCommand(CanExecute = nameof(CanStartKiwi))]
    private async Task StartKiwiAsync()
    {
        if (!KiwiProtocol.TryParseAddress(KiwiAddress, out var host, out var port) || !TryParseKiwiFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveKiwiSettings(hz);
            var password = string.IsNullOrEmpty(KiwiPassword) ? null : KiwiPassword;
            var stream = await _receiver.StartKiwiSdrAsync(host, port, hz, password, KiwiAgc, KiwiManualGainDb);
            if (stream.Source is KiwiSdrSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The KiwiSDR did not start.";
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

    private void SaveKiwiSettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.KiwiAddress = string.IsNullOrWhiteSpace(KiwiAddress) ? null : KiwiAddress.Trim();
        if (centerHz is { } hz)
        {
            r.KiwiCenterHz = hz;
        }

        r.KiwiAgc = KiwiAgc;
        r.KiwiManualGainDb = KiwiManualGainDb;
        _settings.Save();
    }

    partial void OnKiwiAgcChanged(bool value) => ApplyKiwiGain();

    partial void OnKiwiManualGainDbChanged(int value) => ApplyKiwiGain();

    /// <summary>Gain changes take effect at once on every running KiwiSDR stream.</summary>
    private async void ApplyKiwiGain()
    {
        SaveKiwiSettings();
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<KiwiSdrSource>())
        {
            if (await source.SetAgcAsync(KiwiAgc, KiwiManualGainDb) is { } error)
            {
                Error = error;
            }
        }
    }
}
