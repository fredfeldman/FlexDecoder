using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Dsp;
using FlexDecoder.Services;
using FlexDecoder.Signal;
using FlexDecoder.Simulation;

namespace FlexDecoder.ViewModels;

/// <summary>A signal type the simulator can make.</summary>
public sealed record SimulatorType(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>One signal on the simulated band, as edited on the page.</summary>
public sealed partial class SimulatedSignalRow : ObservableObject
{
    [ObservableProperty]
    private SimulatorType _type;

    [ObservableProperty]
    private double _centreKhz;

    [ObservableProperty]
    private double _snrDb;

    [ObservableProperty]
    private string _channel;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string _status = "";

    public SimulatedSignalRow(SimulatorType type, double centreKhz, double snrDb, string channel)
    {
        _type = type;
        _centreKhz = centreKhz;
        _snrDb = snrDb;
        _channel = channel;
    }

    public SimulatedSignal ToSignal() => new(Type.Id, CentreKhz * 1e3, SnrDb, Channel, Enabled);
}

/// <summary>
/// The Signal Simulator: a band of synthetic signals (made by the modes' own encoders where they
/// exist), each through its own HF channel, played as a stream like a DAX IQ panadapter. The
/// Spectrum, Signal Identifier and decoders take it like any other stream. It never transmits.
/// </summary>
public sealed partial class SimulatorViewModel : ObservableObject
{
    public static IReadOnlyList<double> Rates { get; } = [24_000, 48_000, 96_000, 192_000];

    public static IReadOnlyList<string> Channels { get; } = [.. HfChannelProfile.All.Select(p => p.Name)];

    public static IReadOnlyList<SimulatorType> Types { get; } =
        [.. SyntheticSignals.Types.Concat(SyntheticSignals.Interference).Select(t => new SimulatorType(t, SyntheticSignals.NameOf(t)))];

    /// <summary>The decoder (frequency-database mode) each type belongs to, to place it on a known frequency.</summary>
    private static readonly Dictionary<string, string> ModeOf = new()
    {
        ["hfdl"] = "hfdl", ["ale2g"] = "ale", ["rtty45"] = "rtty", ["rtty50"] = "rtty", ["fsk100"] = "rtty", ["fsk200"] = "rtty",
        ["navtex"] = "navtex", ["dsc"] = "dsc", ["wefax"] = "wefax",
    };

    private readonly ReceiverService _receiver;
    private readonly IFrequencyDatabase _frequencies;
    private ReceiverStream? _stream;
    private SimulatorSource? _source;
    private (double Centre, double Rate) _running;

    public SimulatorViewModel(ReceiverService receiver, IFrequencyDatabase frequencies)
    {
        _receiver = receiver;
        _frequencies = frequencies;
        _receiver.Changed += (_, _) => System.Windows.Application.Current?.Dispatcher.InvokeAsync(UpdateState);
        LoadDemo();
    }

    public ObservableCollection<SimulatedSignalRow> Signals { get; } = [];

    [ObservableProperty]
    private double _centreKhz = 4230;

    [ObservableProperty]
    private double _rate = 96_000;

    [ObservableProperty]
    private SimulatorType? _newType = Types[0];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    private SimulatedSignalRow? _selected;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(ApplyCommand))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(ApplyCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = "Stopped. Start makes a stream named \"Simulator\" that the Spectrum, Signal Identifier and decoders use like a radio stream.";

    public string SpanText => string.Create(CultureInfo.InvariantCulture, $"{CentreKhz - (Rate / 2e3):0.#} – {CentreKhz + (Rate / 2e3):0.#} kHz");

    partial void OnCentreKhzChanged(double value) => OnPropertyChanged(nameof(SpanText));

    partial void OnRateChanged(double value) => OnPropertyChanged(nameof(SpanText));

    [RelayCommand]
    private void Add()
    {
        if (NewType is not { } type)
        {
            return;
        }

        Signals.Add(new SimulatedSignalRow(type, Place(type.Id), 15, "Moderate"));
        Selected = Signals[^1];
    }

    private bool CanRemove() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        if (Selected is { } row)
        {
            Signals.Remove(row);
        }
    }

    /// <summary>A band at 4182–4278 kHz with DSC, NAVTEX and WEFAX on their real frequencies, more signals between, and interference.</summary>
    [RelayCommand]
    private void LoadDemo()
    {
        CentreKhz = 4230;
        Rate = 96_000;
        Signals.Clear();
        void Put(string id, double? khz, double snr, string channel = "Moderate") =>
            Signals.Add(new SimulatedSignalRow(Types.First(t => t.Id == id), khz ?? Place(id), snr, channel));
        Put("dsc", null, 18, "Good");
        Put("navtex", null, 18, "Good");
        Put("wefax", null, 20, "Good");
        Put("rtty50", 4220.0, 18);
        Put("psk31", 4196.0, 15);
        Put("cw", 4190.0, 18, "Good");
        Put("ssb", 4251.5, 20);
        Put("stanag4285", 4244.0, 15);
        Put("spurs", 4266.0, 25, "AWGN");
        Put("noise", 4258.0, 10, "AWGN");
    }

    private bool CanStart() => !IsRunning && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        IsBusy = true;
        Status = "Rendering the signals…";
        try
        {
            var source = new SimulatorSource(CentreKhz * 1e3, Rate, Signals.Select(s => s.ToSignal()));
            _source = source;
            _running = (CentreKhz, Rate);
            _stream = await _receiver.StartSimulatorAsync(source);
            ShowRendered();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Status = $"Could not start: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            UpdateState();
        }
    }

    private bool CanApply() => IsRunning && !IsBusy;

    /// <summary>Puts the edited signals on the running band (a new centre or rate restarts the stream).</summary>
    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        if (_source is null)
        {
            return;
        }

        if (_running != (CentreKhz, Rate))
        {
            await StopAsync();
            await StartAsync();
            return;
        }

        IsBusy = true;
        Status = "Rendering the signals…";
        try
        {
            await _source.UpdateAsync(Signals.Select(s => s.ToSignal()));
            ShowRendered();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (_stream is { } stream)
        {
            await _receiver.StopStreamAsync(stream);
        }

        _stream = null;
        _source = null;
        UpdateState();
        Status = "Stopped.";
    }

    /// <summary>A known frequency of the type's decoder inside the span, else a free place in it.</summary>
    private double Place(string type)
    {
        var low = (CentreKhz * 1e3) - (0.42 * Rate);
        var high = (CentreKhz * 1e3) + (0.42 * Rate);
        if (ModeOf.TryGetValue(type, out var mode)
            && _frequencies.All.FirstOrDefault(f => f.ModeId == mode && f.CentreHz >= low && f.CentreHz <= high) is { } known)
        {
            return Math.Round(known.CentreHz / 10) / 100;
        }

        for (var k = 1; k < 40; k++)
        {
            var khz = CentreKhz + ((k % 2 == 0 ? 1 : -1) * (k / 2) * 4.0);
            if (Math.Abs(khz - CentreKhz) * 1e3 < 0.42 * Rate - 1500 && Signals.All(s => Math.Abs(s.CentreKhz - khz) >= 3))
            {
                return khz;
            }
        }

        return CentreKhz;
    }

    private void ShowRendered()
    {
        if (_source is null)
        {
            return;
        }

        foreach (var (row, r) in Signals.Zip(_source.Rendered))
        {
            row.Status = r.Placed ? "on the air" : r.Problem ?? "";
        }

        var placed = _source.Rendered.Count(r => r.Placed);
        Status = string.Create(CultureInfo.InvariantCulture,
            $"Running: stream \"Simulator\", {CentreKhz:0.###} kHz ± {Rate / 2e3:0} kHz, {placed} signal(s) over noise at {SimulatorSource.NoiseDbfs:0} dBFS. The band repeats every {SimulatorSource.LoopSeconds:0} s.");
    }

    private void UpdateState()
    {
        IsRunning = _stream is { } s && _receiver.Streams.Contains(s) && s.Source.State is SignalSourceState.Running or SignalSourceState.Starting;
        if (!IsRunning && _stream is not null && !IsBusy)
        {
            _stream = null;
            _source = null;
            Status = "Stopped.";
        }
    }
}
