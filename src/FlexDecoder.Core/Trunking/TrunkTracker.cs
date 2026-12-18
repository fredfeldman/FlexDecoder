namespace FlexDecoder.Core.Trunking;

/// <summary>
/// A mode that follows trunked radio control channels (DMR Tier III now; P25 and NXDN could
/// follow) and feeds what it learns into a shared <see cref="TrunkTracker"/>.
/// </summary>
public interface ITrunkingMode
{
    /// <summary>Protocol name as shown, e.g. "DMR Tier III".</summary>
    string TrunkProtocol { get; }

    TrunkTracker Tracker { get; }
}

/// <summary>A trunked system: one network of one protocol, seen on one or more control channels.</summary>
public sealed record TrunkSystem(
    string Protocol,
    string SystemId,
    string Description,
    double ControlFrequencyHz,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    int Calls,
    int Talkgroups,
    int KnownChannels);

/// <summary>A talkgroup (or, for private calls, a called radio) seen in grants or on traffic channels.</summary>
public sealed record TrunkTalkgroup(
    string Protocol,
    string SystemId,
    int Id,
    bool Group,
    int Calls,
    int? LastSource,
    DateTimeOffset LastSeen);

/// <summary>A call granted on a trunked system, and what its traffic channel showed if it was followed.</summary>
public sealed record TrunkCall(
    long Id,
    string Protocol,
    string SystemId,
    int Target,
    bool Group,
    int Source,
    string Service,
    string Channel,
    double? FrequencyHz,
    int? Slot,
    DateTimeOffset Start,
    DateTimeOffset LastHeard,
    bool Emergency,
    bool Encrypted,
    bool Followed,
    string? TalkerAlias);

/// <summary>A channel grant as a control channel sent it.</summary>
/// <param name="Channel">The channel as the protocol names it, e.g. "LPCN 12 slot 2".</param>
/// <param name="FrequencyHz">Downlink frequency of the traffic channel, when known (broadcast, or from the user's channel plan).</param>
/// <param name="Service">"Voice", "Data", …</param>
public sealed record TrunkGrant(
    string Protocol,
    string SystemId,
    int Target,
    bool Group,
    int Source,
    string Service,
    string Channel,
    double? FrequencyHz,
    int? Slot,
    bool Emergency,
    bool Encrypted,
    DateTimeOffset Time);

/// <summary>
/// Protocol-neutral picture of trunked radio systems: systems and their control channels,
/// talkgroups, recent calls and the traffic channels in use now. Control channel decoders call
/// <see cref="ControlChannel"/>, <see cref="Grant"/>, <see cref="ChannelCleared"/>; decoders on
/// traffic channels call <see cref="TrafficActivity"/>. A followed traffic channel stays open while
/// grants or traffic keep coming, for at most <see cref="HoldSeconds"/> after the last. Thread-safe.
/// </summary>
public sealed class TrunkTracker
{
    /// <summary>A traffic channel with no grant or traffic for this long is closed.</summary>
    public const double HoldSeconds = 3;

    /// <summary>A grant for the same call within this time is the same call (control channels repeat grants).</summary>
    public const double SameCallSeconds = 5;

    public const int MaxCalls = 500;

    private readonly Lock _lock = new();
    private readonly Dictionary<(string, string), SystemState> _systems = [];
    private readonly Dictionary<(string, string, int, bool), TrunkTalkgroup> _talkgroups = [];
    private readonly LinkedList<TrunkCall> _calls = new();
    private readonly Dictionary<double, Active> _active = [];
    private long _nextCall = 1;
    private double[] _activeSet = [];

    private sealed class SystemState
    {
        public required string Protocol;
        public required string SystemId;
        public string Description = "";
        public double ControlHz;
        public DateTimeOffset First;
        public DateTimeOffset Last;
        public int Calls;
        public readonly HashSet<string> Channels = [];
    }

    private sealed class Active
    {
        public DateTimeOffset Until;
        public readonly Dictionary<int, long> CallBySlot = [];
    }

    /// <summary>Systems, talkgroups or calls changed.</summary>
    public event EventHandler? Changed;

    /// <summary>The set of traffic channel frequencies to follow changed.</summary>
    public event EventHandler? TrafficChannelsChanged;

    /// <summary>A call was granted (new, not a repeated grant).</summary>
    public event EventHandler<TrunkCall>? CallGranted;

    public IReadOnlyList<TrunkSystem> Systems
    {
        get
        {
            lock (_lock)
            {
                return [.. _systems.Values.Select(s => new TrunkSystem(
                    s.Protocol, s.SystemId, s.Description, s.ControlHz, s.First, s.Last, s.Calls,
                    _talkgroups.Values.Count(t => t.Protocol == s.Protocol && t.SystemId == s.SystemId),
                    s.Channels.Count)).OrderBy(s => s.Protocol).ThenBy(s => s.SystemId)];
            }
        }
    }

    public IReadOnlyList<TrunkTalkgroup> Talkgroups
    {
        get
        {
            lock (_lock)
            {
                return [.. _talkgroups.Values.OrderByDescending(t => t.LastSeen)];
            }
        }
    }

    /// <summary>Recent calls, newest first.</summary>
    public IReadOnlyList<TrunkCall> Calls
    {
        get
        {
            lock (_lock)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Downlink frequencies of the traffic channels in use now, Hz.</summary>
    public IReadOnlyList<double> TrafficFrequencies
    {
        get
        {
            lock (_lock)
            {
                return _activeSet;
            }
        }
    }

    /// <summary>A control channel was heard, with the identity of its system.</summary>
    public void ControlChannel(string protocol, string systemId, string description, double frequencyHz, DateTimeOffset time)
    {
        lock (_lock)
        {
            var s = System(protocol, systemId, time);
            s.Description = description;
            s.ControlHz = frequencyHz;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A system said which frequency one of its channels uses.</summary>
    public void ChannelKnown(string protocol, string systemId, string channel, DateTimeOffset time)
    {
        bool added;
        lock (_lock)
        {
            added = System(protocol, systemId, time).Channels.Add(channel);
        }

        if (added)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Grant(TrunkGrant g)
    {
        TrunkCall? fresh = null;
        bool channels;
        lock (_lock)
        {
            var s = System(g.Protocol, g.SystemId, g.Time);
            var existing = _calls.FirstOrDefault(c =>
                c.Protocol == g.Protocol && c.SystemId == g.SystemId && c.Target == g.Target && c.Group == g.Group
                && c.Source == g.Source && c.Channel == g.Channel && (g.Time - c.LastHeard).TotalSeconds < SameCallSeconds);
            TrunkCall call;
            if (existing is not null)
            {
                call = existing with
                {
                    LastHeard = g.Time > existing.LastHeard ? g.Time : existing.LastHeard,
                    Emergency = existing.Emergency || g.Emergency,
                    Encrypted = existing.Encrypted || g.Encrypted,
                };
                Replace(existing, call);
            }
            else
            {
                call = new TrunkCall(
                    _nextCall++, g.Protocol, g.SystemId, g.Target, g.Group, g.Source, g.Service, g.Channel,
                    g.FrequencyHz, g.Slot, g.Time, g.Time, g.Emergency, g.Encrypted, Followed: false, TalkerAlias: null);
                _calls.AddFirst(call);
                while (_calls.Count > MaxCalls)
                {
                    _calls.RemoveLast();
                }

                s.Calls++;
                var key = (g.Protocol, g.SystemId, g.Target, g.Group);
                _talkgroups.TryGetValue(key, out var tg);
                _talkgroups[key] = new TrunkTalkgroup(g.Protocol, g.SystemId, g.Target, g.Group, (tg?.Calls ?? 0) + 1, g.Source, g.Time);
                fresh = call;
            }

            channels = false;
            if (g.FrequencyHz is { } hz)
            {
                if (!_active.TryGetValue(hz, out var a))
                {
                    a = new Active();
                    _active[hz] = a;
                    channels = true;
                }

                var until = g.Time + TimeSpan.FromSeconds(HoldSeconds);
                if (until > a.Until)
                {
                    a.Until = until;
                }

                a.CallBySlot[g.Slot ?? 0] = call.Id;
            }

            channels |= ExpireLocked(g.Time);
        }

        if (fresh is not null)
        {
            CallGranted?.Invoke(this, fresh);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        if (channels)
        {
            TrafficChannelsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Traffic heard on a followed channel: keeps it open and, when it belongs to a granted call,
    /// adds what it showed. Returns the call, or null when the frequency is not a followed channel.
    /// </summary>
    public TrunkCall? TrafficActivity(double frequencyHz, int? slot, DateTimeOffset time, int? source = null, bool encrypted = false, string? talkerAlias = null)
    {
        TrunkCall? result = null;
        lock (_lock)
        {
            if (!_active.TryGetValue(frequencyHz, out var a))
            {
                return null;
            }

            var until = time + TimeSpan.FromSeconds(HoldSeconds);
            if (until > a.Until)
            {
                a.Until = until;
            }

            if ((slot is { } sl && a.CallBySlot.TryGetValue(sl, out var id)) || a.CallBySlot.TryGetValue(0, out id))
            {
                var call = _calls.FirstOrDefault(c => c.Id == id);
                if (call is not null)
                {
                    result = call with
                    {
                        Followed = true,
                        LastHeard = time > call.LastHeard ? time : call.LastHeard,
                        Encrypted = call.Encrypted || encrypted,
                        TalkerAlias = talkerAlias ?? call.TalkerAlias,
                        Source = call.Source == 0 && source is { } s ? s : call.Source,
                    };
                    Replace(call, result);
                }
            }
        }

        if (result is not null)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    /// <summary>The system sent a traffic channel's users back to the control channel.</summary>
    public void ChannelCleared(double frequencyHz, int? slot, DateTimeOffset time)
    {
        var channels = false;
        lock (_lock)
        {
            if (_active.TryGetValue(frequencyHz, out var a))
            {
                a.CallBySlot.Remove(slot ?? 0);
                if (a.CallBySlot.Count == 0)
                {
                    _active.Remove(frequencyHz);
                    channels = true;
                }
            }

            channels |= ExpireLocked(time);
            if (channels)
            {
                _activeSet = [.. _active.Keys.Order()];
            }
        }

        if (channels)
        {
            TrafficChannelsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Closes traffic channels quiet for <see cref="HoldSeconds"/>; call as time passes.</summary>
    public void Expire(DateTimeOffset now)
    {
        bool channels;
        lock (_lock)
        {
            channels = ExpireLocked(now);
        }

        if (channels)
        {
            TrafficChannelsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _systems.Clear();
            _talkgroups.Clear();
            _calls.Clear();
            _active.Clear();
            _activeSet = [];
        }

        Changed?.Invoke(this, EventArgs.Empty);
        TrafficChannelsChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool ExpireLocked(DateTimeOffset now)
    {
        foreach (var hz in _active.Where(kv => kv.Value.Until < now).Select(kv => kv.Key).ToList())
        {
            _active.Remove(hz);
        }

        var set = _active.Keys.Order().ToArray();
        if (set.SequenceEqual(_activeSet))
        {
            return false;
        }

        _activeSet = set;
        return true;
    }

    private SystemState System(string protocol, string systemId, DateTimeOffset time)
    {
        if (!_systems.TryGetValue((protocol, systemId), out var s))
        {
            s = new SystemState { Protocol = protocol, SystemId = systemId, First = time, Last = time };
            _systems[(protocol, systemId)] = s;
        }

        if (time > s.Last)
        {
            s.Last = time;
        }

        return s;
    }

    private void Replace(TrunkCall old, TrunkCall now)
    {
        var node = _calls.Find(old);
        if (node is not null)
        {
            node.Value = now;
        }
    }
}
