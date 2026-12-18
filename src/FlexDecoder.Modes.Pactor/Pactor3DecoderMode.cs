using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// PACTOR-III monitor: what the published description allows without the unpublished code,
/// interleaver and compression tables. Per link: speed levels heard (from the tones in use and
/// DBPSK/DQPSK), repeats and cycle length (from the published packet headers), control signals
/// and frequency offset. User data is not decoded. The link's PACTOR-I call, before it switches to
/// PACTOR-III, is shown by the PACTOR-I mode.
/// </summary>
public sealed class Pactor3DecoderMode : IDecoderMode
{
    public const string ModeId = "pactor3";

    public string Id => ModeId;

    public string DisplayName => "PACTOR-III (monitor)";

    public ModeCategory Category => ModeCategory.Utility;

    public string Description => "PACTOR-III link monitor: speed level, repeats, cycle and control signals from the tones and published headers; the data itself is not decodable.";

    /// <summary>The channel frequency is the signal's centre (1500 Hz audio); its tones span ±1020 Hz, plus ±100 Hz of tuning error.</summary>
    public ChannelSpec Channel { get; } = new(0, 1250, 8000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new Pactor3ChannelDecoder(context);
}

internal sealed class Pactor3ChannelDecoder(ChannelContext context) : IChannelDecoder
{
    /// <summary>A link with nothing heard for this long is over.</summary>
    private const double LinkIdleSeconds = 15;

    /// <summary>A lone burst is not a link: a second packet must follow within this.</summary>
    private const double ConfirmSeconds = 10;

    private readonly Pactor3Receiver _receiver = new(context.SampleRate);
    private readonly List<Pactor3Burst> _bursts = [];
    private readonly List<Pactor3Burst> _link = [];
    private DateTimeOffset? _origin;
    private long _found;
    private long _decoded;
    private bool _announced;

    private double Rate => context.SampleRate;

    public ChannelDecoderStats Stats => new(
        _receiver.LastSnrDb,
        _link.Count > 0 && _receiver.Samples - _link[^1].Start < 3 * Rate,
        Interlocked.Read(ref _found),
        Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        _bursts.Clear();
        _receiver.Process(iq, _bursts);
        Handle();
        if (_link.Count > 0 && _receiver.Samples - (_link[^1].Start + _link[^1].Length) > LinkIdleSeconds * Rate)
        {
            EndLink("signal lost");
        }
    }

    public void Flush()
    {
        _bursts.Clear();
        _receiver.Flush(_bursts);
        Handle();
        EndLink("end of input");
        _origin = null;
    }

    public void Dispose()
    {
    }

    private DateTimeOffset At(long sample) => _origin!.Value + TimeSpan.FromSeconds(sample / Rate);

    private IEnumerable<Pactor3Burst> Packets => _link.Where(b => b.Kind == Pactor3BurstKind.Packet);

    private void Handle()
    {
        foreach (var b in _bursts)
        {
            Interlocked.Increment(ref _found);
            if (_link.Count > 0 && b.Start - (_link[^1].Start + _link[^1].Length) > LinkIdleSeconds * Rate)
            {
                EndLink("signal lost");
            }

            // A control signal answers a packet; alone it starts nothing.
            if (b.Kind == Pactor3BurstKind.Control && !Packets.Any())
            {
                continue;
            }

            // Before a link is confirmed, only packets that look like PACTOR-III count: the tone pattern
            // alone also fits FT8 and other busy channels. Afterwards every packet is logged.
            if (!_announced && b.Kind == Pactor3BurstKind.Packet && !Credible(b))
            {
                continue;
            }

            // Until a second packet confirms it, a lone packet more than ConfirmSeconds old is dropped.
            if (!_announced && Packets.Any() && b.Start - Packets.Last().Start > ConfirmSeconds * Rate)
            {
                _link.Clear();
                if (b.Kind == Pactor3BurstKind.Control)
                {
                    continue;
                }
            }

            _link.Add(b);
            if (!_announced && b.Kind == Pactor3BurstKind.Packet && Packets.SkipLast(1).Any(earlier => SameLink(earlier, b)))
            {
                // Start the link at the packet the confirming one agrees with.
                var first = Packets.SkipLast(1).First(earlier => SameLink(earlier, b));
                _link.RemoveRange(0, _link.IndexOf(first));
                _announced = true;
                Announce();
            }

            if (_announced)
            {
                Interlocked.Increment(ref _decoded);
            }
        }
    }

    /// <summary>
    /// A packet that is PACTOR-III and not just something with tones on the 120 Hz grid: its
    /// symbols are DBPSK or DQPSK, or it carries one of the published packet headers.
    /// </summary>
    internal static bool Credible(Pactor3Burst p) => p.Header is not null || p.Modulation is "DBPSK" or "DQPSK";

    /// <summary>Off by at most this between two packets of one link (one station's tuning).</summary>
    internal const double SameLinkOffsetHz = 10;

    /// <summary>
    /// Packets start a whole number of short cycles apart (a long cycle is three), to within this:
    /// 1.25 s, or 1.4 s in long-path mode.
    /// </summary>
    internal const double CycleToleranceSeconds = 0.1;

    /// <summary>Two packets of one link: on the same frequency, a whole number of cycles apart.</summary>
    private bool SameLink(Pactor3Burst a, Pactor3Burst b)
    {
        if (Math.Abs(a.OffsetHz - b.OffsetHz) > SameLinkOffsetHz)
        {
            return false;
        }

        var seconds = (b.Start - a.Start) / Rate;
        return new[] { Pactor3Protocol.ShortCycleSeconds, Pactor3Protocol.LongPathShortCycleSeconds }.Any(cycle =>
        {
            var cycles = seconds / cycle;
            return cycles >= 0.5 && Math.Abs(cycles - Math.Round(cycles)) * cycle <= CycleToleranceSeconds;
        });
    }

    private static string Level(Pactor3Burst p) => p.Level is >= 1 and <= 6 ? $"SL{p.Level}" : "SL?";

    private void Announce()
    {
        var first = Packets.First();
        KeyValuePair<string, string>[] fields =
        [
            new("Speed level", Describe(first.Level)),
            new("Offset", string.Create(CultureInfo.InvariantCulture, $"{first.OffsetHz:+0.0;-0.0} Hz")),
        ];
        context.Emit(new DecodedMessage(Pactor3DecoderMode.ModeId, At(first.Start), context.FrequencyHz, context.Source,
            $"PACTOR-III link: {Level(first)} ({first.Modulation})", fields, null, first.ToneSnrDb));
    }

    private static string Describe(int level) => level is >= 1 and <= 6
        ? $"{level}: {Pactor3Protocol.ToneSets[level].Length} tones, {(Pactor3Protocol.IsDqpsk(level) ? "DQPSK" : "DBPSK")}, code rate {Pactor3Protocol.CodeRate(level)}, {Pactor3Protocol.PhysicalRate(level)} bit/s raw"
        : "not settled";

    private void EndLink(string reason)
    {
        if (_announced && _origin is not null)
        {
            var packets = Packets.ToList();
            var controls = _link.Count(b => b.Kind == Pactor3BurstKind.Control);
            var withHeader = packets.Where(p => p.Header is not null).ToList();
            var repeats = withHeader.Count(p => p.Request == true);
            var levels = string.Join(", ", packets.GroupBy(p => p.Level).OrderBy(g => g.Key).Select(g => $"{Level(g.First())} ×{g.Count()}"));
            var changes = 0;
            for (var i = 1; i < packets.Count; i++)
            {
                changes += packets[i].Level != packets[i - 1].Level ? 1 : 0;
            }

            var cycle = Cycle(packets, withHeader);
            var agree = withHeader.Count(p => p.HeaderAgrees == true);
            var log = new StringBuilder();
            foreach (var b in _link)
            {
                log.AppendLine(CultureInfo.InvariantCulture, $"{At(b.Start).UtcDateTime:HH:mm:ss.ff} {Line(b)}");
            }

            var seconds = (_link[^1].Start + _link[^1].Length - _link[0].Start) / Rate;
            KeyValuePair<string, string>[] fields =
            [
                new("Packets", $"{packets.Count} ({levels})"),
                new("Speed level changes", changes.ToString(CultureInfo.InvariantCulture)),
                new("Repeats requested", withHeader.Count > 0 ? repeats.ToString(CultureInfo.InvariantCulture) : "headers not read"),
                new("Cycle", cycle),
                new("Control signals", controls.ToString(CultureInfo.InvariantCulture)),
                new("Headers read", $"{withHeader.Count} of {packets.Count}{(withHeader.Count > 0 ? $"; speed level agrees with the tones in {agree}" : "")}"),
                new("Header layout", _receiver.Layout?.ToString() ?? "not yet settled"),
                new("Offset", string.Create(CultureInfo.InvariantCulture, $"{packets.Average(p => p.OffsetHz):+0.0;-0.0} Hz")),
                new("Duration", string.Create(CultureInfo.InvariantCulture, $"{seconds:0} s")),
                new("Ended", reason),
            ];
            context.Emit(new DecodedMessage(Pactor3DecoderMode.ModeId, At(_link[0].Start), context.FrequencyHz, context.Source,
                $"PACTOR-III link: {packets.Count} packets, {levels}", fields, log.ToString(), packets.Average(p => p.ToneSnrDb)));
        }

        _link.Clear();
        _announced = false;
    }

    /// <summary>Short or long cycles: from the headers when read, else from the spacing of the packets.</summary>
    private string Cycle(List<Pactor3Burst> packets, List<Pactor3Burst> withHeader)
    {
        if (withHeader.Count > 0)
        {
            var longCycles = withHeader.Count(p => p.LongCycle == true);
            return longCycles == 0 ? "short (1.25 s)" : longCycles == withHeader.Count ? "long (3.75 s, data mode)" : $"short and long ({longCycles} long)";
        }

        var gaps = packets.Zip(packets.Skip(1), (a, b) => (b.Start - a.Start) / Rate).Where(g => g < 5).ToList();
        if (gaps.Count == 0)
        {
            return "not measured";
        }

        var g = gaps.Order().ElementAt(gaps.Count / 2);
        return g < 2 ? string.Create(CultureInfo.InvariantCulture, $"short ({g:0.00} s apart)") : string.Create(CultureInfo.InvariantCulture, $"long ({g:0.00} s apart)");
    }

    private string Line(Pactor3Burst b) => b.Kind == Pactor3BurstKind.Control
        ? string.Create(CultureInfo.InvariantCulture, $"   control signal, {b.Length / Rate * 1000:0} ms")
        : string.Create(CultureInfo.InvariantCulture,
            $"{Level(b),-4} {b.Modulation,-5} {b.OffsetHz,6:+0.0;-0.0} Hz {b.ToneSnrDb,4:0} dB  {(b.Header is { } h ? $"header VH{h}{(b.Request == true ? " repeat" : "")}{(b.LongCycle == true ? " long" : "")}{(b.HeaderErrors > 0 ? $" ({b.HeaderErrors} bits wrong)" : "")}{(b.HeaderAgrees == false ? " (level disagrees)" : "")}" : "header not read")}{(b.ConstantTones > 0 ? $", constant headers {b.ConstantMatches}/{b.ConstantTones}" : "")}");
}
