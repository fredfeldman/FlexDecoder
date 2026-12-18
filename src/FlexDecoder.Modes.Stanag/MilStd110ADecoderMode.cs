using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// MIL-STD-188-110A serial tone as a plug-in mode: channels are added by hand or tried by the
/// signal identifier; published frequencies are the USB dial frequency, the carrier 1800 Hz above.
/// Each transmission's preamble gives the rate and interleaver, reported at once; the message
/// follows at its EOM: its text when it reads as text, otherwise its size.
/// </summary>
public sealed class MilStd110ADecoderMode : IDecoderMode
{
    public const string ModeId = "milstd110a";

    public string Id => ModeId;

    public string DisplayName => "MIL-STD-188-110A";

    public ModeCategory Category => ModeCategory.Military;

    public string Description => "US serial-tone HF modem: 2400 Bd PSK on 1800 Hz, 75–4800 bps; the preamble names the rate and interleaver.";

    public ChannelSpec Channel { get; } = new(MilStd110A.CarrierHz, 1500, SerialToneFrontEnd.Rate);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new MilStd110AChannelDecoder(context);
}

internal sealed class MilStd110AChannelDecoder(ChannelContext context) : IChannelDecoder
{
    private readonly SerialToneFrontEnd _frontEnd = new(context.SampleRate);
    private MilStd110AReceiver _receiver = new();
    private MilStd110ADecoder? _decoder;
    private MilStd110APreamble? _preamble;
    private DateTimeOffset? _origin;
    private long _transmissions;
    private long _messages;

    public ChannelDecoderStats Stats =>
        new(_receiver.Locked ? _receiver.SnrDb : null, _receiver.Locked, Interlocked.Read(ref _transmissions), Interlocked.Read(ref _messages));

    private DateTimeOffset Now => (_origin ?? DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(_receiver.SamplesIn / SerialToneFrontEnd.Rate);

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time - TimeSpan.FromSeconds(_receiver.SamplesIn / SerialToneFrontEnd.Rate);
        foreach (var e in _receiver.Process(_frontEnd.Process(iq)))
        {
            switch (e)
            {
                case MilStd110APreamble p:
                    EndMessage();
                    _preamble = p;
                    _decoder = new MilStd110ADecoder(p.Mode);
                    _decoder.MessageDecoded += Report;
                    Interlocked.Increment(ref _transmissions);
                    Emit(
                        $"Preamble: {RateText(p.Mode)}",
                        null,
                        [
                            new("Rate", RateText(p.Mode)),
                            new("D1, D2", $"{p.D1}, {p.D2}"),
                            new("Carrier", Stanag4285ChannelDecoder.Hz(p.FrequencyHz)),
                        ]);
                    break;
                case MilStd110AUnsupported u:
                    Emit(
                        u is { D1: 7, D2: 7 } ? "Preamble: 2400 bps secure voice (not decoded)" : $"Preamble with D1, D2 = {u.D1}, {u.D2} (not decoded)",
                        null,
                        [new("D1, D2", $"{u.D1}, {u.D2}")]);
                    break;
                case MilStd110ASoft s:
                    _decoder?.Add(s.Bits);
                    if (_decoder is { Finished: true })
                    {
                        // The EOM has been decoded: what follows is flush. Look for the next preamble.
                        _decoder = null;
                        _receiver.Reset();
                    }

                    break;
                case MilStd110ALost:
                    EndMessage();
                    Status("MIL-STD-188-110A signal lost");
                    break;
            }
        }
    }

    public void Flush()
    {
        EndMessage();
        _receiver = new MilStd110AReceiver();
        _origin = null;
    }

    public void Dispose()
    {
    }

    /// <summary>The short setting's D1/D2 cover the zero interleaver too.</summary>
    private static string RateText(MilStd110AMode mode) =>
        mode is { Interleave: MilStd110AInterleave.Short, Coded: true } ? $"{mode.BitRate} bps, short (or no) interleaver" : mode.ToString();

    private void EndMessage()
    {
        _decoder?.End();
        _decoder = null;
    }

    private void Report(MilStd110AMessage message)
    {
        var (summary, raw, fields) = SerialTonePayload.Describe(message.Mode.ToString(), message.Complete, message.Bits);
        Interlocked.Increment(ref _messages);
        Emit(summary, raw, fields);
    }

    private void Emit(string summary, string? raw, List<KeyValuePair<string, string>> fields)
    {
        var snr = _receiver.Locked && !double.IsNaN(_receiver.SnrDb) ? _receiver.SnrDb : (double?)null;
        if (snr is { } db)
        {
            fields.Add(new("SNR", $"{db:0.0} dB"));
        }

        context.Emit(new DecodedMessage(MilStd110ADecoderMode.ModeId, Now, context.FrequencyHz, context.Source, summary, fields, raw, snr));
    }

    private void Status(string text) =>
        context.Emit(new DecoderStatus(MilStd110ADecoderMode.ModeId, Now, context.FrequencyHz, context.Source, text));
}
