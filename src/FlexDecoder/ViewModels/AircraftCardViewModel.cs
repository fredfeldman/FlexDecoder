using CommunityToolkit.Mvvm.ComponentModel;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;

namespace FlexDecoder.ViewModels;

/// <summary>One aircraft card in the map's aircraft column.</summary>
public sealed class AircraftCardViewModel(string id) : ObservableObject
{
    private string _displayName = id;
    private string _subtitle = string.Empty;
    private string _groundStationText = string.Empty;
    private string _positionText = string.Empty;
    private bool _hasPosition;
    private DateTimeOffset _lastSeen;
    private string _lastHeardText = string.Empty;

    public string Id { get; } = id;

    public GeoPosition? Position { get; private set; }

    public string DisplayName { get => _displayName; private set => SetProperty(ref _displayName, value); }

    /// <summary>Registration and ICAO address, whichever are known besides the display name.</summary>
    public string Subtitle { get => _subtitle; private set => SetProperty(ref _subtitle, value); }

    public string GroundStationText { get => _groundStationText; private set => SetProperty(ref _groundStationText, value); }

    public string PositionText { get => _positionText; private set => SetProperty(ref _positionText, value); }

    public bool HasPosition { get => _hasPosition; private set => SetProperty(ref _hasPosition, value); }

    public DateTimeOffset LastSeen { get => _lastSeen; private set => SetProperty(ref _lastSeen, value); }

    public string LastHeardText { get => _lastHeardText; private set => SetProperty(ref _lastHeardText, value); }

    public void Update(AircraftState state, IGroundStationDirectory stations, DateTimeOffset now)
    {
        DisplayName = state.DisplayName;

        var extra = new List<string>(2);
        if (state.Registration is not null && state.Registration != state.DisplayName)
        {
            extra.Add(state.Registration);
        }

        if (state.Id != state.DisplayName)
        {
            extra.Add($"ICAO {state.Id}");
        }

        Subtitle = string.Join(" · ", extra);

        GroundStationText = state.GroundStationId is { } gs
            ? $"via {stations.Find(gs)?.Name.Split(',')[0] ?? $"GS {gs}"}"
            : "Ground station unknown";

        Position = state.Position;
        HasPosition = state.Position is not null;
        PositionText = state.Position?.ToString() ?? "No position yet";

        LastSeen = state.LastSeen;
        UpdateLastHeard(now);
    }

    public void UpdateLastHeard(DateTimeOffset now) => LastHeardText = FormatAge(now - LastSeen);

    public bool Matches(string filter) =>
        DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Subtitle.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Id.Contains(filter, StringComparison.OrdinalIgnoreCase);

    internal static string FormatAge(TimeSpan age) => age.TotalSeconds switch
    {
        < 10 => "just now",
        < 60 => $"{(int)age.TotalSeconds} s ago",
        < 3600 => $"{(int)age.TotalMinutes} min ago",
        _ => $"{(int)age.TotalHours} h {age.Minutes} min ago",
    };
}
