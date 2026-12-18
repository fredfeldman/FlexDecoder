using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Identify;

namespace FlexDecoder.ViewModels;

/// <summary>One tracked signal in the list.</summary>
public sealed class TrackedSignalRow(TrackedSignal track)
{
    public TrackedSignal Track { get; } = track;

    public string Id => Track.Id;

    public string Name => Track.Name;

    public string StatusText => Track.Status.ToString();

    public string FrequencyText => string.Join(", ", Track.Rule.FrequenciesKhz.Select(k => k.ToString("0.0", CultureInfo.InvariantCulture)));

    public string FormatText => TrackedSignalsViewModel.Summary(Track.Format);

    public string HearingsText => Track.Hearings.ToString("N0", CultureInfo.InvariantCulture);

    public string LastHeardText => Track.LastHeard.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>One hearing of the selected track.</summary>
public sealed class SightingRow(Sighting sighting)
{
    public string TimeText { get; } = sighting.Time.UtcDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string FrequencyText { get; } = (sighting.FrequencyHz / 1e3).ToString("0.000", CultureInfo.InvariantCulture);

    public string WidthText { get; } = $"{sighting.BandwidthHz:0}";

    public string SnrText { get; } = $"{sighting.SnrDb:0}";

    public string MatchText { get; } = $"{sighting.Match:P0}";

    public string Measured { get; } = TrackedSignalsViewModel.Summary(TrackFormat.FromFeatures(sighting.Features, "", ""));

    public string TakenFor { get; } = sighting.TakenFor ?? "";

    public string Source { get; } = sighting.Source;
}

/// <summary>
/// Signals the identifier could not name, followed over time: each with its format (what it
/// looks like, scored like a signature), its rule (which hearings count as it) and notes.
/// </summary>
public sealed partial class TrackedSignalsViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions ExportOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly SignalTracker _tracker;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public TrackedSignalsViewModel(SignalTracker tracker)
    {
        _tracker = tracker;
        tracker.Changed += (_, _) => _dispatcher.InvokeAsync(Refresh);
        Refresh();
    }

    public ObservableCollection<TrackedSignalRow> Tracks { get; } = [];

    public ObservableCollection<SightingRow> Sightings { get; } = [];

    /// <summary>The other tracks, to merge the selected one into.</summary>
    public ObservableCollection<TrackedSignalRow> MergeTargets { get; } = [];

    public IReadOnlyList<TrackStatus> Statuses { get; } = Enum.GetValues<TrackStatus>();

    public IReadOnlyList<Modulation> Modulations { get; } = Enum.GetValues<Modulation>();

    public IReadOnlyList<SignalTiming> Timings { get; } = Enum.GetValues<SignalTiming>();

    public IReadOnlyList<ModeCategory> Categories { get; } = Enum.GetValues<ModeCategory>();

    [ObservableProperty]
    private bool _showDismissed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RevertCommand), nameof(RefineCommand), nameof(DeleteCommand), nameof(MergeCommand), nameof(CopySignatureCommand))]
    private TrackedSignalRow? _selectedTrack;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MergeCommand))]
    private TrackedSignalRow? _mergeTarget;

    [ObservableProperty]
    private string _status = "Signals the identifier cannot name are tracked here: each hearing on the same frequency that fits the same format is counted against it.";

    [ObservableProperty]
    private string _byHourText = "";

    [ObservableProperty]
    private string _summaryText = "";

    // The editor: the selected track's fields as typed.
    [ObservableProperty]
    private string _editName = "";

    [ObservableProperty]
    private TrackStatus _editStatus;

    [ObservableProperty]
    private ModeCategory _editCategory;

    [ObservableProperty]
    private string _editNotes = "";

    [ObservableProperty]
    private Modulation _editModulation;

    [ObservableProperty]
    private string _editBandwidth = "";

    [ObservableProperty]
    private string _editSymbolRates = "";

    [ObservableProperty]
    private string _editShift = "";

    [ObservableProperty]
    private string _editTones = "";

    [ObservableProperty]
    private string _editToneSpacing = "";

    [ObservableProperty]
    private string _editPskOrder = "";

    [ObservableProperty]
    private SignalTiming _editTiming;

    [ObservableProperty]
    private string _editBurstSeconds = "";

    [ObservableProperty]
    private string _editRepeatMs = "";

    [ObservableProperty]
    private string _editFormatNotes = "";

    [ObservableProperty]
    private string _editFrequencies = "";

    [ObservableProperty]
    private string _editTolerance = "";

    [ObservableProperty]
    private string _editMinMatch = "";

    [ObservableProperty]
    private string _editHours = "";

    public bool HasSelection => SelectedTrack is not null;

    public bool HasNoTracks => Tracks.Count == 0;

    partial void OnShowDismissedChanged(bool value) => Refresh();

    partial void OnSelectedTrackChanged(TrackedSignalRow? oldValue, TrackedSignalRow? newValue)
    {
        // Rows are rebuilt on every hearing: reload the editor only for another track.
        if (oldValue?.Id != newValue?.Id)
        {
            LoadEditor();
        }

        ShowHearings();
    }

    /// <summary>Shows a track (from the identifier's "Track this signal").</summary>
    public void Select(string id)
    {
        if (_tracker.Find(id) is { Status: TrackStatus.Dismissed })
        {
            ShowDismissed = true;
        }

        Refresh();
        SelectedTrack = Tracks.FirstOrDefault(t => t.Id == id);
    }

    private void Refresh()
    {
        var selected = SelectedTrack?.Id;
        var all = _tracker.All;
        Tracks.Clear();
        foreach (var t in all.Where(t => ShowDismissed || t.Status != TrackStatus.Dismissed))
        {
            Tracks.Add(new TrackedSignalRow(t));
        }

        SummaryText = $"{all.Count(t => t.Status == TrackStatus.Open)} open, {all.Count(t => t.Status == TrackStatus.Identified)} identified, "
            + $"{all.Count(t => t.Status == TrackStatus.Dismissed)} dismissed.";
        OnPropertyChanged(nameof(HasNoTracks));
        SelectedTrack = Tracks.FirstOrDefault(t => t.Id == selected);
    }

    private void ShowHearings()
    {
        Sightings.Clear();
        MergeTargets.Clear();
        if (SelectedTrack?.Track is not { } track)
        {
            ByHourText = "";
            return;
        }

        foreach (var s in track.Sightings.Reverse())
        {
            Sightings.Add(new SightingRow(s));
        }

        foreach (var t in _tracker.All.Where(t => t.Id != track.Id))
        {
            MergeTargets.Add(new TrackedSignalRow(t));
        }

        var hours = track.ByHour();
        ByHourText = "UTC  00 . . . . . 06 . . . . . 12 . . . . . 18 . . . . .\n     "
            + string.Concat(hours.Select(h => h == 0 ? " ·" : h < 10 ? $" {h}" : " +"))
            + $"\nHeard {track.Hearings:N0} times, first {track.FirstHeard.UtcDateTime:yyyy-MM-dd HH:mm}, last {track.LastHeard.UtcDateTime:yyyy-MM-dd HH:mm} UTC"
            + (track.Hearings > track.Sightings.Count ? $" (the last {track.Sightings.Count} kept)." : ".");
    }

    private void LoadEditor()
    {
        var t = SelectedTrack?.Track;
        var f = t?.Format;
        EditName = t?.Name ?? "";
        EditStatus = t?.Status ?? TrackStatus.Open;
        EditCategory = f?.Category ?? ModeCategory.Utility;
        EditNotes = t?.Notes ?? "";
        EditModulation = f?.Modulation ?? Modulation.Fsk;
        EditBandwidth = f is null ? "" : Range(f.BandwidthHz);
        EditSymbolRates = List(f?.SymbolRates);
        EditShift = List(f?.ShiftHz);
        EditTones = f?.Tones?.ToString(CultureInfo.InvariantCulture) ?? "";
        EditToneSpacing = Number(f?.ToneSpacingHz);
        EditPskOrder = f?.PskOrder is { } orders ? string.Join(", ", orders) : "";
        EditTiming = f?.Timing ?? SignalTiming.Any;
        EditBurstSeconds = f?.BurstSeconds is { } b ? Range(b) : "";
        EditRepeatMs = Number(f?.RepeatMs);
        EditFormatNotes = f?.Notes ?? "";
        EditFrequencies = List(t?.Rule.FrequenciesKhz);
        EditTolerance = Number(t?.Rule.ToleranceKhz);
        EditMinMatch = t is null ? "" : $"{t.Rule.MinMatch * 100:0}";
        EditHours = t?.Rule.HoursUtc is { Length: > 0 } h ? Hours(h) : "";
    }

    private bool CanEdit() => SelectedTrack is not null;

    /// <summary>Applies the editor to the selected track.</summary>
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Save()
    {
        if (SelectedTrack is not { } row)
        {
            return;
        }

        try
        {
            var frequencies = Numbers(EditFrequencies, "Frequencies");
            if (frequencies is not { Length: > 0 })
            {
                throw new FormatException("Give at least one frequency, in kHz.");
            }

            var bandwidth = ParseRange(EditBandwidth, "Bandwidth") ?? throw new FormatException("Give the bandwidth in Hz, e.g. 600–900.");
            var rule = new TrackingRule(
                frequencies,
                Positive(EditTolerance, "Tolerance") ?? 0.5,
                Math.Clamp((Positive(EditMinMatch, "Minimum match") ?? 60) / 100, 0, 1),
                ParseHours(EditHours));
            var name = string.IsNullOrWhiteSpace(EditName) ? row.Name : EditName.Trim();
            var updated = _tracker.Update(row.Id, t => t with
            {
                Name = name,
                Status = EditStatus,
                Notes = EditNotes.Trim(),
                Rule = rule,
                Format = t.Format with
                {
                    Category = EditCategory,
                    Modulation = EditModulation,
                    BandwidthHz = bandwidth,
                    SymbolRates = Numbers(EditSymbolRates, "Symbol rates"),
                    ShiftHz = Numbers(EditShift, "Shift"),
                    Tones = Positive(EditTones, "Tones") is { } tones ? (int)Math.Round(tones) : null,
                    ToneSpacingHz = Positive(EditToneSpacing, "Tone spacing"),
                    PskOrder = Numbers(EditPskOrder, "PSK order")?.Select(o => (int)o).ToArray(),
                    Timing = EditTiming,
                    BurstSeconds = ParseRange(EditBurstSeconds, "Burst length"),
                    RepeatMs = Positive(EditRepeatMs, "Repeat"),
                    Notes = string.IsNullOrWhiteSpace(EditFormatNotes) ? null : EditFormatNotes.Trim(),
                    FrequenciesKhz = frequencies,
                },
            });
            Status = updated is null ? "That track is gone." : $"Saved {updated.Name}.";
            LoadEditor();
        }
        catch (FormatException ex)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Revert() => LoadEditor();

    /// <summary>Rewrites the format from the kept hearings.</summary>
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Refine()
    {
        if (SelectedTrack is { } row && _tracker.Refine(row.Id) is { } t)
        {
            Status = $"Format of {t.Name} rewritten from its last {t.Sightings.Count} hearing{(t.Sightings.Count == 1 ? "" : "s")}: {Summary(t.Format)}.";
            LoadEditor();
        }
    }

    private bool CanMerge() => SelectedTrack is not null && MergeTarget is not null && MergeTarget.Id != SelectedTrack.Id;

    /// <summary>Folds the selected track into the merge target.</summary>
    [RelayCommand(CanExecute = nameof(CanMerge))]
    private void Merge()
    {
        if (SelectedTrack is not { } from || MergeTarget is not { } into)
        {
            return;
        }

        var answer = MessageBox.Show($"Merge {from.Name} into {into.Name}? Its hearings, frequencies and notes move over and {from.Name} is removed.",
            "Merge tracks", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        if (_tracker.Merge(from.Id, into.Id) is { } merged)
        {
            Status = $"{from.Name} merged into {merged.Name}.";
            Select(merged.Id);
            MergeTarget = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Delete()
    {
        if (SelectedTrack is not { } row)
        {
            return;
        }

        var answer = MessageBox.Show($"Delete {row.Name} and its {row.Track.Hearings:N0} hearings? Dismissing it keeps it out of the list but still recognises it.",
            "Delete track", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.OK && _tracker.Remove(row.Id))
        {
            Status = $"Deleted {row.Name}.";
        }
    }

    /// <summary>Copies the format as a signature for the identifier's signatures.json.</summary>
    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void CopySignature()
    {
        if (SelectedTrack?.Track is not { } t)
        {
            return;
        }

        var id = new string([.. t.Name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')]).Trim('-');
        var signature = t.Format with { Id = id.Length > 0 ? id : t.Id, Name = t.Name, ModeId = null, Notes = t.Format.Notes ?? t.Notes };
        Clipboard.SetText(JsonSerializer.Serialize(signature, ExportOptions));
        Status = $"{t.Name}'s format copied as a signature (JSON, as in signatures.json).";
    }

    /// <summary>A format in one line: "FSK, 600–900 Hz, 250 Bd, 500 Hz shift, bursts 0.2–0.4 s".</summary>
    public static string Summary(SignalSignature f)
    {
        var parts = new List<string> { f.Modulation.ToString().ToUpperInvariant(), $"{Range(f.BandwidthHz)} Hz" };
        if (f.SymbolRates is { Length: > 0 } rates)
        {
            parts.Add($"{List(rates)} Bd");
        }

        if (f.ShiftHz is { Length: > 0 } shift)
        {
            parts.Add($"{List(shift)} Hz shift");
        }

        if (f.Tones is { } tones)
        {
            parts.Add($"{tones} tones" + (f.ToneSpacingHz is { } sp ? $" {Number(sp)} Hz apart" : ""));
        }

        if (f.PskOrder is { Length: > 0 } orders)
        {
            parts.Add(string.Join("/", orders) + "-PSK");
        }

        if (f.Timing == SignalTiming.Bursty)
        {
            parts.Add(f.BurstSeconds is { } b ? $"bursts {Range(b)} s" : "bursty");
        }
        else if (f.Timing == SignalTiming.Continuous)
        {
            parts.Add("continuous");
        }

        if (f.RepeatMs is { } repeat)
        {
            parts.Add($"repeats every {Number(repeat)} ms");
        }

        return string.Join(", ", parts);
    }

    private static string Number(double? v) => v?.ToString("0.###", CultureInfo.InvariantCulture) ?? "";

    private static string List(double[]? values) => values is { Length: > 0 } ? string.Join(", ", values.Select(v => Number(v))) : "";

    private static string Range(ValueRange r) => r.Min == r.Max ? Number(r.Min) : $"{Number(r.Min)}–{Number(r.Max)}";

    /// <summary>Hours as runs: [11, 12, 13, 20] → "11-13, 20".</summary>
    private static string Hours(int[] hours)
    {
        var sorted = hours.Distinct().Order().ToList();
        var runs = new List<string>();
        for (var i = 0; i < sorted.Count;)
        {
            var j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1)
            {
                j++;
            }

            runs.Add(i == j ? $"{sorted[i]}" : $"{sorted[i]}-{sorted[j]}");
            i = j + 1;
        }

        return string.Join(", ", runs);
    }

    private static double? Positive(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0
            ? v
            : throw new FormatException($"{what}: \"{text}\" is not a number.");
    }

    private static double[]? Numbers(string text, string what)
    {
        var parts = text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : [.. parts.Select(p => Positive(p, what)!.Value)];
    }

    /// <summary>"600–900", "600-900" or one number.</summary>
    private static ValueRange? ParseRange(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Split(['–', '-', '—'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = parts.Select(p => Positive(p, what)!.Value).ToList();
        return values.Count switch
        {
            1 => new ValueRange(values[0], values[0]),
            2 when values[0] <= values[1] => new ValueRange(values[0], values[1]),
            _ => throw new FormatException($"{what}: give one number or a range, e.g. 600–900."),
        };
    }

    /// <summary>"11-13, 20" → [11, 12, 13, 20]; "22-2" wraps past midnight.</summary>
    private static int[]? ParseHours(string text)
    {
        var hours = new SortedSet<int>();
        foreach (var part in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split(['-', '–'], StringSplitOptions.TrimEntries);
            if (ends.Length is < 1 or > 2 || !ends.All(e => int.TryParse(e, CultureInfo.InvariantCulture, out var h) && h is >= 0 and <= 23))
            {
                throw new FormatException($"Hours: \"{part}\" is not a UTC hour (0–23) or a run of them (e.g. 11-13).");
            }

            var from = int.Parse(ends[0], CultureInfo.InvariantCulture);
            var to = int.Parse(ends[^1], CultureInfo.InvariantCulture);
            for (var h = from; ; h = (h + 1) % 24)
            {
                hours.Add(h);
                if (h == to)
                {
                    break;
                }
            }
        }

        return hours.Count is 0 or 24 ? null : [.. hours];
    }
}
