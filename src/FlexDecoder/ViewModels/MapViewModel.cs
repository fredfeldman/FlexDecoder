using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;

namespace FlexDecoder.ViewModels;

/// <summary>State of the map page's aircraft column: one card per tracked aircraft, newest first.</summary>
public sealed class MapViewModel : ObservableObject
{
    private readonly IGroundStationDirectory _stations;
    private readonly Dictionary<string, AircraftCardViewModel> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ListCollectionView _view;
    private string _filterText = string.Empty;
    private AircraftCardViewModel? _selectedAircraft;
    private string _header = "Aircraft";
    private bool _isListEmpty = true;
    private string _emptyText = "No aircraft heard yet";

    public MapViewModel(IGroundStationDirectory stations)
    {
        _stations = stations;

        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(Aircraft);
        _view.SortDescriptions.Add(new SortDescription(nameof(AircraftCardViewModel.LastSeen), ListSortDirection.Descending));
        _view.IsLiveSorting = true;
        _view.LiveSortingProperties.Add(nameof(AircraftCardViewModel.LastSeen));
        _view.Filter = o => _filterText.Length == 0 || ((AircraftCardViewModel)o).Matches(_filterText);
    }

    public ObservableCollection<AircraftCardViewModel> Aircraft { get; } = [];

    /// <summary>The sorted, filtered view the list binds to.</summary>
    public ICollectionView AircraftView => _view;

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value?.Trim() ?? string.Empty))
            {
                _view.Refresh();
                UpdateSummary();
            }
        }
    }

    public AircraftCardViewModel? SelectedAircraft
    {
        get => _selectedAircraft;
        set => SetProperty(ref _selectedAircraft, value);
    }

    public string Header { get => _header; private set => SetProperty(ref _header, value); }

    public bool IsListEmpty { get => _isListEmpty; private set => SetProperty(ref _isListEmpty, value); }

    public string EmptyText { get => _emptyText; private set => SetProperty(ref _emptyText, value); }

    /// <summary>Brings the cards in line with the tracker: updates in place, adds new, removes gone.</summary>
    public void Sync(IReadOnlyList<AircraftState> snapshot, DateTimeOffset now)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in snapshot)
        {
            seen.Add(state.Id);
            if (!_byId.TryGetValue(state.Id, out var card))
            {
                card = new AircraftCardViewModel(state.Id);
                _byId.Add(state.Id, card);
                card.Update(state, _stations, now);
                Aircraft.Add(card);
            }
            else
            {
                card.Update(state, _stations, now);
            }
        }

        foreach (var gone in _byId.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            var card = _byId[gone];
            _byId.Remove(gone);
            Aircraft.Remove(card);
            if (ReferenceEquals(card, SelectedAircraft))
            {
                SelectedAircraft = null;
            }
        }

        if (_filterText.Length > 0)
        {
            _view.Refresh();
        }

        UpdateSummary();
    }

    /// <summary>Refreshes the "x min ago" text on every card.</summary>
    public void Tick(DateTimeOffset now)
    {
        foreach (var card in Aircraft)
        {
            card.UpdateLastHeard(now);
        }
    }

    public void SelectById(string id) => SelectedAircraft = _byId.GetValueOrDefault(id);

    private void UpdateSummary()
    {
        var shown = _view.Count;
        Header = _filterText.Length == 0 ? $"Aircraft ({Aircraft.Count})" : $"Aircraft ({shown} of {Aircraft.Count})";
        IsListEmpty = shown == 0;
        EmptyText = Aircraft.Count == 0 ? "No aircraft heard yet" : "No aircraft match the filter";
    }
}
