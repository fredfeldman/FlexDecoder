using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Tones;

/// <summary>
/// Reports when a steady carrier appears or disappears near the channel frequency, with its
/// offset and SNR, then follows its frequency to a small fraction of a hertz and reports its drift.
/// A test mode: it proves the receive chain and channel host end to end on any AM broadcast or
/// time-signal station. On a time-signal station (whose carrier is held to an atomic standard) the
/// carrier's offset from the published frequency is the receive chain's own frequency error.
/// </summary>
public sealed class CarrierMode : IDecoderMode
{
    public const string ModeId = "carrier";

    /// <summary>The frequency database's mode id for time-signal stations.</summary>
    public const string TimeSignalModeId = "time";

    /// <summary>Channel bandwidth searched for a carrier, ± Hz around the frequency.</summary>
    public const double SearchHalfWidthHz = 1000;

    private readonly IFrequencyDatabase? _frequencies;

    public CarrierMode()
    {
    }

    /// <param name="frequencies">Where to find time-signal stations, to report the receive chain's frequency error.</param>
    public CarrierMode(IFrequencyDatabase frequencies)
    {
        _frequencies = frequencies;
    }

    public string Id => ModeId;

    public string DisplayName => "Carrier detector";

    public ModeCategory Category => ModeCategory.Test;

    public string Description => "Reports a steady carrier within ±1 kHz: its offset, SNR and drift; on a time-signal station, the receiver's frequency error. For testing the receive chain.";

    public ChannelSpec Channel { get; } = new(0, 1200, 4000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new CarrierDecoder(context, TimeStation(context.FrequencyHz));

    /// <summary>The listed time-signal station nearest the channel, if one is within the searched band.</summary>
    private KnownFrequency? TimeStation(double hz) =>
        _frequencies?.All
            .Where(f => f.ModeId == TimeSignalModeId && Math.Abs(f.CentreHz - hz) <= SearchHalfWidthHz)
            .OrderBy(f => Math.Abs(f.CentreHz - hz))
            .FirstOrDefault();
}

/// <summary>
/// Measures the strongest bin within ±<see cref="CarrierMode.SearchHalfWidthHz"/> against the median
/// of the channel (the noise). On above <see cref="OnDb"/>, off below <see cref="OffDb"/>. While on,
/// a <see cref="CarrierTracker"/> follows the carrier: its precise offset is reported once
/// <see cref="ReportAfterSeconds"/> have been followed, and its mean, drift and spread when it goes.
/// </summary>
internal sealed class CarrierDecoder : IChannelDecoder
{
    public const double OnDb = 15;
    public const double OffDb = 10;

    /// <summary>Seconds of tracking before the precise offset is reported.</summary>
    public const int ReportAfterSeconds = 10;

    /// <summary>Frames the level must stay below <see cref="OffDb"/> before the carrier is called gone.</summary>
    private const int OffFrames = 3;

    private readonly ChannelContext _context;
    private readonly KnownFrequency? _station;
    private readonly SpectrumAnalyzer _analyzer;
    private bool _on;
    private int _lowFrames;
    private double? _snr;
    private long _found;
    private DateTimeOffset _onSince;
    private CarrierTracker? _tracker;
    private bool _reported;

    public CarrierDecoder(ChannelContext context, KnownFrequency? station = null)
    {
        _context = context;
        _station = station;

        // About 2 Hz bins at 4 kHz; two FFTs averaged per frame keep noise peaks about 7 dB over the median.
        var size = 1;
        while (size < context.SampleRate / 2)
        {
            size <<= 1;
        }

        _analyzer = new SpectrumAnalyzer(size, framesPerSecond: 2, averaging: 2);
    }

    public ChannelDecoderStats Stats => new(_snr, _on, _found, _found);

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        foreach (var frame in _analyzer.Process(iq, complex: true, _context.SampleRate, 0))
        {
            Measure(frame, time);
        }

        if (_tracker is not null)
        {
            _tracker.Process(iq);
            if (!_reported && _tracker.Means.Count >= ReportAfterSeconds && _tracker.Summary() is { } s)
            {
                _reported = true;
                Emit(time, $"Carrier at {Signed(s.Hz, "0.00")} Hz", _snr ?? 0,
                    [("Offset", $"{Signed(s.Hz, "0.00")} Hz"), .. Calibration(s.Hz)]);
            }
        }
    }

    /// <summary>The samples break: the tracker's phase means nothing across the gap, so it starts again.</summary>
    public void Flush() => _tracker = null;

    private void Measure(SpectrumFrame frame, DateTimeOffset time)
    {
        // Noise from the searched bins only: outside them the channel filter rolls off.
        var searched = new List<float>();
        var best = -1;
        for (var i = 0; i < frame.PowerDb.Length; i++)
        {
            if (Math.Abs(frame.FrequencyOf(i)) > CarrierMode.SearchHalfWidthHz)
            {
                continue;
            }

            searched.Add(frame.PowerDb[i]);
            if (best < 0 || frame.PowerDb[i] > frame.PowerDb[best])
            {
                best = i;
            }
        }

        if (best < 0)
        {
            return;
        }

        var noise = Median(searched);

        var snr = frame.PowerDb[best] - noise;
        _snr = snr;
        var offset = frame.FrequencyOf(best);

        if (!_on && snr >= OnDb)
        {
            _on = true;
            _lowFrames = 0;
            _found++;
            _onSince = time;
            _tracker = new CarrierTracker(_context.SampleRate, offset);
            _reported = false;
            Emit(time, $"Carrier on at {Signed(offset, "0")} Hz, SNR {snr:0} dB", snr,
                [("Offset", $"{Signed(offset, "0")} Hz"), ("SNR", $"{snr:0.0} dB"), ("Level", $"{frame.PowerDb[best]:0.0} dBFS")]);
        }
        else if (_on && snr < OffDb)
        {
            if (++_lowFrames >= OffFrames)
            {
                _on = false;
                var lasted = time - _onSince;
                List<(string, string)> fields = [("Duration", $"{lasted.TotalSeconds:0.0} s")];
                if (_tracker?.Summary() is { } s)
                {
                    fields.Add(("Offset", $"{Signed(s.Hz, "0.00")} Hz"));
                    if (s.DriftHzPerMinute is { } drift)
                    {
                        fields.Add(("Drift", $"{Signed(drift, "0.000")} Hz/min"));
                    }

                    fields.Add(("Spread", $"{s.SpreadHz:0.000} Hz"));
                    fields.AddRange(Calibration(s.Hz));
                }

                _tracker = null;
                Emit(time, $"Carrier off after {lasted.TotalSeconds:0} s", snr, [.. fields]);
            }
        }
        else
        {
            _lowFrames = 0;
            if (_on && _tracker is null)
            {
                // After a break in the samples.
                _tracker = new CarrierTracker(_context.SampleRate, offset);
            }
        }
    }

    /// <summary>
    /// On a time-signal station: how far the carrier appears from its published frequency, in Hz
    /// and parts per million, which is the receive chain's own error (radio clock and tuning).
    /// </summary>
    private (string, string)[] Calibration(double offsetHz)
    {
        if (_station is not { } station)
        {
            return [];
        }

        var error = _context.FrequencyHz + offsetHz - station.CentreHz;
        var ppm = error / station.CentreHz * 1e6;
        return [("Station", station.Name), ("Frequency error", $"{Signed(error, "0.00")} Hz ({Signed(ppm, "0.000")} ppm)")];
    }

    private void Emit(DateTimeOffset time, string summary, double snr, (string Name, string Value)[] fields) =>
        _context.Emit(new DecodedMessage(CarrierMode.ModeId, time, _context.FrequencyHz, _context.Source, summary,
            [.. fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))], SnrDb: snr));

    private static string Signed(double hz, string format) => hz >= 0 ? $"+{hz.ToString(format)}" : hz.ToString(format);

    private static float Median(List<float> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    public void Dispose()
    {
    }
}
