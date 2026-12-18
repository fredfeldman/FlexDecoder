using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Trunking;
using FlexDecoder.Modes.Dmr;

namespace FlexDecoder.ViewModels;

/// <summary>A trunked system in the list.</summary>
public sealed record TrunkSystemRow(TrunkSystem System)
{
    public string Protocol => System.Protocol;

    public string SystemId => System.SystemId;

    public string Description => System.Description;

    public string ControlText => System.ControlFrequencyHz > 0 ? (System.ControlFrequencyHz / 1e6).ToString("0.00000", CultureInfo.InvariantCulture) : "";

    public string LastSeenText => System.LastSeen.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public int Calls => System.Calls;

    public int Talkgroups => System.Talkgroups;

    public int KnownChannels => System.KnownChannels;
}

/// <summary>A talkgroup (or called radio) in the list.</summary>
public sealed record TrunkTalkgroupRow(TrunkTalkgroup Talkgroup)
{
    public string SystemText => $"{Talkgroup.Protocol} {Talkgroup.SystemId}";

    public string IdText => (Talkgroup.Group ? "TG " : "Radio ") + Talkgroup.Id.ToString(CultureInfo.InvariantCulture);

    public int Calls => Talkgroup.Calls;

    public string LastSourceText => Talkgroup.LastSource?.ToString(CultureInfo.InvariantCulture) ?? "";

    public DateTimeOffset LastSeen => Talkgroup.LastSeen;

    public string LastSeenText => Talkgroup.LastSeen.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}

/// <summary>A granted call in the list.</summary>
public sealed record TrunkCallRow(TrunkCall Call)
{
    public string TimeText => Call.Start.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string SystemText => $"{Call.Protocol} {Call.SystemId}";

    public string TargetText => (Call.Group ? "TG " : "Radio ") + Call.Target.ToString(CultureInfo.InvariantCulture);

    public string SourceText => Call.Source.ToString(CultureInfo.InvariantCulture) + (Call.TalkerAlias is { Length: > 0 } a ? $" \"{a}\"" : "");

    public string Service => Call.Service;

    public string ChannelText => Call.Channel + (Call.FrequencyHz is { } hz ? $" ({(hz / 1e6).ToString("0.00000", CultureInfo.InvariantCulture)} MHz)" : "");

    public string DurationText => Math.Max(0, (Call.LastHeard - Call.Start).TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + " s";

    public string FlagsText => string.Join(", ", new[]
    {
        Call.Emergency ? "EMERGENCY" : null,
        Call.Encrypted ? "encrypted" : null,
        Call.Followed ? "followed" : Call.FrequencyHz is null ? "frequency unknown" : null,
    }.Where(s => s is not null));
}

/// <summary>A DMR call or data heard on any channel, trunked or not.</summary>
public sealed record DmrActivityRow(DmrReception Reception)
{
    public string Summary => Reception.Message.Summary;

    public string TimeText => Reception.Time.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string FrequencyText => (Reception.FrequencyHz / 1e6).ToString("0.00000", CultureInfo.InvariantCulture);

    public string SlotText => Reception.Activity.Slot?.ToString(CultureInfo.InvariantCulture) ?? "";

    public string Kind => Reception.Activity.Type;

    public string FromText => Reception.Activity.Source is { } s ? Dmr.Address(s) : "";

    public string ToText => Reception.Activity.Destination is { } d ? (Reception.Activity.Group == true ? "TG " : "") + Dmr.Address(d) : "";
}

/// <summary>
/// Trunked radio activity: the systems, talkgroups and calls the <see cref="TrunkTracker"/>
/// gathers from control channels (DMR Tier III now), and every DMR call and data seen.
/// </summary>
public sealed partial class TrunkingViewModel : ObservableObject
{
    public const int MaxRows = 1000;

    private readonly TrunkTracker _tracker;
    private readonly ISettingsService _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private bool _dirty = true;

    public TrunkingViewModel(TrunkTracker tracker, DmrDecoderMode dmr, ISettingsService settings)
    {
        _tracker = tracker;
        _settings = settings;
        _dispatcher = Dispatcher.CurrentDispatcher;
        tracker.Changed += (_, _) => _dirty = true;
        tracker.TrafficChannelsChanged += (_, _) => _dirty = true;
        dmr.ActivityDecoded += (_, r) =>
        {
            if (r.Activity.Kind is not (DmrActivityKind.VoiceCall or DmrActivityKind.Data))
            {
                return;
            }

            var row = new DmrActivityRow(r);
            _dispatcher.InvokeAsync(() =>
            {
                Activity.Insert(0, row);
                while (Activity.Count > MaxRows)
                {
                    Activity.RemoveAt(Activity.Count - 1);
                }

                OnPropertyChanged(nameof(ActivityHeader));
            });
        };

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), _dispatcher);
        _timer.Start();
        Refresh();
    }

    public ObservableCollection<TrunkSystemRow> Systems { get; } = [];

    public ObservableCollection<TrunkTalkgroupRow> Talkgroups { get; } = [];

    public ObservableCollection<TrunkCallRow> Calls { get; } = [];

    public ObservableCollection<DmrActivityRow> Activity { get; } = [];

    public string SystemsHeader => $"Systems ({Systems.Count})";

    public string TalkgroupsHeader => $"Talkgroups ({Talkgroups.Count})";

    public string CallsHeader => $"Calls ({Calls.Count})";

    public string ActivityHeader => $"DMR activity ({Activity.Count})";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private TrunkCallRow? _selectedCall;

    public bool IsEmpty => Systems.Count == 0;

    public string EmptyText => _settings.Current.Dmr.Enabled
        ? "No trunked system heard yet. Add a DMR Tier III control channel to the frequency list as a DMR bookmark and start a stream that covers it."
        : "DMR is off. Switch it on in Settings, then add your control channels to the frequency list as DMR bookmarks.";

    [RelayCommand]
    private void Clear()
    {
        _tracker.Clear();
        Activity.Clear();
        OnPropertyChanged(nameof(ActivityHeader));
        Refresh();
    }

    private void Refresh()
    {
        if (!_dirty)
        {
            return;
        }

        _dirty = false;
        Replace(Systems, _tracker.Systems.Select(s => new TrunkSystemRow(s)));
        Replace(Talkgroups, _tracker.Talkgroups.Select(t => new TrunkTalkgroupRow(t)));
        var selected = SelectedCall?.Call.Id;
        Replace(Calls, _tracker.Calls.Select(c => new TrunkCallRow(c)));
        SelectedCall = Calls.FirstOrDefault(c => c.Call.Id == selected);

        var following = _tracker.TrafficFrequencies;
        Status = _settings.Current.Dmr.Enabled
            ? $"{Systems.Count} system{(Systems.Count == 1 ? "" : "s")}, {Talkgroups.Count} talkgroup{(Talkgroups.Count == 1 ? "" : "s")}, {Calls.Count} call{(Calls.Count == 1 ? "" : "s")}"
              + (following.Count > 0
                  ? $"; following {string.Join(", ", following.Select(f => (f / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)))} MHz"
                  : _settings.Current.Dmr.FollowTrafficChannels ? "" : "; not following traffic channels")
              + ". Voice is never decoded; encrypted calls are only flagged."
            : "DMR decoding is off (Settings).";
        OnPropertyChanged(nameof(SystemsHeader));
        OnPropertyChanged(nameof(TalkgroupsHeader));
        OnPropertyChanged(nameof(CallsHeader));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var list = items.Take(MaxRows).ToList();
        if (list.SequenceEqual(target))
        {
            return;
        }

        target.Clear();
        foreach (var item in list)
        {
            target.Add(item);
        }
    }
}
