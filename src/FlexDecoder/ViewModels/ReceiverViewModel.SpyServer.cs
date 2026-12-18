using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.SpyServer;

namespace FlexDecoder.ViewModels;

/// <summary>A SpyServer rate limit as the picker shows it; 0 is the widest the server allows.</summary>
public sealed record SpyServerRateOption(int Rate, string Name);

/// <summary>A SpyServer gain step as the picker shows it; null leaves the server's gain alone.</summary>
public sealed record SpyServerGainOption(int? Index, string Name);

/// <summary>The SpyServer part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    public IReadOnlyList<SpyServerRateOption> SpyServerRates { get; } =
    [
        new(0, "Widest allowed"),
        .. new[] { 768_000, 384_000, 192_000, 96_000, 48_000, 24_000 }.Select(r => new SpyServerRateOption(r, $"Up to {r / 1000} kHz")),
    ];

    public IReadOnlyList<SpyServerGainOption> SpyServerGains { get; } =
    [
        new(null, "Server's gain"),
        .. Enumerable.Range(0, 17).Select(i => new SpyServerGainOption(i, $"Gain step {i}")),
    ];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSpyServerCommand))]
    private string _spyServerAddress = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSpyServerCommand))]
    private string _spyServerFrequencyKhz = "";

    [ObservableProperty]
    private SpyServerRateOption? _selectedSpyServerRate;

    [ObservableProperty]
    private SpyServerGainOption? _selectedSpyServerGain;

    // Sets the backing fields, as a constructor would, so loading settings does not send gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitSpyServer(ReceiverSettings r)
    {
        _spyServerAddress = r.SpyServerAddress ?? "";
        var centre = r.SpyServerCenterHz is > 0 and <= 2e9 ? r.SpyServerCenterHz : SpyServerSource.DefaultCenterFrequencyHz;
        _spyServerFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        _selectedSpyServerRate = SpyServerRates.FirstOrDefault(o => o.Rate == r.SpyServerMaxSampleRate) ?? SpyServerRates[0];
        _selectedSpyServerGain = SpyServerGains.FirstOrDefault(o => o.Index == (r.SpyServerGainIndex < 0 ? null : r.SpyServerGainIndex)) ?? SpyServerGains[0];
    }
#pragma warning restore MVVMTK0034

    private bool TryParseSpyServerFrequency(out double hz) => TryParseKhz(SpyServerFrequencyKhz, out hz) && hz is > 0 and <= 2e9;

    private bool CanStartSpyServer() =>
        !IsBusy && SpyServerProtocol.TryParseAddress(SpyServerAddress, out _, out _) && TryParseSpyServerFrequency(out _);

    [RelayCommand(CanExecute = nameof(CanStartSpyServer))]
    private async Task StartSpyServerAsync()
    {
        if (!SpyServerProtocol.TryParseAddress(SpyServerAddress, out var host, out var port) || !TryParseSpyServerFrequency(out var hz))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveSpyServerSettings(hz);
            var options = new SpyServerOptions(host, port, hz, SelectedSpyServerRate?.Rate ?? 0, SelectedSpyServerGain?.Index);
            var stream = await _receiver.StartSpyServerAsync(options);
            if (stream.Source is SpyServerSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The SpyServer did not start.";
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

    private void SaveSpyServerSettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.SpyServerAddress = string.IsNullOrWhiteSpace(SpyServerAddress) ? null : SpyServerAddress.Trim();
        if (centerHz is { } hz)
        {
            r.SpyServerCenterHz = hz;
        }

        r.SpyServerMaxSampleRate = SelectedSpyServerRate?.Rate ?? 0;
        r.SpyServerGainIndex = SelectedSpyServerGain?.Index ?? -1;
        _settings.Save();
    }

    partial void OnSelectedSpyServerRateChanged(SpyServerRateOption? value) => SaveSpyServerSettings();

    /// <summary>Gain changes go at once to every running SpyServer stream that controls its receiver.</summary>
    partial void OnSelectedSpyServerGainChanged(SpyServerGainOption? value) => ApplySpyServerGain();

    private async void ApplySpyServerGain()
    {
        SaveSpyServerSettings();
        var gain = SelectedSpyServerGain?.Index;
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<SpyServerSource>())
        {
            if (await source.SetGainAsync(gain) is { } error)
            {
                Error = error;
            }
        }
    }
}
