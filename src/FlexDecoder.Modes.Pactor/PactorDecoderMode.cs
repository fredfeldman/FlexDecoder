using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// PACTOR-I listen mode: ARQ links (both stations) and FEC transmissions, 100 and 200 Bd,
/// Huffman or ASCII text, call and end-of-contact packets, control signals. PACTOR-II, -III and
/// -IV are proprietary and unpublished; the signal identifier recognises them but they are not
/// decoded.
/// </summary>
public sealed class PactorDecoderMode : IDecoderMode
{
    public const string ModeId = "pactor";

    public string Id => ModeId;

    public string DisplayName => "PACTOR-I";

    public ModeCategory Category => ModeCategory.Utility;

    public string Description => "PACTOR-I listen mode: ARQ links and FEC broadcasts, 100/200 Bd FSK with 200 Hz shift, Huffman or ASCII text, calls and QRTs.";

    /// <summary>The channel frequency is the centre between the tones; ±400 Hz holds the tones with the AFC's margin.</summary>
    public ChannelSpec Channel { get; } = new(0, 400, 2000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new PactorChannelDecoder(context);
}

internal sealed class PactorChannelDecoder(ChannelContext context) : IChannelDecoder
{
    private const int MaxLine = 100;
    private const double LineIdleSeconds = 4;

    /// <summary>A link with nothing heard for this long is over.</summary>
    private const double LinkIdleSeconds = 20;

    /// <summary>Packets from one station start this close to a whole number of cycles apart.</summary>
    private const double PhaseToleranceSeconds = 0.08;

    private readonly PactorReceiver _receiver = new(context.SampleRate);
    private readonly List<PactorEvent> _events = [];
    private readonly List<Station> _stations = [];
    private readonly StringBuilder _log = new();
    private readonly int[] _controls = new int[4];
    private DateTimeOffset? _origin;
    private long _lastHeard = long.MinValue;
    private long _lastFrameStart = long.MinValue;
    private Station? _lastFrameStation;
    private (string Callsign, double Phase, long At)? _call;
    private long _linkStart;
    private int _linkFrames;
    private int _linkRepeats;
    private long _found;
    private long _decoded;

    private double Rate => context.SampleRate;

    /// <summary>Two stations, or control signals: an ARQ link rather than one station's FEC.</summary>
    private bool IsLink => _stations.Count > 1 || _controls.Sum() > 0;

    public ChannelDecoderStats Stats => new(
        _receiver.ToneDb,
        _lastHeard != long.MinValue && _receiver.Samples - _lastHeard < 3 * Rate,
        Interlocked.Read(ref _found),
        Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _events.Clear();
        _receiver.Process(iq, _events);
        Handle();

        foreach (var s in _stations.Where(s => s.Line.Length > 0 && _receiver.Samples - s.LastChar > LineIdleSeconds * Rate))
        {
            EndLine(s);
        }

        if (_lastHeard != long.MinValue && _receiver.Samples - _lastHeard > LinkIdleSeconds * Rate)
        {
            EndLink("signal lost");
        }
    }

    public void Flush()
    {
        _events.Clear();
        _receiver.Flush(_events);
        Handle();
        EndLink("end of input");
        _origin = null;
    }

    public void Dispose()
    {
    }

    private DateTimeOffset At(long sample) => _origin!.Value + TimeSpan.FromSeconds(sample / Rate);

    private void Handle()
    {
        foreach (var e in _events)
        {
            // A control signal answers a packet; on its own (the final CS after a QRT) it starts nothing.
            if (e is PactorControl && _linkFrames == 0 && _call is null)
            {
                continue;
            }

            if (_lastHeard == long.MinValue)
            {
                _linkStart = e.Start;
            }

            _lastHeard = Math.Max(_lastHeard, e.Start);
            switch (e)
            {
                case PactorCall call:
                    OnCall(call);
                    break;
                case PactorControl cs:
                    _controls[cs.Index]++;
                    Log(cs.Start, "  ", $"{cs.Name}{(cs.Errors > 0 ? " (1 bit wrong)" : "")}");
                    break;
                case PactorFrame frame:
                    OnFrame(frame);
                    break;
            }
        }
    }

    private void OnCall(PactorCall call)
    {
        Interlocked.Increment(ref _found);
        var phase = Phase(call.Start);
        Log(call.Start, "  ", call.Reversed ? $"end-of-contact pattern for {call.Callsign}" : $"call to {call.Callsign}{(call.FastCopyMatches ? "" : " (200 Bd copy not read)")}");
        if (_call is { } c && c.Callsign == call.Callsign && call.Start - c.At < 10 * Rate)
        {
            _call = (call.Callsign, phase, call.Start);
            return;
        }

        _call = (call.Callsign, phase, call.Start);
        var summary = call.Reversed ? $"End of contact with {call.Callsign}" : $"Call to {call.Callsign}";
        KeyValuePair<string, string>[] fields =
        [
            new("Called", call.Callsign),
            new("200 Bd copy", call.FastCopyMatches ? "read: link can start at 200 Bd" : "not read"),
            new("Centre", $"{_receiver.CentreHz:+0;-0} Hz"),
        ];
        context.Emit(new DecodedMessage(PactorDecoderMode.ModeId, At(call.Start), context.FrequencyHz, context.Source, summary, fields, null, _receiver.ToneDb));
    }

    private void OnFrame(PactorFrame frame)
    {
        Interlocked.Increment(ref _found);
        Interlocked.Increment(ref _decoded);
        var station = StationFor(frame.Start);
        _lastFrameStart = frame.Start;
        _lastFrameStation = station;
        _linkFrames++;

        var repeat = station.Last is { } last && last.Status.Count == frame.Status.Count
            && (last.Header == frame.Header || last.Data.AsSpan().SequenceEqual(frame.Data));
        var text = frame.Status.Qrt ? "" : frame.Text;
        Log(frame.Start, station.Label, $"{frame.Baud} Bd #{frame.Status.Count} {frame.Header:X2} {frame.Status.Format}{(frame.Status.BreakIn ? " BK" : "")}{(frame.Status.Qrt ? " QRT" : "")}{(frame.Copies > 1 ? $" (memory ARQ, {frame.Copies} copies)" : "")}{(repeat ? " repeat" : "")} {Printable(text)}");
        if (repeat)
        {
            _linkRepeats++;
            return;
        }

        station.Last = frame;
        station.Baud = frame.Baud;
        station.Format = frame.Status.Format;
        station.Packets++;
        if (frame.Status.Qrt)
        {
            OnQrt(frame, station);
            return;
        }

        foreach (var ch in text)
        {
            AddToLine(station, ch, frame.Start);
        }
    }

    private void OnQrt(PactorFrame frame, Station station)
    {
        // The QRT packet carries the receiving station's address byte-reversed.
        var reversed = frame.Data.Reverse().ToArray();
        var to = PactorReceiver.Callsign(reversed.AsSpan(0, Math.Min(reversed.Length, PactorProtocol.AddressBytes)));
        EndLine(station);
        KeyValuePair<string, string>[] fields =
        [
            new("From", station.Name),
            new("To", to ?? "not read"),
        ];
        context.Emit(new DecodedMessage(PactorDecoderMode.ModeId, At(frame.Start), context.FrequencyHz, context.Source,
            $"QRT{(to is null ? "" : $" to {to}")}", fields, null, _receiver.ToneDb));
        EndLink("QRT");
    }

    /// <summary>
    /// Which station sent a packet: back to back with the previous packet (FEC) it is the same
    /// station; otherwise the one whose packets start at the same point of the 1.25 s cycle.
    /// </summary>
    private Station StationFor(long start)
    {
        var gap = (start - _lastFrameStart) / Rate;
        if (_lastFrameStation is { } previous && gap > 0.9 && gap < 1.05)
        {
            previous.Phase = Phase(start);
            return previous;
        }

        var phase = Phase(start);
        var match = _stations.FirstOrDefault(s => PhaseDistance(s.Phase, phase) < PhaseToleranceSeconds);
        if (match is not null)
        {
            match.Phase = phase;
            return match;
        }

        // A link has two stations; a packet at a new point of the cycle after a changeover is
        // from the one that did not send the last packet.
        if (IsLink && _stations.Count >= 2 && _stations.FirstOrDefault(s => s != _lastFrameStation) is { } other)
        {
            other.Phase = phase;
            return other;
        }

        var label = ((char)('A' + (_stations.Count % 26))).ToString();
        var name = $"station {label}";
        if (_call is { } c)
        {
            name = PhaseDistance(c.Phase, phase) < PhaseToleranceSeconds ? $"station {label} (calling {c.Callsign})" : c.Callsign;
        }

        var station = new Station(label, name, phase);
        _stations.Add(station);
        return station;
    }

    private double Phase(long sample) => sample / Rate % PactorProtocol.CycleSeconds;

    private static double PhaseDistance(double a, double b)
    {
        var d = Math.Abs(a - b) % PactorProtocol.CycleSeconds;
        return Math.Min(d, PactorProtocol.CycleSeconds - d);
    }

    private void AddToLine(Station s, char ch, long sample)
    {
        if (s.Line.Length == 0)
        {
            s.LineStart = sample;
        }

        s.LastChar = sample;
        if (ch is '\n' or '\r')
        {
            EndLine(s);
        }
        else if (!char.IsControl(ch))
        {
            s.Line.Append(ch);
            if (s.Line.Length >= MaxLine)
            {
                EndLine(s);
            }
        }
    }

    private void EndLine(Station s)
    {
        var text = s.Line.ToString().Trim();
        s.Line.Clear();
        if (_origin is null || text.Length == 0)
        {
            return;
        }

        KeyValuePair<string, string>[] fields =
        [
            new("Station", s.Name),
            new("Speed", $"{s.Baud} Bd"),
            new("Format", s.Format == PactorDataFormat.Huffman ? "Huffman" : "ASCII"),
            new("Centre", $"{_receiver.CentreHz:+0;-0} Hz"),
        ];
        context.Emit(new DecodedMessage(PactorDecoderMode.ModeId, At(s.LineStart), context.FrequencyHz, context.Source,
            IsLink ? $"{s.Label}: {text}" : text, fields, text, _receiver.ToneDb));
    }

    /// <summary>One message per link or transmission, with the packet log as its raw content.</summary>
    private void EndLink(string reason)
    {
        foreach (var s in _stations)
        {
            EndLine(s);
        }

        if (_origin is not null && _linkFrames > 0)
        {
            var names = string.Join(" and ", _stations.Select(s => s.Name));
            var controls = string.Join(", ", Enumerable.Range(0, 4).Where(i => _controls[i] > 0).Select(i => $"CS{i + 1} ×{_controls[i]}"));
            KeyValuePair<string, string>[] fields =
            [
                new("Stations", names),
                new("Kind", IsLink ? "ARQ link" : "FEC transmission"),
                new("Packets", $"{_linkFrames} ({_linkRepeats} repeats)"),
                new("Control signals", controls.Length > 0 ? controls : "none heard"),
                new("Ended", reason),
                new("CRC", _receiver.Crc?.ToString() ?? "not yet settled"),
            ];
            context.Emit(new DecodedMessage(PactorDecoderMode.ModeId, At(_linkStart), context.FrequencyHz, context.Source,
                $"PACTOR-I {(IsLink ? "link" : "FEC")}: {names}, {_linkFrames} packets", fields, _log.ToString(), _receiver.ToneDb));
        }

        _stations.Clear();
        _log.Clear();
        Array.Clear(_controls);
        _call = null;
        _lastHeard = long.MinValue;
        _lastFrameStart = long.MinValue;
        _lastFrameStation = null;
        _linkFrames = 0;
        _linkRepeats = 0;
    }

    private void Log(long sample, string who, string what)
    {
        if (_origin is not null)
        {
            _log.AppendLine(CultureInfo.InvariantCulture, $"{At(sample).UtcDateTime:HH:mm:ss.ff} {who,-2} {what}");
        }
    }

    private static string Printable(string s) =>
        string.Concat(s.Select(c => c switch { '\r' => "\\r", '\n' => "\\n", _ when char.IsControl(c) => $"<{(int)c:X2}>", _ => c.ToString() }));

    private sealed class Station(string label, string name, double phase)
    {
        public string Label { get; } = label;

        public string Name { get; } = name;

        public double Phase { get; set; } = phase;

        public PactorFrame? Last { get; set; }

        public int Baud { get; set; }

        public PactorDataFormat Format { get; set; }

        public int Packets { get; set; }

        public StringBuilder Line { get; } = new();

        public long LineStart { get; set; }

        public long LastChar { get; set; }
    }
}
