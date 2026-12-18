using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using FlexDecoder.Services;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Flex;

namespace FlexDecoder.ViewModels;

/// <summary>One running stream on the Receiver page.</summary>
public sealed partial class StreamItemViewModel(ReceiverStream stream) : ObservableObject
{
    public ReceiverStream Stream { get; } = stream;

    public string Name => Stream.Name;

    public bool CanRecord => Stream.Source.Kind == SampleKind.Complex && Stream.Source is not Signal.Recording.IqFileSource;

    [ObservableProperty]
    private string _stateText = "";

    [ObservableProperty]
    private string _statusMessage = "";

    [ObservableProperty]
    private string _frequencyText = "—";

    [ObservableProperty]
    private string _rateText = "—";

    [ObservableProperty]
    private string _levelText = "—";

    [ObservableProperty]
    private string _packetsText = "—";

    [ObservableProperty]
    private string _streamText = "—";

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private string _recordingText = "Not recording";

    [ObservableProperty]
    private bool _isRunning;

    /// <summary>Running, but no samples for a few seconds.</summary>
    [ObservableProperty]
    private bool _isStalled;

    /// <summary>What the card says while a running source sends nothing, with the likely cause for its kind.</summary>
    internal static string StalledText(ISignalSource source, DateTimeOffset lastBlock, DateTimeOffset now)
    {
        var silent = now - lastBlock;
        var since = $"No samples since {lastBlock.UtcDateTime:HH:mm:ss} UTC ({(silent.TotalMinutes >= 2 ? $"{silent.TotalMinutes:0} min" : $"{silent.TotalSeconds:0} s")}), so nothing is being decoded.";
        var hint = source switch
        {
            FlexDaxIqSource => "The radio has stopped sending DAX IQ: in SmartSDR, check that the panadapter is still open and still has this DAX IQ channel. Decoding resumes by itself when data returns; if it does not, stop and start the stream.",
            FlexDaxAudioSource => "The radio has stopped sending DAX audio: in SmartSDR, check that the slice still exists and still has this DAX channel. Decoding resumes by itself when data returns.",
            _ => "Check the device and its connection; decoding resumes by itself when data returns.",
        };
        return since + " " + hint;
    }

    public void Refresh()
    {
        var source = Stream.Source;
        IsRunning = source.State == SignalSourceState.Running;
        var stats = source.Stats;

        // A source stays "Running" when the radio simply stops sending (pan closed in SmartSDR,
        // DAX reassigned, network dropped): its last rate and level would look healthy for ever.
        var now = DateTimeOffset.UtcNow;
        var stalled = IsRunning && stats.IsStalled(now);
        IsStalled = stalled;
        StateText = stalled ? "Running, no data" : source.State.ToString();
        StatusMessage = stalled ? StalledText(source, stats.LastBlockAt!.Value, now) : source.StatusMessage ?? "";
        FrequencyText = source.CenterFrequencyHz <= 0 ? "waiting for the radio's status"
            : source.Kind == SampleKind.Real ? $"{source.CenterFrequencyHz / 1e6:0.000000} MHz (dial)"
            : $"{source.CenterFrequencyHz / 1e6:0.000000} MHz";
        var measured = stalled ? 0 : stats.MeasuredSampleRate;
        RateText = source.SampleRate > 0
            ? $"{source.SampleRate / 1000:0.#} kHz (measured {measured / 1000:0.0} kHz)"
            : measured > 0 ? $"measured {measured / 1000:0.0} kHz" : "—";
        LevelText = stalled ? "— (no data)" : double.IsFinite(stats.LevelDbfs) ? $"{stats.LevelDbfs:0.0} dBFS" : "—";
        PacketsText = $"{stats.Blocks:N0} blocks, {stats.LostPackets:N0} lost, {stats.DroppedBlocks:N0} dropped";
        StreamText = source switch
        {
            FlexDaxIqSource iq => $"{(iq.StreamId is { } id ? $"0x{id:X8}" : "—")}, pan {(iq.PanId is { } p ? $"0x{p:X8}" : "—")}, byte order {iq.DetectedByteOrder}",
            FlexDaxAudioSource audio => $"{(audio.StreamId is { } id ? $"0x{id:X8}" : "—")}, slice {audio.SliceIndex?.ToString() ?? "—"} {audio.SliceMode}",
            Signal.SoundCard.SoundCardSource card => $"{card.Format?.ToString() ?? "—"}, {card.Options.Mode switch
            {
                Signal.SoundCard.SoundCardMode.IQ => "I/Q (left I)",
                Signal.SoundCard.SoundCardMode.IQSwapped => "I/Q (left Q)",
                Signal.SoundCard.SoundCardMode.Right => "audio, right channel",
                Signal.SoundCard.SoundCardMode.Mix => "audio, both channels",
                _ => "audio, left channel",
            }}" + (card.CatDescription is { } cat ? $", CAT {cat}{(card.RigMode is { } mode ? $" ({mode})" : "")}" : ", no CAT"),
            Signal.Soapy.SoapySdrSource soapy => $"{soapy.Hardware ?? soapy.Options.Args}, antenna {soapy.Antenna ?? "default"}, " +
                (soapy.AutomaticGainOn ? "automatic gain" : $"gain {soapy.GainDb:0.#} dB") +
                (string.IsNullOrWhiteSpace(soapy.Options.Settings) ? "" : $", {soapy.Options.Settings}"),
            Signal.SpyServer.SpyServerSource spy => $"{spy.Device?.DeviceName ?? "—"}, {spy.FormatName}, " +
                (spy.CanControl ? "in control" : spy.TuningRange is var (lo, hi) ? $"shared, tune {lo / 1e3:0}–{hi / 1e3:0} kHz" : "shared"),
            Signal.Kiwi.KiwiSdrSource kiwi => $"{(double.IsNaN(kiwi.RssiDbm) ? "—" : $"{kiwi.RssiDbm:0} dBm")}, " +
                (kiwi.Agc ? "AGC" : $"gain {kiwi.ManualGainDb} dB") + (kiwi.AdcOverflows > 0 ? $", {kiwi.AdcOverflows:N0} ADC overflows" : ""),
            Signal.Sdrplay.SdrplaySource rsp => $"{rsp.Model ?? "RSP"}, antenna {(rsp.Antenna == Signal.Sdrplay.SdrplayAntenna.HiZ ? "Hi-Z" : rsp.Antenna.ToString())}, " +
                (rsp.Gain.Agc ? "AGC" : $"gain reduction {rsp.Gain.GainReductionDb} dB") + $", LNA state {rsp.Gain.LnaState}" + (rsp.Overloaded ? ", OVERLOAD" : ""),
            Signal.OpenHpsdr.OpenHpsdrSource hpsdr => $"{hpsdr.Session.Radio.BoardName}, receiver {hpsdr.Index + 1} of {hpsdr.Session.ReceiverCount}, " +
                $"firmware {hpsdr.Session.Radio.CodeVersion / 10.0:0.0}, " +
                (hpsdr.Session.Radio.IsHermesLite ? $"LNA {hpsdr.Session.Gain.LnaDb} dB" : $"attenuator {hpsdr.Session.Gain.AttenuationDb} dB") +
                (hpsdr.Session.AdcOverloads > 0 ? $", {hpsdr.Session.AdcOverloads:N0} ADC overloads" : "") + (hpsdr.Session.Overloaded ? ", OVERLOAD" : ""),
            Signal.RtlSdr.RtlSdrSource rtl => $"tuner {rtl.Tuner ?? "—"}{(rtl.DirectSampling ? ", direct sampling" : "")}, " +
                (rtl.Gain.Agc ? "AGC" : $"gain {rtl.TunerGainDb:0.#} dB") + (rtl.Options.Ppm != 0 ? $", {rtl.Options.Ppm:+0;-0} ppm" : "") + (rtl.BiasTeeOn ? ", bias-T on" : ""),
            Signal.Hackrf.HackrfSource hackrf => $"{hackrf.Board ?? "HackRF"}, firmware {(string.IsNullOrEmpty(hackrf.Firmware) ? "—" : hackrf.Firmware)}, " +
                $"LNA {hackrf.Gain.LnaDb} dB, VGA {hackrf.Gain.VgaDb} dB" + (hackrf.Gain.Amp ? ", amp on" : "") + (hackrf.BasebandFilterHz > 0 ? $", filter {hackrf.BasebandFilterHz / 1e6:0.##} MHz" : ", filter auto"),
            Signal.Bladerf.BladerfSource blade => $"{blade.Board ?? "bladeRF"}{(blade.Xb200 ? " + XB-200" : "")}, firmware {(string.IsNullOrEmpty(blade.Firmware) ? "—" : blade.Firmware)}, " +
                (blade.Gain.Automatic ? "AGC" : $"gain {blade.GainDb} dB") + $", filter {blade.BandwidthHz / 1e6:0.###} MHz",
            Signal.Airspy.AirspyHfSource airspy => $"firmware {(string.IsNullOrEmpty(airspy.Firmware) ? "—" : airspy.Firmware)}, " +
                (airspy.Gain.Agc ? "AGC" : $"AGC off, {airspy.Gain.AttenuationDb} dB attenuation") + (airspy.Gain.Lna ? ", LNA on" : ""),
            _ => "—",
        };

        var recorder = Stream.Recorder;
        IsRecording = recorder is { IsOpen: true };
        RecordingText = recorder is null ? "Not recording"
            : recorder.IsOpen ? $"Recording {Path.GetFileName(recorder.Path)}: {recorder.BytesWritten / 1048576.0:0.0} MB"
            : $"Stopped: {recorder.StopReason}";
    }
}
