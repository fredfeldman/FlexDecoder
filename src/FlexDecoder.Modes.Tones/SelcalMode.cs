using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Tones;

/// <summary>
/// SELCAL on HF aviation voice channels: every call heard, as its code ("AB-CD"). Channels are
/// given as published (the USB dial frequency, e.g. 8891 kHz); the tones lie 312.6–1557.8 Hz
/// above it. With settings, the channels of the SELCAL page are decoded wherever a stream covers
/// them. See <see cref="Selcal"/> for the sources.
/// </summary>
public sealed class SelcalMode(ISettingsService? settings = null) : IAutoChannelMode
{
    public const string ModeId = "selcal";

    /// <summary>Middle of the tone range in USB audio, Hz: the channel's centre.</summary>
    public const double AudioCentreHz = 935;

    /// <summary>A call of the same code within this long is counted as a repeat.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(30);

    public string Id => ModeId;

    public string DisplayName => "SELCAL";

    public ModeCategory Category => ModeCategory.Aviation;

    public string Description => "Aviation selective calling on HF voice channels: the four-tone code of every call (16- and 32-tone).";

    public ChannelSpec Channel { get; } = new(AudioCentreHz, 750, 4000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Selcal is { Enabled: true } s ? [.. s.ChannelsKhz.Select(k => k * 1e3)] : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised for every call heard on any channel (not for the identifier's trial decodes).</summary>
    public event EventHandler<SelcalReception>? CallHeard;

    /// <summary>Call after changing the SELCAL settings (enabled, channel list).</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new SelcalDecoder(this, context);

    internal void Report(SelcalReception reception) => CallHeard?.Invoke(this, reception);
}

/// <summary>A call as the SELCAL page lists it.</summary>
/// <param name="Repeat">The same code was heard within <see cref="SelcalMode.RepeatWindow"/> before.</param>
public sealed record SelcalReception(DateTimeOffset Time, double ChannelKhz, string Source, SelcalCall Call, bool Repeat);

internal sealed class SelcalDecoder(SelcalMode mode, ChannelContext context) : IChannelDecoder
{
    private readonly SelcalReceiver _receiver = new(context.SampleRate);
    private readonly Dictionary<string, DateTimeOffset> _heard = [];
    private DateTimeOffset? _origin;
    private long _samples;
    private long _calls;

    public ChannelDecoderStats Stats => new(_receiver.LastSnrDb, _receiver.Hearing, _receiver.Pulses / 2, _calls);

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        // Times follow the sample count between flushes: anchor them on the first block.
        _origin ??= time.AddSeconds(-_samples / context.SampleRate);
        _samples += iq.Length / 2;
        Report(_receiver.Process(iq));
    }

    public void Flush()
    {
        Report(_receiver.Flush());
        _origin = null;
        _samples = 0;
    }

    private void Report(List<SelcalCall> calls)
    {
        foreach (var call in calls)
        {
            _calls++;
            var time = (_origin ?? DateTimeOffset.UtcNow).AddSeconds(call.StartSeconds);
            var repeat = _heard.TryGetValue(call.Code, out var last) && time - last <= SelcalMode.RepeatWindow;
            _heard[call.Code] = time;
            foreach (var old in _heard.Where(h => time - h.Value > SelcalMode.RepeatWindow).Select(h => h.Key).ToList())
            {
                _heard.Remove(old);
            }

            var hz = call.Tones.Select(t => Selcal.FrequenciesHz[t].ToString("0.0")).ToArray();
            var system = Selcal.IsClassic(call.Tones) ? "16-tone" : "SELCAL 32";
            List<KeyValuePair<string, string>> fields =
            [
                new("Code", call.Code),
                new("Tones", $"{hz[0]} + {hz[1]} Hz, then {hz[2]} + {hz[3]} Hz"),
                new("System", system),
                new("Pulses", $"{call.FirstPulseSeconds:0.00} s, gap {Math.Max(0, call.GapSeconds):0.00} s, {call.SecondPulseSeconds:0.00} s"),
                new("Offset", $"{(call.MistuneHz >= 0 ? "+" : "")}{call.MistuneHz:0.0} Hz"),
                new("SNR", $"{call.SnrDb:0} dB"),
            ];
            if (repeat)
            {
                fields.Add(new("Repeat", "yes"));
            }

            context.Emit(new DecodedMessage(SelcalMode.ModeId, time, context.FrequencyHz, context.Source,
                $"SELCAL {call.Code}{(repeat ? " (repeat)" : "")}", fields, SnrDb: call.SnrDb));
            if (!context.IsProbe)
            {
                mode.Report(new SelcalReception(time, context.FrequencyHz / 1e3, context.Source, call, repeat));
            }
        }
    }

    public void Dispose()
    {
    }
}
