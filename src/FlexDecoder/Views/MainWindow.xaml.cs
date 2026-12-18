using System.ComponentModel;
using System.Windows;
using FlexDecoder.Services;
using FlexDecoder.ViewModels;
using FlexDecoder.Views.Pages;
using FlexDecoder.Core.Settings;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace FlexDecoder.Views;

public partial class MainWindow : FluentWindow
{
    private readonly ISettingsService _settings;

    public MainWindow(INavigationViewPageProvider pageProvider, ISettingsService settings, ThemeService themeService, AppOptions options,
        IdentifierViewModel identifier, TrackedSignalsViewModel tracked)
    {
        _settings = settings;
        identifier.ShowRequested += (_, _) => Dispatcher.InvokeAsync(() => RootNavigation.Navigate(typeof(IdentifierPage)));
        identifier.ShowTrackRequested += (_, id) => Dispatcher.InvokeAsync(() =>
        {
            RootNavigation.Navigate(typeof(TrackedSignalsPage));
            tracked.Select(id);
        });

        InitializeComponent();
        RootNavigation.SetPageProviderService(pageProvider);
        RestorePlacement();

        Loaded += (_, _) =>
        {
            themeService.Attach(this);
            themeService.Apply(_settings.Current.Theme);
            RootNavigation.Navigate(StartPage(options.StartPage));
        };
    }

    private static Type StartPage(string? name) => name?.ToLowerInvariant() switch
    {
        "spectrum" => typeof(SpectrumPage),
        "analyzer" or "analyser" => typeof(SpectrumAnalyzerPage),
        "channels" => typeof(ChannelsPage),
        "messages" => typeof(MessagesPage),
        "map" => typeof(MapPage),
        "stations" => typeof(GroundStationsPage),
        "navtex" => typeof(NavtexPage),
        "sitorb" or "sitor" => typeof(SitorBPage),
        "dsc" => typeof(DscPage),
        "wefax" => typeof(WefaxPage),
        "ale" => typeof(AlePage),
        "selcal" => typeof(SelcalPage),
        "aprs" => typeof(AprsPage),
        "trunking" or "dmr" => typeof(TrunkingPage),
        "identifier" => typeof(IdentifierPage),
        "tracked" or "unknown" => typeof(TrackedSignalsPage),
        "log" or "masterlog" => typeof(MasterLogPage),
        "frequencies" => typeof(FrequenciesPage),
        "simulator" => typeof(SimulatorPage),
        "settings" => typeof(SettingsPage),
        _ => typeof(ReceiverPage),
    };

    protected override void OnClosing(CancelEventArgs e)
    {
        SavePlacement();
        base.OnClosing(e);
    }

    private void RestorePlacement()
    {
        if (_settings.Current.MainWindow is not { } p || p.Width < MinWidth || p.Height < MinHeight)
        {
            return;
        }

        // Ignore a saved position that is no longer on any screen (e.g. a monitor was unplugged).
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(new Rect(p.Left, p.Top, p.Width, p.Height)))
        {
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = p.Left;
        Top = p.Top;
        Width = p.Width;
        Height = p.Height;
        if (p.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SavePlacement()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (bounds.IsEmpty)
        {
            return;
        }

        _settings.Current.MainWindow = new WindowPlacement(
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
        _settings.Save();
    }
}
