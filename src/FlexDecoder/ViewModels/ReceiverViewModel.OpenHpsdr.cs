using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.OpenHpsdr;

namespace FlexDecoder.ViewModels;

/// <summary>The OpenHPSDR part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    /// <summary>Addresses of radios found, for the editable address box.</summary>
    public ObservableCollection<string> OpenHpsdrAddresses { get; } = [];

    /// <summary>Rates offered, kHz: Protocol 1's (48–384) and Protocol 2's (up to 1536); the radio refuses a rate its protocol lacks.</summary>
    public IReadOnlyList<int> OpenHpsdrRatesKhz { get; } = [.. OpenHpsdrProtocol.SampleRates.Union(OpenHpsdrProtocol2.SampleRates).Order().Select(r => r / 1000)];

    /// <summary>Hermes-Lite 2 LNA gains offered, dB.</summary>
    public IReadOnlyList<int> OpenHpsdrLnaGainsDb { get; } = [.. Enumerable.Range(0, 31).Select(k => -12 + (2 * k))];

    /// <summary>Hermes / ANAN attenuator settings offered, dB.</summary>
    public IReadOnlyList<int> OpenHpsdrAttenuationsDb { get; } = [.. Enumerable.Range(0, 32)];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartOpenHpsdrCommand))]
    private string _openHpsdrAddress = "";

    [ObservableProperty]
    private int _openHpsdrRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartOpenHpsdrCommand))]
    private string _openHpsdrFrequenciesKhz = "";

    [ObservableProperty]
    private int _openHpsdrLnaDb;

    [ObservableProperty]
    private int _openHpsdrAttenuationDb;

    [ObservableProperty]
    private string _openHpsdrStatus = "";

    private OpenHpsdrGain OpenHpsdrGainSetting => new(OpenHpsdrLnaDb, OpenHpsdrAttenuationDb);

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitOpenHpsdr(ReceiverSettings r)
    {
        _openHpsdrAddress = r.OpenHpsdrAddress ?? "";
        if (_openHpsdrAddress.Length > 0)
        {
            OpenHpsdrAddresses.Add(_openHpsdrAddress);
        }

        _openHpsdrRateKhz = OpenHpsdrRatesKhz.Contains(r.OpenHpsdrSampleRate / 1000) ? r.OpenHpsdrSampleRate / 1000 : 192;
        _openHpsdrFrequenciesKhz = string.IsNullOrWhiteSpace(r.OpenHpsdrFrequenciesKhz) ? "7074, 14074" : r.OpenHpsdrFrequenciesKhz;
        _openHpsdrLnaDb = OpenHpsdrLnaGainsDb.Contains(r.OpenHpsdrLnaDb) ? r.OpenHpsdrLnaDb : 20;
        _openHpsdrAttenuationDb = Math.Clamp(r.OpenHpsdrAttenuationDb, 0, 31);
    }
#pragma warning restore MVVMTK0034

    /// <summary>Reads "7074, 10136 14074" (kHz, separated by commas, semicolons or spaces) as hertz, one receiver each.</summary>
    internal static bool TryParseFrequencyList(string text, out List<double> hz)
    {
        hz = [];
        foreach (var part in text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParseKhz(part, out var f) || f < 10e3 || f > 61.44e6)
            {
                return false;
            }

            hz.Add(f);
        }

        return hz.Count is >= 1 and <= OpenHpsdrProtocol.MaxReceivers;
    }

    private bool CanStartOpenHpsdr() => !IsBusy && !string.IsNullOrWhiteSpace(OpenHpsdrAddress) && TryParseFrequencyList(OpenHpsdrFrequenciesKhz, out _);

    [RelayCommand]
    private async Task RefreshOpenHpsdrRadiosAsync()
    {
        OpenHpsdrStatus = "Looking for radios…";
        try
        {
            var radios = await _receiver.DiscoverOpenHpsdrAsync();
            var typed = OpenHpsdrAddress;
            OpenHpsdrAddresses.Clear();
            foreach (var radio in radios)
            {
                OpenHpsdrAddresses.Add(radio.Address.Address.ToString());
            }

            if (radios.Count > 0 && !OpenHpsdrAddresses.Contains(typed))
            {
                OpenHpsdrAddress = OpenHpsdrAddresses[0];
            }

            OpenHpsdrStatus = radios.Count == 0
                ? "No OpenHPSDR radio answered. Type its address if it is on another network."
                : string.Join("; ", radios.Select(r => $"{r.Description}, up to {r.MaxReceivers} receivers"));
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            OpenHpsdrStatus = $"Could not look for radios: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartOpenHpsdr))]
    private async Task StartOpenHpsdrAsync()
    {
        if (!TryParseFrequencyList(OpenHpsdrFrequenciesKhz, out var frequencies))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveOpenHpsdrSettings();
            var streams = await _receiver.StartOpenHpsdrAsync(OpenHpsdrAddress, OpenHpsdrRateKhz * 1000, frequencies, OpenHpsdrGainSetting);
            if (streams.Select(s => s.Source).OfType<OpenHpsdrSource>().FirstOrDefault(s => s.State == Signal.SignalSourceState.Faulted) is { } failed)
            {
                Error = failed.StatusMessage ?? "The radio did not start.";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Net.Sockets.SocketException)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private void SaveOpenHpsdrSettings()
    {
        var r = _settings.Current.Receiver;
        r.OpenHpsdrAddress = string.IsNullOrWhiteSpace(OpenHpsdrAddress) ? null : OpenHpsdrAddress.Trim();
        r.OpenHpsdrSampleRate = OpenHpsdrRateKhz * 1000;
        r.OpenHpsdrFrequenciesKhz = OpenHpsdrFrequenciesKhz.Trim();
        r.OpenHpsdrLnaDb = OpenHpsdrLnaDb;
        r.OpenHpsdrAttenuationDb = OpenHpsdrAttenuationDb;
        _settings.Save();
    }

    partial void OnOpenHpsdrLnaDbChanged(int value) => ApplyOpenHpsdrGain();

    partial void OnOpenHpsdrAttenuationDbChanged(int value) => ApplyOpenHpsdrGain();

    /// <summary>Gain changes take effect at once on every running OpenHPSDR radio.</summary>
    private void ApplyOpenHpsdrGain()
    {
        SaveOpenHpsdrSettings();
        var gain = OpenHpsdrGainSetting;
        foreach (var session in _receiver.Streams.Select(s => s.Source).OfType<OpenHpsdrSource>().Select(s => s.Session).Distinct())
        {
            session.SetGain(gain);
        }
    }
}
