using System.Globalization;
using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// STANAG 4285 as a plug-in mode: channels are added by hand or tried by the signal identifier.
/// Published frequencies are the USB dial frequency, the carrier 1800 Hz above it. Reports the
/// data rate and interleaver once found, then each message between SOM and EOM: its text when it
/// reads as text, otherwise its size (most traffic is encrypted).
/// </summary>
public sealed class Stanag4285DecoderMode : IDecoderMode
{
    public const string ModeId = "stanag4285";

    public string Id => ModeId;

    public string DisplayName => "STANAG 4285";

    public ModeCategory Category => ModeCategory.Military;

    public string Description => "NATO serial-tone HF modem: 2400 Bd PSK on 1800 Hz, 75–3600 bps; finds the rate and interleaver and decodes messages.";

    public ChannelSpec Channel { get; } = new(Stanag4285.CarrierHz, 1500, Stanag4285Receiver.Rate);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new Stanag4285ChannelDecoder(context);

    /// <summary>A message's one-line summary and fields.</summary>
    internal static (string Summary, string Raw, List<KeyValuePair<string, string>> Fields) Describe(Stanag4285Message message) =>
        SerialTonePayload.Describe(RateText(message.Mode), message.Complete, message.Bits);

    internal static string RateText(Stanag4285Mode mode) => mode.ToString();
}

internal sealed class Stanag4285ChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly SerialToneFrontEnd _frontEnd;
    private Stanag4285Receiver _receiver = new();
    private Stanag4285Decoder _decoder = null!;
    private DateTimeOffset? _origin;
    private long _transmissions;
    private long _messages;
    private bool _wasLocked;

    public Stanag4285ChannelDecoder(ChannelContext context)
    {
        _context = context;
        _frontEnd = new SerialToneFrontEnd(context.SampleRate);
        NewDecoder();
    }

    public ChannelDecoderStats Stats =>
        new(_receiver.Locked ? _receiver.SnrDb : null, _receiver.Locked, Interlocked.Read(ref _transmissions), Interlocked.Read(ref _messages));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time - TimeSpan.FromSeconds(_receiver.SamplesIn / Stanag4285Receiver.Rate);
        foreach (var frame in _receiver.Process(_frontEnd.Process(iq)))
        {
            if (frame.Lost)
            {
                _decoder.End();
                NewDecoder();
                _wasLocked = false;
                Status("STANAG 4285 signal lost");
                continue;
            }

            if (!_wasLocked)
            {
                _wasLocked = true;
                Interlocked.Increment(ref _transmissions);
                Status($"STANAG 4285 sync, carrier {Hz(frame.FrequencyHz)}");
            }

            _decoder.Add(frame);
        }
    }

    public void Flush()
    {
        _decoder.End();
        _receiver = new Stanag4285Receiver();
        NewDecoder();
        _origin = null;
        _wasLocked = false;
    }

    public void Dispose()
    {
    }

    /// <summary>An offset in Hz with its sign (never "−0.0").</summary>
    internal static string Hz(double hz) => $"{Math.Round(hz, 1) + 0.0:+0.0;-0.0;0.0} Hz";

    private DateTimeOffset Now => (_origin ?? DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(_receiver.SamplesIn / Stanag4285Receiver.Rate);

    private void NewDecoder()
    {
        var decoder = _decoder = new Stanag4285Decoder();
        decoder.ModeFound += mode =>
        {
            var errors = decoder.ChipErrorRate is { } r ? $", {r:P0} chip errors" : "";
            Emit(
                $"Rate found: {Stanag4285DecoderMode.RateText(mode)}{errors}",
                null,
                [
                    new("Rate", Stanag4285DecoderMode.RateText(mode)),
                    new("Carrier", Hz(_receiver.FrequencyHz)),
                    new("Scrambler", _receiver.Scrambler == ScramblerVariant.Standard ? "standard" : _receiver.Scrambler.ToString()),
                ]);
        };
        decoder.MessageDecoded += message =>
        {
            var (summary, raw, fields) = Stanag4285DecoderMode.Describe(message);
            Interlocked.Increment(ref _messages);
            Emit(summary, raw, fields);
        };
    }

    private void Emit(string summary, string? raw, List<KeyValuePair<string, string>> fields)
    {
        if (_receiver.Locked && !double.IsNaN(_receiver.SnrDb))
        {
            fields.Add(new("SNR", $"{_receiver.SnrDb:0.0} dB"));
        }

        _context.Emit(new DecodedMessage(Stanag4285DecoderMode.ModeId, Now, _context.FrequencyHz, _context.Source, summary, fields, raw,
            _receiver.Locked && !double.IsNaN(_receiver.SnrDb) ? _receiver.SnrDb : null));
    }

    private void Status(string text) =>
        _context.Emit(new DecoderStatus(Stanag4285DecoderMode.ModeId, Now, _context.FrequencyHz, _context.Source, text));
}
