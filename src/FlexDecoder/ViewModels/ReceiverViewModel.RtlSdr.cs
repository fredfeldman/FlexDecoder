using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Signal.RtlSdr;

namespace FlexDecoder.ViewModels;

/// <summary>An RTL-SDR as the device picker shows it: by serial number when it has a useful one, else by place in the list.</summary>
public sealed record RtlSdrDeviceOption(int Index, string? Serial, string Name);

/// <summary>An HF mode as the picker shows it.</summary>
public sealed record RtlSdrHfOption(RtlSdrHfMode Mode, string Name);

/// <summary>The RTL-SDR part of the Receiver page.</summary>
public sealed partial class ReceiverViewModel
{
    private static readonly RtlSdrDeviceOption FirstRtlSdr = new(0, null, "First found");

    public ObservableCollection<RtlSdrDeviceOption> RtlSdrDevices { get; } = [FirstRtlSdr];

    /// <summary>RTL-SDR rates offered, kHz.</summary>
    public IReadOnlyList<int> RtlSdrRatesKhz { get; } = [.. RtlSdrSource.CommonSampleRates.Select(r => r / 1000)];

    public IReadOnlyList<RtlSdrHfOption> RtlSdrHfModes { get; } =
    [
        new(RtlSdrHfMode.Auto, "HF: auto"),
        new(RtlSdrHfMode.DirectQ, "HF: direct Q (V3)"),
        new(RtlSdrHfMode.DirectI, "HF: direct I"),
        new(RtlSdrHfMode.Off, "HF: off (tuner)"),
    ];

    /// <summary>Tuner gains offered with AGC off, dB (set to the tuner's nearest step).</summary>
    public IReadOnlyList<int> RtlSdrGainsDb { get; } = [0, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50];

    [ObservableProperty]
    private RtlSdrDeviceOption? _selectedRtlSdr;

    [ObservableProperty]
    private int _rtlSdrRateKhz;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartRtlSdrCommand))]
    private string _rtlSdrFrequencyKhz = "";

    [ObservableProperty]
    private RtlSdrHfOption? _selectedRtlSdrHfMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartRtlSdrCommand))]
    private string _rtlSdrPpm = "0";

    [ObservableProperty]
    private bool _rtlSdrBiasTee;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRtlSdrManualGain))]
    private bool _rtlSdrAgc;

    [ObservableProperty]
    private int _rtlSdrGainDb;

    [ObservableProperty]
    private string _rtlSdrDeviceStatus = "";

    public bool IsRtlSdrManualGain => !RtlSdrAgc;

    private RtlSdrGain RtlSdrGainSetting => new(RtlSdrAgc, RtlSdrGainDb);

    // Sets the backing fields, as a constructor would, so loading settings does not apply gain to running streams.
#pragma warning disable MVVMTK0034
    private void InitRtlSdr(ReceiverSettings r)
    {
        _rtlSdrRateKhz = RtlSdrSource.CommonSampleRates.Contains(r.RtlSdrSampleRate) ? r.RtlSdrSampleRate / 1000 : RtlSdrSource.DefaultSampleRate / 1000;
        var centre = RtlSdrSource.IsTunable(r.RtlSdrCenterHz) ? r.RtlSdrCenterHz : RtlSdrSource.DefaultCenterFrequencyHz;
        _rtlSdrFrequencyKhz = (centre / 1e3).ToString("0.###", CultureInfo.CurrentCulture);
        var mode = Enum.TryParse<RtlSdrHfMode>(r.RtlSdrHfMode, out var m) ? m : RtlSdrHfMode.Auto;
        _selectedRtlSdrHfMode = RtlSdrHfModes.First(o => o.Mode == mode);
        _rtlSdrPpm = Math.Clamp(r.RtlSdrPpm, -500, 500).ToString(CultureInfo.InvariantCulture);
        _rtlSdrBiasTee = r.RtlSdrBiasTee;
        _rtlSdrAgc = r.RtlSdrAgc;
        _rtlSdrGainDb = RtlSdrGainsDb.Contains(r.RtlSdrGainDb) ? r.RtlSdrGainDb : 30;
        if (!string.IsNullOrWhiteSpace(r.RtlSdrSerial) || r.RtlSdrIndex > 0)
        {
            RtlSdrDevices.Add(new RtlSdrDeviceOption(Math.Max(r.RtlSdrIndex, 0), r.RtlSdrSerial, RtlSdrLabel(r.RtlSdrIndex, r.RtlSdrSerial, "RTL-SDR")));
        }

        _selectedRtlSdr = RtlSdrDevices[^1];
    }
#pragma warning restore MVVMTK0034

    private static string RtlSdrLabel(int index, string? serial, string name) =>
        string.IsNullOrWhiteSpace(serial) ? $"#{index} {name}" : $"{name} {serial}";

    private bool TryParseRtlSdrFrequency(out double hz) => TryParseKhz(RtlSdrFrequencyKhz, out hz) && RtlSdrSource.IsTunable(hz);

    private bool TryParseRtlSdrPpm(out int ppm) =>
        int.TryParse(RtlSdrPpm.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ppm) && ppm is >= -500 and <= 500;

    private bool CanStartRtlSdr() => !IsBusy && TryParseRtlSdrFrequency(out _) && TryParseRtlSdrPpm(out _);

    [RelayCommand]
    private async Task RefreshRtlSdrDevicesAsync()
    {
        try
        {
            var found = await Task.Run(_receiver.ListRtlSdr);
            var selected = SelectedRtlSdr;
            while (RtlSdrDevices.Count > 1)
            {
                RtlSdrDevices.RemoveAt(RtlSdrDevices.Count - 1);
            }

            // Many dongles share the serial 00000001: those are told apart by place in the list.
            var shared = found.GroupBy(d => d.Serial).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            foreach (var d in found)
            {
                var serial = string.IsNullOrWhiteSpace(d.Serial) || shared.Contains(d.Serial) ? null : d.Serial;
                RtlSdrDevices.Add(new RtlSdrDeviceOption(d.Index, serial, RtlSdrLabel(d.Index, serial, d.Name)));
            }

            SelectedRtlSdr = RtlSdrDevices.Skip(1).FirstOrDefault(d => d.Serial is not null ? d.Serial == selected?.Serial : d.Index == selected?.Index && selected?.Serial is null)
                ?? RtlSdrDevices[0];
            RtlSdrDeviceStatus = found.Count switch
            {
                0 => "No RTL-SDR is plugged in (or it lacks the WinUSB driver: install it with Zadig).",
                1 => "1 RTL-SDR found.",
                var n => $"{n} RTL-SDRs found.",
            };
        }
        catch (InvalidOperationException ex)
        {
            RtlSdrDeviceStatus = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartRtlSdr))]
    private async Task StartRtlSdrAsync()
    {
        if (!TryParseRtlSdrFrequency(out var hz) || !TryParseRtlSdrPpm(out var ppm))
        {
            return;
        }

        IsBusy = true;
        Error = "";
        try
        {
            SaveRtlSdrSettings(hz);
            var device = SelectedRtlSdr ?? FirstRtlSdr;
            var options = new RtlSdrOptions(device.Index, device.Serial, RtlSdrRateKhz * 1000, hz,
                SelectedRtlSdrHfMode?.Mode ?? RtlSdrHfMode.Auto, ppm, RtlSdrBiasTee, RtlSdrGainSetting);
            var stream = await _receiver.StartRtlSdrAsync(options);
            if (stream.Source is RtlSdrSource { State: Signal.SignalSourceState.Faulted } failed)
            {
                Error = failed.StatusMessage ?? "The RTL-SDR did not start.";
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

    private void SaveRtlSdrSettings(double? centerHz = null)
    {
        var r = _settings.Current.Receiver;
        r.RtlSdrSerial = SelectedRtlSdr?.Serial;
        r.RtlSdrIndex = SelectedRtlSdr?.Index ?? 0;
        r.RtlSdrSampleRate = RtlSdrRateKhz * 1000;
        if (centerHz is { } hz)
        {
            r.RtlSdrCenterHz = hz;
        }

        r.RtlSdrHfMode = (SelectedRtlSdrHfMode?.Mode ?? RtlSdrHfMode.Auto).ToString();
        if (TryParseRtlSdrPpm(out var ppm))
        {
            r.RtlSdrPpm = ppm;
        }

        r.RtlSdrBiasTee = RtlSdrBiasTee;
        r.RtlSdrAgc = RtlSdrAgc;
        r.RtlSdrGainDb = RtlSdrGainDb;
        _settings.Save();
    }

    partial void OnRtlSdrAgcChanged(bool value) => ApplyRtlSdrGain();

    partial void OnRtlSdrBiasTeeChanged(bool value) => SaveRtlSdrSettings();

    partial void OnSelectedRtlSdrHfModeChanged(RtlSdrHfOption? value) => SaveRtlSdrSettings();

    partial void OnRtlSdrGainDbChanged(int value) => ApplyRtlSdrGain();

    /// <summary>Gain changes take effect at once on every running RTL-SDR stream.</summary>
    private async void ApplyRtlSdrGain()
    {
        SaveRtlSdrSettings();
        var gain = RtlSdrGainSetting;
        foreach (var source in _receiver.Streams.Select(s => s.Source).OfType<RtlSdrSource>())
        {
            if (await source.SetGainAsync(gain) is { } error)
            {
                Error = error;
            }
        }
    }
}
