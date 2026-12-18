using System.Globalization;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// Third-generation ALE (STANAG 4538 / MIL-STD-188-141B appendix C) as a plug-in mode: every BW0
/// burst's link set-up PDU (calls, handshakes, scanning calls, broadcasts, notifications, time
/// PDUs), every BW1 traffic management or HDL acknowledgement PDU, LDL data packets (BW3) and LDL
/// acknowledgements (BW4), with the addresses they carry. HDL data (BW2) is not decoded. Published frequencies are the USB dial frequency, the
/// carrier 1800 Hz above.
/// </summary>
public sealed class Ale3GDecoderMode : IDecoderMode
{
    public const string ModeId = "stanag4538";

    public string Id => ModeId;

    public string DisplayName => "3G ALE (STANAG 4538)";

    public ModeCategory Category => ModeCategory.Military;

    public string Description => "Third-generation ALE: 8-PSK bursts carrying link set-up calls and handshakes, traffic management, and LDL data and acknowledgements.";

    public ChannelSpec Channel { get; } = new(Ale3G.CarrierHz, 1500, SerialToneFrontEnd.Rate);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new Ale3GChannelDecoder(context);

    /// <summary>An 11-bit address as its number, member and dwell group.</summary>
    internal static string Address(int address) =>
        string.Create(CultureInfo.InvariantCulture, $"{address} (member {address >> 5}, group {address & 31})");

    /// <summary>Printable text of data bytes, others as dots, cut at 48 characters.</summary>
    internal static string Preview(ReadOnlySpan<byte> data)
    {
        var text = new string([.. data[..Math.Min(data.Length, 48)].ToArray().Select(b => b is >= 0x20 and < 0x7F ? (char)b : '.')]);
        return data.Length > 48 ? text + "…" : text;
    }

    /// <summary>The waveform's name.</summary>
    internal static string WaveName(Ale3GWave wave) => wave switch
    {
        Ale3GWave.Bw0 => "BW0 (link set-up)",
        Ale3GWave.Bw1 => "BW1 (traffic management / HDL acknowledgement)",
        Ale3GWave.Bw3 => "BW3 (LDL data)",
        _ => "BW4 (LDL acknowledgement)",
    };

    /// <summary>A PDU's one-line summary and fields.</summary>
    internal static (string Summary, List<KeyValuePair<string, string>> Fields) Describe(Ale3GPdu pdu)
    {
        var fields = new List<KeyValuePair<string, string>>();
        void Add(string key, object value) => fields.Add(new(key, Convert.ToString(value, CultureInfo.InvariantCulture)!));
        string summary;
        switch (pdu)
        {
            case Ale3GCall c:
                summary = $"Call to member {c.CalledMember} from {Address(c.Caller)}: {Ale3GPdu.CallTypeName(c.CallType)}";
                Add("PDU", "LE_Call");
                Add("Called member", c.CalledMember);
                Add("Caller", Address(c.Caller));
                Add("Call type", Ale3GPdu.CallTypeName(c.CallType));
                break;
            case Ale3GHandshake h:
                var argument = h.Command switch
                {
                    0 or 7 => Ale3GHandshake.ReasonName(h.Argument),
                    1 or 2 or 3 => $"channel {h.Argument}",
                    _ => $"argument {h.Argument}",
                };
                summary = $"Handshake (link ID {h.LinkId}): {Ale3GHandshake.CommandName(h.Command)}, {argument}";
                Add("PDU", "LE_Handshake");
                Add("Link ID", h.LinkId);
                Add("Command", Ale3GHandshake.CommandName(h.Command));
                Add("Argument", argument);
                break;
            case Ale3GScanningCall s:
                summary = $"Scanning call to {Address(s.Called)}";
                Add("PDU", "LE_Scanning_Call");
                Add("Called", Address(s.Called));
                break;
            case Ale3GBroadcast b:
                summary = $"Broadcast {(b.Countdown == 0 ? "next dwell" : $"countdown {b.Countdown}")}: {Ale3GPdu.CallTypeName(b.CallType)} on channel {b.Channel}";
                Add("PDU", "LE_Broadcast");
                Add("Countdown", b.Countdown);
                Add("Call type", Ale3GPdu.CallTypeName(b.CallType));
                Add("Channel", b.Channel);
                break;
            case Ale3GNotification n:
                summary = $"Notification from {Address(n.Caller)}: {Ale3GNotification.StatusName(n.Status)}";
                Add("PDU", "LE_Notification");
                Add("Caller", Address(n.Caller));
                Add("Status", Ale3GNotification.StatusName(n.Status));
                break;
            case Ale3GGroupTime g:
                summary = $"Group time broadcast: server group {g.ServerGroup}, dwell {g.Dwell}, slot {g.Slot}";
                Add("PDU", "LE_Group_Time_Broadcast");
                Add("Server group", g.ServerGroup);
                Add("Dwell", g.Dwell);
                Add("Slot", g.Slot);
                break;
            case Ale3GTimeOffset o:
                summary = $"Time offset {(o.Negative ? "−" : "+")}{o.Offset} (quality {o.TimeQuality})";
                Add("PDU", "LE_Time_Offset");
                Add("Offset", $"{(o.Negative ? "-" : "+")}{o.Offset}");
                Add("Time quality", o.TimeQuality);
                break;
            case Ale3GTm tm:
                var tmArgument = tm.Type == 2 ? Ale3GTm.ReasonName(tm.Argument) : Ale3GTm.TrafficName(tm.Argument);
                summary = $"Traffic {Ale3GTm.TypeName(tm.Type)} to {Address(tm.Destination)} from {Address(tm.Source)}: {tmArgument}";
                Add("PDU", tm.Type switch { 0 => "TM_REQ", 1 => "TM_CONF", 2 => "TM_TERM", _ => "TM" });
                Add("Destination", tm.Destination == 0x7FF ? "all stations (2047)" : Address(tm.Destination));
                Add("Source", Address(tm.Source));
                Add(tm.Type == 2 ? "Reason" : "Traffic", tmArgument);
                if (tm.Type == 0 || tm.Argument <= 7)
                {
                    Add("Priority", Ale3GTm.PriorityName(tm.Priority));
                }

                break;
            case Ale3GHdlAck ack:
                var mask = Convert.ToString(ack.Mask, 2).PadLeft(24, '0');
                summary = $"HDL acknowledgement: {ack.Acknowledged} of 24 packets received ({mask})";
                Add("PDU", "HDL_ACK");
                Add("Packets received", mask);
                break;
            case Ale3GHdlEom:
                summary = "HDL end of message";
                Add("PDU", "HDL_EOM");
                break;
            case Ale3GLdlData d:
                var preview = Preview(d.Payload.AsSpan(0, d.DataBytes));
                summary = $"LDL data, {d.Payload.Length} bytes ({d.Position}): {preview}";
                Add("PDU", "LDL_DATA");
                Add("Packet", d.Position);
                Add("Data bytes", d.DataBytes);
                Add("Data", Convert.ToHexString(d.Payload.AsSpan(0, d.DataBytes)));
                break;
            case Ale3GLdlUndecoded:
                summary = "LDL data burst, not decoded (packet over 64 bytes, or errors)";
                Add("PDU", "LDL_DATA");
                break;
            case Ale3GLdlAck a:
                summary = a.Ack && a.Complete
                    ? "LDL acknowledgement, datagram complete (or LDL end of message)"
                    : $"LDL {(a.Ack ? "acknowledgement" : "negative acknowledgement")}{(a.Complete ? ", datagram complete" : "")}";
                Add("PDU", a.Ack && a.Complete ? "LDL_ACK or LDL_EOM" : "LDL_ACK");
                Add("Packet", a.Ack ? "received" : "not received");
                Add("Datagram complete", a.Complete ? "yes" : "no");
                break;
            default:
                summary = pdu.ToString();
                break;
        }

        return (summary, fields);
    }
}

internal sealed class Ale3GChannelDecoder(ChannelContext context) : IChannelDecoder
{
    private readonly SerialToneFrontEnd _frontEnd = new(context.SampleRate);
    private Ale3GReceiver _receiver = new();
    private DateTimeOffset? _origin;
    private long _bursts;
    private long _lastBurstSample = long.MinValue;

    public ChannelDecoderStats Stats
    {
        get
        {
            var recent = _receiver.SamplesIn - _lastBurstSample < 10 * Ale3GReceiver.Rate;
            var n = Interlocked.Read(ref _bursts);
            return new(recent ? _receiver.SnrDb : null, recent, n, n);
        }
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time - TimeSpan.FromSeconds(_receiver.SamplesIn / Ale3GReceiver.Rate);
        foreach (var burst in _receiver.Process(_frontEnd.Process(iq)))
        {
            _lastBurstSample = burst.Sample;
            Interlocked.Increment(ref _bursts);
            var (summary, fields) = Ale3GDecoderMode.Describe(burst.Pdu);
            fields.Add(new("Burst", Ale3GDecoderMode.WaveName(burst.Wave)));
            if (burst.Wave == Ale3GWave.Bw3)
            {
                fields.Add(new("Coded block", burst.CodedBlock == 0 ? "0 (even forward transmission)" : "1 (odd forward transmission)"));
            }

            fields.Add(new("Carrier", Stanag4285ChannelDecoder.Hz(burst.FrequencyHz)));
            fields.Add(new("SNR", $"{burst.SnrDb:0.0} dB"));
            var at = _origin.Value + TimeSpan.FromSeconds(burst.Sample / Ale3GReceiver.Rate);
            var raw = burst.Pdu switch
            {
                Ale3GLdlData data => Convert.ToHexString(data.Payload),
                Ale3GLdlUndecoded => null,
                _ => string.Concat(burst.Pdu.Bits().Select(b => b == 1 ? '1' : '0')),
            };
            context.Emit(new DecodedMessage(Ale3GDecoderMode.ModeId, at, context.FrequencyHz, context.Source, summary, fields, raw, burst.SnrDb));
        }
    }

    public void Flush()
    {
        _receiver = new Ale3GReceiver();
        _origin = null;
        _lastBurstSample = long.MinValue;
    }

    public void Dispose()
    {
    }
}
