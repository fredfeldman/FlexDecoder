using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlexDecoder.ViewModels;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Modes.Ais;
using FlexDecoder.Modes.Aprs;
using FlexDecoder.Modes.Beacon406;
using FlexDecoder.Modes.Radiosonde;
using FlexDecoder.Modes.Fsk;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Limiting;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling;
using NetTopologySuite.Geometries;
using Brush = Mapsui.Styles.Brush;
using Color = Mapsui.Styles.Color;
using Font = Mapsui.Styles.Font;
using Pen = Mapsui.Styles.Pen;

namespace FlexDecoder.Views.Pages;

/// <summary>
/// World map of HFDL ground stations, tracked aircraft, AIS ships and aids to navigation, APRS stations and
/// DSC distress positions and 406 MHz beacons, with a column of aircraft cards on the right. Selecting a card highlights
/// and centres the aircraft; clicking an aircraft on the map selects its card.
/// </summary>
public partial class MapPage : Page
{
    private const string KindField = "kind";
    private const string IdField = "id";
    private const string LabelField = "label";
    private const string AircraftKind = "aircraft";
    private const string StationKind = "station";
    private const string AprsKind = "aprs";
    private const string VesselKind = "vessel";
    private const string BeaconKind = "beacon";
    private const string SondeKind = "sonde";

    /// <summary>Half the width of the Web Mercator world, in metres.</summary>
    private const double WorldHalfWidth = 20037508.34;

    private static readonly SymbolStyle StationSymbol = new()
    {
        SymbolType = SymbolType.Rectangle,
        SymbolScale = 0.4,
        Fill = new Brush(Color.FromString("#0078D4")),
        Outline = new Pen(Color.White, 2),
    };

    private static readonly SymbolStyle AircraftSymbol = new()
    {
        SymbolType = SymbolType.Triangle,
        SymbolScale = 0.45,
        Fill = new Brush(Color.FromString("#F7630C")),
        Outline = new Pen(Color.White, 1.5),
    };

    private static readonly SymbolStyle SelectedAircraftSymbol = new()
    {
        SymbolType = SymbolType.Triangle,
        SymbolScale = 0.7,
        Fill = new Brush(Color.FromString("#F7630C")),
        Outline = new Pen(Color.FromString("#0B3A66"), 3),
    };

    private static readonly SymbolStyle DistressSymbol = new()
    {
        SymbolType = SymbolType.Ellipse,
        SymbolScale = 0.6,
        Fill = new Brush(Color.FromString("#C42B1C")),
        Outline = new Pen(Color.White, 2),
    };

    /// <summary>A 406 MHz beacon under test, or an alert withdrawn: there, but not a call for help.</summary>
    private static readonly SymbolStyle TestBeaconSymbol = new()
    {
        SymbolType = SymbolType.Ellipse,
        SymbolScale = 0.5,
        Fill = new Brush(Color.FromString("#7A7A7A")),
        Outline = new Pen(Color.White, 2),
    };

    private static readonly SymbolStyle AprsSymbol = new()
    {
        SymbolType = SymbolType.Ellipse,
        SymbolScale = 0.4,
        Fill = new Brush(Color.FromString("#107C10")),
        Outline = new Pen(Color.White, 1.5),
    };

    /// <summary>APRS objects and items: hollow, so they read apart from stations.</summary>
    private static readonly SymbolStyle AprsObjectSymbol = new()
    {
        SymbolType = SymbolType.Rectangle,
        SymbolScale = 0.35,
        Fill = new Brush(Color.White),
        Outline = new Pen(Color.FromString("#107C10"), 2.5),
    };

    private static readonly SymbolStyle SondeSymbol = new()
    {
        SymbolType = SymbolType.Ellipse,
        SymbolScale = 0.5,
        Fill = new Brush(Color.FromString("#8764B8")),
        Outline = new Pen(Color.White, 2),
    };

    private static readonly VectorStyle SondeTrackStyle = new()
    {
        Line = new Pen(Color.FromArgb(200, 135, 100, 184), 2),
    };

    private static readonly LabelStyle SondeLabelStyle = CreateLabelStyle(Color.FromString("#4B2E83"));

    private static readonly VectorStyle AprsTrackStyle = new()
    {
        Line = new Pen(Color.FromArgb(170, 16, 124, 16), 2),
    };

    /// <summary>APRS labels hide where they would overlap (see <see cref="LabelDeclutter"/>), since a busy area has hundreds of stations.</summary>
    private static readonly LabelStyle AprsLabelStyle = CreateLabelStyle(Color.FromString("#0B4A0B"));

    private static readonly Color VesselColor = Color.FromString("#038387");
    private static readonly Color VesselAlertColor = Color.FromString("#C42B1C");

    /// <summary>A base station or aid to navigation: a small hollow square.</summary>
    private static readonly SymbolStyle FixedVesselSymbol = new()
    {
        SymbolType = SymbolType.Rectangle,
        SymbolScale = 0.3,
        Fill = new Brush(Color.White),
        Outline = new Pen(VesselColor, 2.5),
    };

    private static readonly VectorStyle VesselTrackStyle = new()
    {
        Line = new Pen(Color.FromArgb(170, 3, 131, 135), 2),
    };

    /// <summary>Ship labels hide where they would overlap: a port holds hundreds of them.</summary>
    private static readonly LabelStyle VesselLabelStyle = CreateLabelStyle(Color.FromString("#024F52"));

    /// <summary>Distress positions kept on the map.</summary>
    private const int MaxDistress = 50;

    private static readonly VectorStyle LinkStyle = new()
    {
        Line = new Pen(Color.FromArgb(170, 247, 99, 12), 1.5) { PenStyle = PenStyle.Dash },
    };

    private static readonly VectorStyle SelectedLinkStyle = new()
    {
        Line = new Pen(Color.FromArgb(230, 11, 58, 102), 2.5) { PenStyle = PenStyle.Dash },
    };

    private readonly IAircraftTracker _tracker;
    private readonly IGroundStationDirectory _stations;
    private readonly MapViewModel _viewModel;
    private readonly TimeProvider _time;
    private readonly MemoryLayer _stationLayer = new("Ground stations") { Style = null };
    private readonly MemoryLayer _linkLayer = new("Aircraft links") { Style = null };
    private readonly MemoryLayer _aircraftLayer = new("Aircraft") { Style = null };
    private readonly MemoryLayer _distressLayer = new("DSC distress") { Style = null };
    private readonly MemoryLayer _aprsTrackLayer = new("APRS tracks") { Style = null };
    private readonly MemoryLayer _aprsLayer = new("APRS stations") { Style = null };
    private readonly AprsStationTracker _aprs;
    private readonly MemoryLayer _vesselTrackLayer = new("AIS tracks") { Style = null };
    private readonly MemoryLayer _vesselLayer = new("AIS") { Style = null };
    private readonly VesselTracker _vessels;
    private readonly MemoryLayer _beaconLayer = new("406 MHz beacons") { Style = null };
    private readonly BeaconTracker _beacons;
    private readonly MemoryLayer _sondeTrackLayer = new("Radiosonde tracks") { Style = null };
    private readonly MemoryLayer _sondeLayer = new("Radiosondes") { Style = null };
    private readonly SondeTracker _sondes;
    private readonly LabelDeclutter _vesselLabels = new(VesselLabelStyle);
    private readonly LabelDeclutter _aprsLabels = new(AprsLabelStyle);
    private double _declutteredResolution;
    private readonly List<IFeature> _distress = [];
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private int _aircraftDirty = 1;
    private int _aprsDirty = 1;
    private int _vesselDirty = 1;
    private int _beaconDirty = 1;
    private int _sondeDirty = 1;
    private DateTimeOffset _lastAprsExpiry;
    private bool _zoomedToWorld;
    private bool _selectingFromMap;

    public MapPage(
        IAircraftTracker tracker,
        IGroundStationDirectory stations,
        MapViewModel viewModel,
        TimeProvider time,
        DscViewModel dsc,
        AprsStationTracker aprs,
        VesselTracker vessels,
        BeaconTracker beacons,
        SondeTracker sondes)
    {
        _sondes = sondes;
        _beacons = beacons;
        _vessels = vessels;
        _aprs = aprs;
        _tracker = tracker;
        _stations = stations;
        _viewModel = viewModel;
        _time = time;

        DataContext = viewModel;
        InitializeComponent();

        DemoBadge.Visibility = Visibility.Collapsed;

        var map = new Mapsui.Map();
        map.Layers.Add(OpenStreetMap.CreateTileLayer("FlexDecoder/1.0"));
        map.Layers.Add(_stationLayer);
        map.Layers.Add(_vesselTrackLayer);
        map.Layers.Add(_vesselLayer);
        map.Layers.Add(_aprsTrackLayer);
        map.Layers.Add(_aprsLayer);
        map.Layers.Add(_linkLayer);
        map.Layers.Add(_aircraftLayer);
        map.Layers.Add(_sondeTrackLayer);
        map.Layers.Add(_sondeLayer);
        map.Layers.Add(_beaconLayer);
        map.Layers.Add(_distressLayer);
        // Keep the view inside the world so panning or centring never shows empty space past its edges.
        map.Navigator.Limiter = new ViewportLimiterKeepWithinExtent();
        map.Navigator.OverridePanBounds = new MRect(-WorldHalfWidth, -WorldHalfWidth, WorldHalfWidth, WorldHalfWidth);
        MapView.Map = map;
        MapView.Info += OnMapInfo;
        map.Navigator.ViewportChanged += (_, _) => DeclutterLabels();

        ShowStations();
        _stations.SystemTableChanged += (_, _) => Dispatcher.InvokeAsync(ShowStations);

        _tracker.Changed += (_, _) => Interlocked.Exchange(ref _aircraftDirty, 1);
        _aprs.Changed += (_, _) => Interlocked.Exchange(ref _aprsDirty, 1);
        _vessels.Changed += (_, _) => Interlocked.Exchange(ref _vesselDirty, 1);
        _beacons.Changed += (_, _) => Interlocked.Exchange(ref _beaconDirty, 1);
        _sondes.Changed += (_, _) => Interlocked.Exchange(ref _sondeDirty, 1);
        foreach (var r in dsc.DistressPositions)
        {
            AddDistress(r);
        }

        dsc.DistressPositions.CollectionChanged += (_, e) =>
        {
            foreach (DscReception r in e.NewItems ?? Array.Empty<DscReception>())
            {
                AddDistress(r);
            }
        };
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _refreshTimer.Tick += (_, _) => OnTimerTick();

        Loaded += OnLoaded;
        Unloaded += (_, _) => _refreshTimer.Stop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_zoomedToWorld)
        {
            _zoomedToWorld = true;
            var (minX, minY) = SphericalMercator.FromLonLat(-170, -55);
            var (maxX, maxY) = SphericalMercator.FromLonLat(180, 75);
            MapView.Map.Navigator.ZoomToBox(new MRect(minX, minY, maxX, maxY), MBoxFit.Fit);
        }

        Interlocked.Exchange(ref _aircraftDirty, 1);
        Interlocked.Exchange(ref _aprsDirty, 1);
        Interlocked.Exchange(ref _vesselDirty, 1);
        Interlocked.Exchange(ref _beaconDirty, 1);
        Interlocked.Exchange(ref _sondeDirty, 1);
        OnTimerTick();
        _refreshTimer.Start();
    }

    private void OnTimerTick()
    {
        var now = _time.GetUtcNow();
        if (Interlocked.Exchange(ref _aircraftDirty, 0) == 1)
        {
            var snapshot = _tracker.Snapshot();
            _viewModel.Sync(snapshot, now);
            RedrawAircraft(snapshot);
        }
        else
        {
            _viewModel.Tick(now);
        }

        if (now - _lastAprsExpiry > TimeSpan.FromMinutes(1))
        {
            _lastAprsExpiry = now;
            _aprs.Expire(now);
            _vessels.Expire(now);
            _beacons.Expire(now);
            _sondes.Expire(now);
        }

        if (Interlocked.Exchange(ref _vesselDirty, 0) == 1)
        {
            RedrawVessels();
        }

        if (Interlocked.Exchange(ref _beaconDirty, 0) == 1)
        {
            RedrawBeacons();
        }

        if (Interlocked.Exchange(ref _sondeDirty, 0) == 1)
        {
            RedrawSondes();
        }

        if (Interlocked.Exchange(ref _aprsDirty, 0) == 1)
        {
            RedrawAprs();
        }
    }

    /// <summary>
    /// AIS stations at their last position: ships as triangles pointing along their heading (or
    /// course), base stations and aids to navigation as hollow squares, SART, MOB and EPIRB devices in red.
    /// </summary>
    private void RedrawVessels()
    {
        var vessels = _vessels.Snapshot().Where(v => v.Position is not null).ToList();
        var points = new List<IFeature>(vessels.Count);
        var tracks = new List<IFeature>();

        // Oldest first, so the most recently heard are drawn on top.
        for (var i = vessels.Count - 1; i >= 0; i--)
        {
            var v = vessels[i];
            var p = v.Position!.Value;
            var feature = new PointFeature(SphericalMercator.FromLonLat(p.Longitude, p.Latitude));
            feature[KindField] = VesselKind;
            feature[IdField] = v.Mmsi;
            feature[LabelField] = v.Label;
            feature.Styles.Add(v.IsFixed && !v.Alert ? FixedVesselSymbol : VesselSymbol(v));
            feature.Styles.Add(VesselLabelStyle);
            points.Add(feature);
            if (!v.IsFixed)
            {
                tracks.AddRange(CreateTrackFeatures(v.Track, VesselTrackStyle));
            }
        }

        _vesselLayer.Features = points;
        _vesselLabels.Set(points, MapView.Map.Navigator.Viewport.Resolution);
        _vesselTrackLayer.Features = tracks;
        _vesselLayer.FeaturesWereModified();
        _vesselTrackLayer.FeaturesWereModified();
        MapView.Map.RefreshGraphics();

        var ships = vessels.Count(v => !v.IsFixed);
        var fixedStations = vessels.Count - ships;
        VesselCountText.Text = fixedStations == 0
            ? $"{ships} AIS ship{(ships == 1 ? "" : "s")}"
            : $"{ships} AIS ship{(ships == 1 ? "" : "s")}, {fixedStations} base stations and aids";
    }

    private static SymbolStyle VesselSymbol(Vessel v)
    {
        var direction = v.HeadingDeg ?? v.CourseDeg;
        var moving = v.SpeedKn is > 0.5 || v.HeadingDeg is not null;
        return new SymbolStyle
        {
            SymbolType = moving && direction is not null ? SymbolType.Triangle : SymbolType.Ellipse,
            SymbolScale = v.Alert ? 0.55 : 0.35,
            SymbolRotation = direction ?? 0,
            Fill = new Brush(v.Alert ? VesselAlertColor : VesselColor),
            Outline = new Pen(Color.White, 1.5),
        };
    }

    private void ShowVesselDetails(Vessel v)
    {
        var lines = new List<string>();
        var (_, country) = FlexDecoder.Modes.Fsk.Dsc.Mmsi.Describe(v.Mmsi);
        lines.Add($"MMSI {v.Mmsi} ({v.Kind}{(country is null ? "" : ", " + country)})");
        if (v.Callsign is not null || v.Imo is not null)
        {
            lines.Add(string.Join(", ", new[] { v.Callsign is null ? null : $"Call sign {v.Callsign}", v.Imo is null ? null : $"IMO {v.Imo}" }.OfType<string>()));
        }

        if (v.ShipType is { } t)
        {
            lines.Add(AisParser.ShipTypeName(t) + (v.Dimensions is { } d ? $", {d.Length} × {d.Beam} m" : ""));
        }

        if (v.NavStatus is { } s and not 15)
        {
            lines.Add(AisParser.NavStatuses[s]);
        }

        if (v.Position is { } p)
        {
            lines.Add(AisParser.FormatPosition(p.Latitude, p.Longitude)
                + (v.PositionHeard is { } at && at != v.LastHeard ? $" (at {at.UtcDateTime:HH:mm}Z)" : ""));
        }

        if (v.SpeedKn is { } sog)
        {
            lines.Add($"{sog:0.0} kn" + (v.CourseDeg is { } c ? $", course {c:0}°" : "") + (v.HeadingDeg is { } h ? $", heading {h}°" : ""));
        }

        if (v.AltitudeM is { } alt)
        {
            lines.Add($"Altitude {alt} m");
        }

        if (v.Destination is not null)
        {
            lines.Add($"To {v.Destination}" + (v.DraughtM is { } dr ? $", draught {dr:0.0} m" : ""));
        }

        var ago = _time.GetUtcNow() - v.LastHeard;
        lines.Add($"Last heard {v.LastHeard.UtcDateTime:HH:mm:ss}Z ({FormatAgo(ago)}), {v.Messages} message{(v.Messages == 1 ? "" : "s")}");
        if (v.Alert && v.Last.Text is { Length: > 0 } text)
        {
            lines.Add($"\"{text}\"");
        }

        DetailsTitle.Text = v.Name ?? v.Mmsi;
        DetailsBody.Text = string.Join("\n", lines);
        DetailsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>APRS stations, objects and items at their last position, with the track of those that moved.</summary>
    private void RedrawAprs()
    {
        var stations = _aprs.Snapshot().Where(s => s.Position is not null).ToList();
        var points = new List<IFeature>(stations.Count);
        var tracks = new List<IFeature>();

        // Oldest first, so the most recently heard are drawn on top.
        for (var i = stations.Count - 1; i >= 0; i--)
        {
            var s = stations[i];
            var p = s.Position!.Value;
            var feature = new PointFeature(SphericalMercator.FromLonLat(p.Longitude, p.Latitude));
            feature[KindField] = AprsKind;
            feature[IdField] = s.Id;
            feature[LabelField] = s.Id;
            feature.Styles.Add(s.IsObject ? AprsObjectSymbol : AprsSymbol);
            feature.Styles.Add(AprsLabelStyle);
            points.Add(feature);
            tracks.AddRange(CreateTrackFeatures(s.Track, AprsTrackStyle));
        }

        _aprsLayer.Features = points;
        _aprsLabels.Set(points, MapView.Map.Navigator.Viewport.Resolution);
        _aprsTrackLayer.Features = tracks;
        _aprsLayer.FeaturesWereModified();
        _aprsTrackLayer.FeaturesWereModified();
        MapView.Map.RefreshGraphics();

        var objects = stations.Count(s => s.IsObject);
        AprsCountText.Text = objects == 0
            ? $"{stations.Count} APRS stations"
            : $"{stations.Count - objects} APRS stations, {objects} objects";
    }

    /// <summary>
    /// A track as lines; the map does not wrap around the antimeridian, so a track that crosses it
    /// is split there.
    /// </summary>
    private static IEnumerable<IFeature> CreateTrackFeatures(IReadOnlyList<GeoPosition> track, VectorStyle style)
    {
        var run = new List<Coordinate>();
        for (var i = 0; i < track.Count; i++)
        {
            if (i > 0 && Math.Abs(track[i].Longitude - track[i - 1].Longitude) > 180)
            {
                if (run.Count > 1)
                {
                    yield return TrackFeature(run, style);
                }

                run = [];
            }

            var (x, y) = SphericalMercator.FromLonLat(track[i].Longitude, track[i].Latitude);
            run.Add(new Coordinate(x, y));
        }

        if (run.Count > 1)
        {
            yield return TrackFeature(run, style);
        }

        static GeometryFeature TrackFeature(List<Coordinate> points, VectorStyle style)
        {
            var feature = new GeometryFeature(new LineString([.. points]));
            feature.Styles.Add(style);
            return feature;
        }
    }

    private void RedrawAircraft(IReadOnlyList<AircraftState> aircraft)
    {
        var selectedId = _viewModel.SelectedAircraft?.Id;
        var points = new List<IFeature>();
        var links = new List<IFeature>();
        IFeature? selectedPoint = null;
        IFeature? selectedLink = null;

        foreach (var a in aircraft)
        {
            if (a.Position is not { } position)
            {
                continue;
            }

            var isSelected = string.Equals(a.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            var point = CreateAircraftFeature(a, position, isSelected);
            var link = a.GroundStationId is { } gsId && _stations.Find(gsId) is { } station
                ? CreateLinkFeature(position, station.Position, isSelected)
                : null;

            // Draw the selected aircraft last so it sits on top of the others.
            if (isSelected)
            {
                selectedPoint = point;
                selectedLink = link;
                continue;
            }

            points.Add(point);
            if (link is not null)
            {
                links.Add(link);
            }
        }

        if (selectedPoint is not null)
        {
            points.Add(selectedPoint);
        }

        if (selectedLink is not null)
        {
            links.Add(selectedLink);
        }

        _aircraftLayer.Features = points;
        _linkLayer.Features = links;
        _aircraftLayer.FeaturesWereModified();
        _linkLayer.FeaturesWereModified();
        MapView.Map.RefreshGraphics();

        AircraftCountText.Text = $"{points.Count} aircraft with position ({aircraft.Count} tracked)";
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MapViewModel.SelectedAircraft))
        {
            return;
        }

        RedrawAircraft(_tracker.Snapshot());

        if (_viewModel.SelectedAircraft is not { } card)
        {
            return;
        }

        AircraftList.ScrollIntoView(card);

        // A click on the map already shows the aircraft; a card selection brings it into view.
        if (!_selectingFromMap && card.Position is { } p)
        {
            var (x, y) = SphericalMercator.FromLonLat(p.Longitude, p.Latitude);
            MapView.Map.Navigator.CenterOn(x, y, duration: 400);
        }
    }

    /// <summary>406 MHz beacons at the last position they sent: alerts in red, tests and withdrawn alerts in grey.</summary>
    private void RedrawBeacons()
    {
        var features = new List<IFeature>();
        foreach (var b in _beacons.Snapshot().Where(b => b.Position is not null).OrderBy(b => b.Last.IsAlert).ThenBy(b => b.LastHeard))
        {
            var feature = new PointFeature(SphericalMercator.FromLonLat(b.Position!.Value.Longitude, b.Position.Value.Latitude));
            feature[KindField] = BeaconKind;
            feature[IdField] = BeaconId(b);
            feature[LabelField] = $"{b.Last.Kind} {(b.Last.IsAlert ? "alert" : b.Last.Status)} {b.LastHeard.UtcDateTime:HH:mm}Z";
            feature.Styles.Add(b.Last.IsAlert ? DistressSymbol : TestBeaconSymbol);
            feature.Styles.Add(CreateLabelStyle(Color.FromString(b.Last.IsAlert ? "#C42B1C" : "#505050")));
            features.Add(feature);
        }

        _beaconLayer.Features = features;
        _beaconLayer.FeaturesWereModified();
        MapView.Map?.RefreshGraphics();
    }

    /// <summary>Radiosondes at their last position, labelled with their height, and the way they have come.</summary>
    private void RedrawSondes()
    {
        var sondes = _sondes.Snapshot();
        var points = new List<IFeature>();
        var tracks = new List<IFeature>();
        foreach (var s in sondes.Where(s => s.Position is not null).Reverse())
        {
            var p = s.Position!.Value;
            var feature = new PointFeature(SphericalMercator.FromLonLat(p.Longitude, p.Latitude));
            var arrow = s.Last.Phase switch { SondePhase.Rising => " ↑", SondePhase.Falling => " ↓", _ => "" };
            feature[KindField] = SondeKind;
            feature[IdField] = s.Last.Telemetry.Serial;
            feature[LabelField] = $"{s.Last.Telemetry.Serial} {s.Last.Telemetry.AltitudeM / 1000:0.0} km{arrow}";
            feature.Styles.Add(SondeSymbol);
            feature.Styles.Add(SondeLabelStyle);
            points.Add(feature);
            tracks.AddRange(CreateTrackFeatures(s.Track, SondeTrackStyle));
        }

        _sondeLayer.Features = points;
        _sondeTrackLayer.Features = tracks;
        _sondeLayer.FeaturesWereModified();
        _sondeTrackLayer.FeaturesWereModified();
        MapView.Map?.RefreshGraphics();
        SondeCountText.Text = $"{sondes.Count} radiosonde{(sondes.Count == 1 ? "" : "s")}";
    }

    private void ShowSondeDetails(TrackedSonde s)
    {
        var lines = s.Last.Fields.Select(f => $"{f.Key}: {f.Value}").ToList();
        lines.Add($"Last heard {s.Last.Time.UtcDateTime:HH:mm:ss}Z ({FormatAgo(_time.GetUtcNow() - s.Last.Time)}), {s.Frames} frame{(s.Frames == 1 ? "" : "s")}");
        DetailsTitle.Text = $"{s.Last.Name} {s.Last.Telemetry.Serial}";
        DetailsBody.Text = string.Join("\n", lines);
        DetailsPanel.Visibility = Visibility.Visible;
    }

    private static string BeaconId(TrackedBeacon b) => b.Last.HexId + (b.Last.IsSelfTest ? " self-test" : "");

    private void ShowBeaconDetails(TrackedBeacon b)
    {
        var lines = b.Last.Fields.Select(f => $"{f.Key}: {f.Value}").ToList();
        if (b.Last.Position is null && b.Position is { } p)
        {
            lines.Add($"Last position: {AisParser.FormatPosition(p.Latitude, p.Longitude)} (at {b.PositionHeard?.UtcDateTime:HH:mm}Z)");
        }

        lines.Add($"Heard on {b.FrequencyHz / 1e6:0.0000} MHz");
        lines.Add($"Last heard {b.LastHeard.UtcDateTime:HH:mm:ss}Z ({FormatAgo(_time.GetUtcNow() - b.LastHeard)}), {b.Bursts} burst{(b.Bursts == 1 ? "" : "s")}");
        DetailsTitle.Text = $"{b.Last.Kind} {b.Last.Status}";
        DetailsBody.Text = string.Join("\n", lines);
        DetailsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>A distress alert, relay or acknowledgement with a position: a red marker.</summary>
    private void AddDistress(DscReception r)
    {
        var call = r.Call;
        if (call.Position is not { } p)
        {
            return;
        }

        var feature = new PointFeature(SphericalMercator.FromLonLat(p.Longitude, p.Latitude));
        feature[KindField] = "distress";
        feature[IdField] = call.DistressId ?? call.From ?? "";
        var nature = call.Nature is { } n ? Modes.Fsk.Dsc.DscNames.Nature(n) : "Distress";
        feature[LabelField] = $"{call.DistressId ?? call.From} {nature} {r.Time.UtcDateTime:HH:mm}Z";
        feature.Styles.Add(DistressSymbol);
        feature.Styles.Add(CreateLabelStyle(Color.FromString("#C42B1C")));
        _distress.Add(feature);
        if (_distress.Count > MaxDistress)
        {
            _distress.RemoveAt(0);
        }

        _distressLayer.Features = [.. _distress];
        _distressLayer.FeaturesWereModified();
        MapView.Map?.RefreshGraphics();
    }

    private static PointFeature CreateStationFeature(GroundStation station)
    {
        var feature = new PointFeature(SphericalMercator.FromLonLat(station.Position.Longitude, station.Position.Latitude));
        feature[KindField] = StationKind;
        feature[IdField] = station.Id.ToString();
        feature[LabelField] = station.Name.Split(',')[0];
        feature.Styles.Add(StationSymbol);
        feature.Styles.Add(CreateLabelStyle(Color.FromString("#0B3A66")));
        return feature;
    }

    private static PointFeature CreateAircraftFeature(AircraftState aircraft, GeoPosition position, bool selected)
    {
        var feature = new PointFeature(SphericalMercator.FromLonLat(position.Longitude, position.Latitude));
        feature[KindField] = AircraftKind;
        feature[IdField] = aircraft.Id;
        feature[LabelField] = aircraft.DisplayName;
        feature.Styles.Add(selected ? SelectedAircraftSymbol : AircraftSymbol);
        feature.Styles.Add(CreateLabelStyle(Color.FromString("#7A2E00"), bold: selected));
        return feature;
    }

    /// <summary>Labels are spaced in map units, so only a zoom changes which of them overlap.</summary>
    private void DeclutterLabels()
    {
        var resolution = MapView.Map.Navigator.Viewport.Resolution;
        if (resolution <= 0 || resolution == _declutteredResolution)
        {
            return;
        }

        _declutteredResolution = resolution;
        if (_aprsLabels.Apply(resolution) | _vesselLabels.Apply(resolution))
        {
            MapView.Map.RefreshGraphics();
        }
    }

    /// <summary>
    /// Shows a layer's labels only where they do not overlap one drawn already. Mapsui 5.2's renderer ignores
    /// <see cref="LabelStyle.CollisionDetection"/> and draws every label, so this does it instead. Features are given
    /// in drawing order, so the last (most recently heard) keep their labels first.
    /// </summary>
    private sealed class LabelDeclutter(LabelStyle style)
    {
        /// <summary>Rough width of a character of the 11 pt label font, and the label's padding and height, in pixels.</summary>
        private const double CharWidth = 6.5, Padding = 8, Height = 18;

        private IReadOnlyList<IFeature> _features = [];

        public void Set(IReadOnlyList<IFeature> features, double resolution)
        {
            _features = features;
            Apply(resolution);
        }

        /// <summary>Shows or hides each label for the resolution (map units per pixel); true when any changed.</summary>
        public bool Apply(double resolution)
        {
            var kept = new List<MRect>();
            var changed = false;
            for (var i = _features.Count - 1; i >= 0; i--)
            {
                if (_features[i] is not PointFeature feature || feature[LabelField] is not string text)
                {
                    continue;
                }

                // The label is centred below the point (its Offset), and y grows northwards on the map.
                var halfWidth = (text.Length * CharWidth + Padding) / 2 * resolution;
                var centreY = feature.Point.Y - LabelOffsetPixels * resolution;
                var box = new MRect(feature.Point.X - halfWidth, centreY - Height / 2 * resolution,
                    feature.Point.X + halfWidth, centreY + Height / 2 * resolution);
                var show = !kept.Any(box.Intersects);
                if (show)
                {
                    kept.Add(box);
                }

                var shown = feature.Styles.Contains(style);
                if (show && !shown)
                {
                    feature.Styles.Add(style);
                    changed = true;
                }
                else if (!show && shown)
                {
                    feature.Styles.Remove(style);
                    changed = true;
                }
            }

            return changed;
        }
    }

    /// <summary>How far below its point a label is drawn, in pixels.</summary>
    private const double LabelOffsetPixels = 16;

    private static LabelStyle CreateLabelStyle(Color foreground, bool bold = false) => new()
    {
        LabelColumn = LabelField,
        ForeColor = foreground,
        BackColor = new Brush(Color.FromArgb(200, 255, 255, 255)),
        Font = new Font { FontFamily = "Segoe UI", Size = 11, Bold = bold },
        Offset = new Offset(0, LabelOffsetPixels),
        CornerRounding = 3,
    };

    /// <summary>
    /// A dashed line from an aircraft to its ground station. The map does not wrap around the
    /// antimeridian, so the aircraft end is shifted by 360° when that gives the shorter line.
    /// </summary>
    private static GeometryFeature CreateLinkFeature(GeoPosition aircraft, GeoPosition station, bool selected)
    {
        var lon = aircraft.Longitude;
        var delta = lon - station.Longitude;
        if (delta > 180)
        {
            lon -= 360;
        }
        else if (delta < -180)
        {
            lon += 360;
        }

        var (ax, ay) = SphericalMercator.FromLonLat(lon, aircraft.Latitude);
        var (sx, sy) = SphericalMercator.FromLonLat(station.Longitude, station.Latitude);
        var feature = new GeometryFeature(new LineString([new Coordinate(sx, sy), new Coordinate(ax, ay)]));
        feature.Styles.Add(selected ? SelectedLinkStyle : LinkStyle);
        return feature;
    }

    private void ShowStations()
    {
        _stationLayer.Features = _stations.Stations.Select(CreateStationFeature).ToList();
        _stationLayer.DataHasChanged();
        StationCountText.Text = $"{_stations.Stations.Count} ground stations";
    }

    private void OnMapInfo(object? sender, MapInfoEventArgs e)
    {
        var feature = e.GetMapInfo([_beaconLayer, _sondeLayer, _aircraftLayer, _aprsLayer, _vesselLayer, _stationLayer])?.Feature;
        if (feature?[KindField] is not string kind || feature[IdField] is not string id)
        {
            return;
        }

        if (kind == AircraftKind)
        {
            _selectingFromMap = true;
            try
            {
                _viewModel.SelectById(id);
            }
            finally
            {
                _selectingFromMap = false;
            }
        }
        else if (kind == VesselKind)
        {
            if (_vessels.Find(id) is { } v)
            {
                ShowVesselDetails(v);
            }
        }
        else if (kind == SondeKind)
        {
            if (_sondes.Snapshot().FirstOrDefault(s => s.Last.Telemetry.Serial == id) is { } s)
            {
                ShowSondeDetails(s);
            }
        }
        else if (kind == BeaconKind)
        {
            if (_beacons.Snapshot().FirstOrDefault(b => BeaconId(b) == id) is { } b)
            {
                ShowBeaconDetails(b);
            }
        }
        else if (kind == AprsKind)
        {
            if (_aprs.Find(id) is { } s)
            {
                ShowAprsDetails(s);
            }
        }
        else if (int.TryParse(id, out var stationId) && _stations.Find(stationId) is { } station)
        {
            DetailsTitle.Text = $"Ground station {station.Id}";
            DetailsBody.Text = $"{station.Name}\n{station.Position}";
            DetailsPanel.Visibility = Visibility.Visible;
        }
    }

    private void ShowAprsDetails(AprsStation s)
    {
        var lines = new List<string>();
        if (s.SymbolName is not null)
        {
            lines.Add(s.SymbolName);
        }

        if (s.Position is { } p)
        {
            lines.Add(AprsParser.FormatPosition(p.Latitude, p.Longitude)
                + (s.PositionHeard is { } at && at != s.LastHeard ? $" (at {at.UtcDateTime:HH:mm}Z)" : ""));
        }

        if (s.ReportedBy is not null)
        {
            lines.Add($"{(s.IsObject ? "Reported" : "Relayed")} by {s.ReportedBy}");
        }

        var ago = _time.GetUtcNow() - s.LastHeard;
        lines.Add($"Last heard {s.LastHeard.UtcDateTime:HH:mm:ss}Z ({FormatAgo(ago)}), {s.Packets} packet{(s.Packets == 1 ? "" : "s")}");
        lines.Add($"{s.FrequencyHz / 1e6:0.000} MHz");
        lines.Add("");
        lines.Add(s.Summary);

        DetailsTitle.Text = s.IsObject ? $"APRS object {s.Id}" : $"APRS {s.Id}";
        DetailsBody.Text = string.Join("\n", lines);
        DetailsPanel.Visibility = Visibility.Visible;
    }

    private static string FormatAgo(TimeSpan t) => t.TotalMinutes < 1
        ? "just now"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago" : $"{(int)t.TotalHours} h {t.Minutes} min ago";

    private void CloseDetails_Click(object sender, RoutedEventArgs e) => DetailsPanel.Visibility = Visibility.Collapsed;
}
