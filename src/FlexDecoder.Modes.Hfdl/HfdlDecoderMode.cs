using System.Globalization;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Dsp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>One HFDL burst that synced (decoded or not), with where and when it was heard.</summary>
/// <param name="Time">When the burst's prekey began.</param>
/// <param name="FrequencyKhz">The channel's published frequency.</param>
/// <param name="Source">The stream it came from.</param>
/// <param name="PrekeyScoreDb">How far the prekey tone stood above the noise in the detector, dB.</param>
/// <param name="Duration">Length of the burst for its mode.</param>
/// <param name="Pdu">The parsed contents, when the CRC checked.</param>
/// <param name="Aircraft">Best-known names of the aircraft involved (flight, registration or ICAO), if any.</param>
public sealed record HfdlReception(
    DateTimeOffset Time,
    double FrequencyKhz,
    string Source,
    HfdlBurstResult Result,
    double PrekeyScoreDb,
    TimeSpan Duration,
    HfdlPdu? Pdu,
    IReadOnlyList<string> Aircraft);

/// <summary>
/// HFDL (ARINC 635) as a plug-in mode. Brings every known ground-station frequency as a channel
/// while HFDL is enabled. Each channel finds bursts by their prekey tone; bursts are demodulated on
/// the thread pool, a few at a time across all channels, then parsed, ACARS-reassembled and fed to
/// the aircraft tracker. Identities, reassembly and tracking are shared by all channels.
/// </summary>
public sealed class HfdlDecoderMode : IAutoChannelMode
{
    public const string ModeId = "hfdl";

    /// <summary>Bursts waiting for demodulation beyond which new ones are dropped.</summary>
    private const int MaxPendingBursts = 64;

    private readonly IGroundStationDirectory _stations;
    private readonly IAircraftTracker _tracker;
    private readonly ISettingsService _settings;
    private readonly ILogger _logger;
    private readonly HfdlAircraftIdentities _identities = new();
    private readonly AcarsReassembler _reassembler = new();
    private readonly SemaphoreSlim _decodeSlots = new(Math.Max(1, Environment.ProcessorCount - 1));
    private int _pending;
    private long _dropped;
    private long _lastDropLogTicks;

    public HfdlDecoderMode(IGroundStationDirectory stations, IAircraftTracker tracker, ISettingsService settings, ILogger<HfdlDecoderMode>? logger = null)
    {
        _stations = stations;
        _tracker = tracker;
        _settings = settings;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Formatter = new HfdlPduFormatter(
            id => stations.Find(id)?.Name.Split(',')[0],
            (id, i) => stations.Find(id)?.FrequenciesKhz is { } f && i < f.Count ? f[i] : null);
    }

    public string Id => ModeId;

    public string DisplayName => "HFDL";

    public ModeCategory Category => ModeCategory.Aviation;

    public string Description => "HF Data Link (ARINC 635): aircraft ACARS, positions and ground-station squitters, 300–1800 bps PSK.";

    public ChannelSpec Channel { get; } = new(ChannelExtractor.HfdlCarrierOffsetHz, ChannelExtractor.PassbandHalfWidthHz, ChannelExtractor.TargetOutputRate);

    /// <summary>Turns PDUs into text, naming ground stations from the directory.</summary>
    public HfdlPduFormatter Formatter { get; }

    public IReadOnlyList<double> AutoChannelFrequencies =>
        _settings.Current.Hfdl.Enabled ? [.. _stations.AllFrequenciesKhz.Select(k => k * 1e3)] : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on a thread-pool thread for every burst that synced (decoded or not).</summary>
    public event EventHandler<HfdlReception>? BurstDecoded;

    /// <summary>Bursts queued or being demodulated now.</summary>
    public int PendingBursts => Volatile.Read(ref _pending);

    /// <summary>Bursts dropped because demodulation fell too far behind.</summary>
    public long DroppedBursts => Interlocked.Read(ref _dropped);

    /// <summary>Call after changing the HFDL settings (enabled, ground-station table).</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new HfdlChannelDecoder(this, context);

    /// <summary>Queues a burst for demodulation; returns false when it was dropped (too far behind).</summary>
    internal bool Enqueue(HfdlChannelDecoder channel, DateTimeOffset time, HfdlPreambleBurst burst)
    {
        if (Interlocked.Increment(ref _pending) > MaxPendingBursts)
        {
            Interlocked.Decrement(ref _pending);
            Dropped();
            return false;
        }

        _ = Task.Run(async () =>
        {
            await _decodeSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                Demodulate(channel, time, burst);
            }
            finally
            {
                _decodeSlots.Release();
                Interlocked.Decrement(ref _pending);
            }
        });
        return true;
    }

    /// <summary>Demodulates, parses and reports one burst. Runs on the thread pool.</summary>
    internal HfdlReception? Demodulate(HfdlChannelDecoder channel, DateTimeOffset time, HfdlPreambleBurst burst)
    {
        var context = channel.Context;
        var khz = context.FrequencyHz / 1e3;
        try
        {
            var result = new HfdlBurstDecoder { IsKnownGroundStation = id => _stations.Find(id) is not null }.Decode(burst);
            if (!result.Synced)
            {
                _logger.LogDebug("HFDL {Khz} kHz prekey ({Offset:+0.0;-0.0} Hz, score {Score:0} dB): {Failure}",
                    khz, burst.FrequencyOffsetHz, burst.Score, result.Failure);
                return null;
            }

            HfdlPdu? pdu = null;
            IReadOnlyList<string> aircraft = [];
            if (result.Decoded)
            {
                pdu = HfdlPduParser.Parse(result.Frame!);
                if (pdu is not null)
                {
                    pdu = _reassembler.Apply(pdu, time);
                    aircraft = context.IsProbe ? [] : Track(khz, time, pdu); // a trial decode changes nothing
                }
            }

            var reception = new HfdlReception(time, khz, context.Source, result, burst.Score,
                result.Mode?.Duration ?? burst.Burst.ActiveDuration, pdu, aircraft);
            channel.Count(result);
            if (result.Decoded)
            {
                context.Emit(ToMessage(reception));
            }

            if (!context.IsProbe)
            {
                BurstDecoded?.Invoke(this, reception);
            }

            return reception;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HFDL burst at {Khz} kHz could not be demodulated", khz);
            return null;
        }
    }

    /// <summary>The message list's view of a decoded burst: summary, fields, and full details with the octets as raw.</summary>
    public DecodedMessage ToMessage(HfdlReception r)
    {
        var result = r.Result;
        var frame = result.Frame;
        var pdu = r.Pdu;
        var summary = pdu is not null ? Formatter.Summary(pdu)
            : frame is null ? result.Failure ?? ""
            : $"{(frame.Valid ? "Frame not understood" : "CRC failed")}: {Convert.ToHexString(frame.Octets, 0, Math.Min(frame.Octets.Length, 24))}…";

        var fields = new List<KeyValuePair<string, string>>
        {
            new("Station", StationName(r, pdu)),
            new("Kind", Kind(frame, pdu)),
        };
        if (r.Aircraft.Count > 0)
        {
            fields.Add(new("Aircraft", string.Join(", ", r.Aircraft.Distinct())));
        }

        if (result.Mode is { } mode)
        {
            fields.Add(new("Mode", $"{mode.BitRate} bps, {(mode.LongInterleaver ? "long" : "short")} interleaver"));
        }

        fields.Add(new("Offset", result.FrequencyOffsetHz.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " Hz"));
        if (double.IsFinite(result.ClockPpm))
        {
            fields.Add(new("Clock", result.ClockPpm.ToString("+0;-0", CultureInfo.InvariantCulture) + " ppm"));
        }

        fields.Add(new("Burst", r.Duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s"));

        var raw = new StringBuilder();
        raw.AppendLine(pdu is not null ? Formatter.Details(pdu) : summary);
        if (frame is not null)
        {
            raw.AppendLine().AppendLine(Hex(frame.Octets));
        }

        return new DecodedMessage(ModeId, r.Time, r.FrequencyKhz * 1e3, r.Source, summary, fields, raw.ToString().TrimEnd(),
            double.IsFinite(result.SnrDb) ? result.SnrDb : null);
    }

    private string StationName(HfdlReception r, HfdlPdu? pdu)
    {
        var id = pdu switch
        {
            HfdlSquitter sq => sq.GroundStationId,
            HfdlMpdu m => m.GroundStationId,
            _ => (int?)null,
        };
        return id is { } gs
            ? _stations.Find(gs)?.Name.Split(',')[0] ?? $"GS {gs}"
            : string.Join(", ", _stations.StationsOn(r.FrequencyKhz).Select(s => s.Name.Split(',')[0]));
    }

    private static string Kind(HfdlFrame? frame, HfdlPdu? pdu) => (frame, pdu) switch
    {
        (null, _) => "—",
        (_, HfdlSquitter) or ({ Kind: HfdlFrameKind.Spdu }, _) => "Squitter",
        ({ Downlink: true }, _) => "Downlink",
        ({ Downlink: false }, _) => "Uplink",
        _ => "MPDU",
    };

    /// <summary>Octets 16 per line, trailing zero fill trimmed.</summary>
    private static string Hex(byte[] octets)
    {
        var end = octets.Length;
        while (end > 0 && octets[end - 1] == 0)
        {
            end--;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < end; i += 16)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{i:X4}  ").AppendLine(Convert.ToHexString(octets, i, Math.Min(16, end - i)));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Learns aircraft identities from the PDU and passes what is known to the tracker.</summary>
    private List<string> Track(double khz, DateTimeOffset time, HfdlPdu pdu)
    {
        var names = new List<string>();
        foreach (var update in _identities.Learn(khz, pdu, time))
        {
            if (update.PreviousKey is { } previous)
            {
                _tracker.Merge(previous, update.Key);
            }

            _tracker.Update(new AircraftState(
                update.Key,
                time,
                update.Registration,
                update.Flight,
                update.Position is { } p ? new GeoPosition(p.Latitude, p.Longitude) : null,
                update.GroundStationId));
            names.Add(update.DisplayName);
        }

        return names;
    }

    /// <summary>Demodulation is too far behind: count the burst as dropped, and say so at most every 10 s.</summary>
    private void Dropped()
    {
        var dropped = Interlocked.Increment(ref _dropped);
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastDropLogTicks);
        if ((last == 0 || now - last >= 10_000) && Interlocked.CompareExchange(ref _lastDropLogTicks, now, last) == last)
        {
            _logger.LogWarning("HFDL demodulation is falling behind: {Dropped} burst(s) dropped so far", dropped);
        }
    }
}

/// <summary>
/// One HFDL channel: finds bursts by their prekey tone and hands each to the mode for demodulation.
/// Times bursts by counting samples from the first block of each run.
/// </summary>
internal sealed class HfdlChannelDecoder(HfdlDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    private HfdlPreambleDetector _detector = new(context.SampleRate);
    private DateTimeOffset? _origin;
    private long _found;
    private long _decoded;
    private double _lastSnr = double.NaN;

    public ChannelContext Context { get; } = context;

    public ChannelDecoderStats Stats => new(
        double.IsFinite(Volatile.Read(ref _lastSnr)) ? Volatile.Read(ref _lastSnr) : null,
        false,
        Interlocked.Read(ref _found),
        Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        Dispatch(_detector.Process(iq));
    }

    public void Flush()
    {
        if (_origin is null)
        {
            return;
        }

        Dispatch(_detector.Flush());

        // A fresh detector counts samples from the next run's first block.
        _detector = new HfdlPreambleDetector(Context.SampleRate);
        _origin = null;
    }

    private void Dispatch(IReadOnlyList<HfdlPreambleBurst> bursts)
    {
        foreach (var burst in bursts)
        {
            Interlocked.Increment(ref _found);
            var time = _origin!.Value + burst.Burst.Start + burst.PrekeyAt;
            if (Context.IsProbe)
            {
                // A trial decode must have its answer before it returns: no thread pool.
                mode.Demodulate(this, time, burst);
            }
            else
            {
                mode.Enqueue(this, time, burst);
            }
        }
    }

    /// <summary>Counts a demodulated burst. Called from the thread pool.</summary>
    internal void Count(HfdlBurstResult result)
    {
        if (result.Decoded)
        {
            Interlocked.Increment(ref _decoded);
            if (double.IsFinite(result.SnrDb))
            {
                Volatile.Write(ref _lastSnr, result.SnrDb);
            }
        }
    }

    public void Dispose()
    {
    }
}
