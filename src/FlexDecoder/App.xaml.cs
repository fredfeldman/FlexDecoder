using System.Media;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Modes.Ale;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Stanag;
using FlexDecoder.Modes.Ft8;
using FlexDecoder.Modes.Psk;
using FlexDecoder.Modes.Ais;
using FlexDecoder.Modes.Beacon406;
using FlexDecoder.Modes.Radiosonde;
using FlexDecoder.Modes.Aprs;
using FlexDecoder.Modes.Pactor;
using FlexDecoder.Modes.Wspr;
using FlexDecoder.Modes.Wefax;
using FlexDecoder.Identify;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Engine;
using FlexDecoder.Modes.Tones;
using FlexDecoder.Services;
using FlexDecoder.Storage;
using FlexDecoder.ViewModels;
using FlexDecoder.Views;
using FlexDecoder.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Wpf.Ui.DependencyInjection;

namespace FlexDecoder;

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(AppPaths.LogDirectory, "flexdecoder-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Fatal(args.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        try
        {
            Log.Information("FlexDecoder {Version} starting", AppPaths.Version);

            _host = BuildHost(e.Args);

            // Lists that collect decodes are built now, on the UI thread, so nothing decoded
            // before their page is first opened is lost.
            _host.Services.GetRequiredService<NavtexViewModel>();
            _host.Services.GetRequiredService<SitorBViewModel>();
            _host.Services.GetRequiredService<DscViewModel>();
            _host.Services.GetRequiredService<AleViewModel>();
            _host.Services.GetRequiredService<SelcalViewModel>();
            _host.Services.GetRequiredService<WefaxViewModel>();
            _host.Services.GetRequiredService<IdentifierViewModel>();
            _host.Services.GetRequiredService<AprsStationTracker>();
            _host.Services.GetRequiredService<VesselTracker>();
            _host.Services.GetRequiredService<SondeTracker>();
            var alertSettings = _host.Services.GetRequiredService<ISettingsService>();
            _host.Services.GetRequiredService<BeaconTracker>().AlertStarted += (_, _) =>
            {
                if (alertSettings.Current.Beacon406.AlertSound)
                {
                    SystemSounds.Exclamation.Play();
                }
            };
            _host.Services.GetRequiredService<AprsViewModel>();
            _host.Services.GetRequiredService<TrunkingViewModel>();
            await _host.StartAsync();

            var window = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();

            await PlayFromCommandLineAsync(_host.Services);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            MessageBox.Show($"FlexDecoder could not start:\n\n{ex.Message}", "FlexDecoder",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            // Stop off the UI thread so hosted services that touch the dispatcher cannot deadlock shutdown.
            Task.Run(() => _host.StopAsync(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
            _host.Dispose();
        }

        Log.Information("FlexDecoder exited with code {ExitCode}", e.ApplicationExitCode);
        Log.CloseAndFlush();
        base.OnExit(e);
    }

    private static async Task PlayFromCommandLineAsync(IServiceProvider services)
    {
        var receiver = services.GetRequiredService<ReceiverService>();
        var options = services.GetRequiredService<AppOptions>();
        foreach (var path in options.PlayFiles)
        {
            try
            {
                await receiver.StartPlaybackAsync(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                Log.Warning(ex, "Could not play {Path}", path);
            }
        }

        if (options.DaxIq.Count == 0 && options.DaxAudio.Count == 0)
        {
            return;
        }

        var settings = services.GetRequiredService<ISettingsService>().Current.Receiver;
        if (string.IsNullOrWhiteSpace(settings.FlexHost))
        {
            Log.Warning("--daxiq/--daxaudio given, but no FlexRadio has been used yet: connect once from the Receiver page");
            return;
        }

        foreach (var channel in options.DaxIq)
        {
            await StartAsync(() => receiver.StartFlexDaxIqAsync(settings.FlexHost, channel, settings.FlexDaxIqRate), $"DAX IQ {channel}");
        }

        foreach (var channel in options.DaxAudio)
        {
            await StartAsync(() => receiver.StartFlexDaxAudioAsync(settings.FlexHost, channel), $"DAX audio {channel}");
        }

        static async Task StartAsync(Func<Task<ReceiverStream>> start, string what)
        {
            try
            {
                await start();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                Log.Warning(ex, "Could not start {What}", what);
            }
        }
    }

    private static IHost BuildHost(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.Services.AddSerilog();
        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);

        // Receiving and decoding (settings, modes, engine, identifier, stores, hosted services).
        builder.Services.AddFlexDecoderCore();
        builder.Services.AddSingleton<ThemeService>();
        builder.Services.AddSingleton(AppOptions.FromArgs(args));

        builder.Services.AddNavigationViewPageProvider();
        builder.Services.AddSingleton<MainWindow>();

        builder.Services.AddSingleton<ReceiverPage>();
        builder.Services.AddSingleton<ReceiverViewModel>();
        builder.Services.AddSingleton<SpectrumPage>();
        builder.Services.AddSingleton<SpectrumViewModel>();
        builder.Services.AddSingleton<SpectrumAnalyzerPage>();
        builder.Services.AddSingleton<SpectrumAnalyzerViewModel>();
        builder.Services.AddSingleton<ChannelsPage>();
        builder.Services.AddSingleton<ChannelsViewModel>();
        builder.Services.AddSingleton<MessagesPage>();
        builder.Services.AddSingleton<MessagesViewModel>();
        builder.Services.AddSingleton<MapPage>();
        builder.Services.AddSingleton<MapViewModel>();
        builder.Services.AddSingleton<GroundStationsPage>();
        builder.Services.AddSingleton<GroundStationsViewModel>();
        builder.Services.AddSingleton<NavtexPage>();
        builder.Services.AddSingleton<NavtexViewModel>();
        builder.Services.AddSingleton<SitorBPage>();
        builder.Services.AddSingleton<SitorBViewModel>();
        builder.Services.AddSingleton<DscPage>();
        builder.Services.AddSingleton<AprsPage>();
        builder.Services.AddSingleton<AprsViewModel>();
        builder.Services.AddSingleton<TrunkingPage>();
        builder.Services.AddSingleton<TrunkingViewModel>();
        builder.Services.AddSingleton<DscViewModel>();
        builder.Services.AddSingleton<WefaxPage>();
        builder.Services.AddSingleton<WefaxViewModel>();
        builder.Services.AddSingleton<AlePage>();
        builder.Services.AddSingleton<AleViewModel>();
        builder.Services.AddSingleton<SelcalPage>();
        builder.Services.AddSingleton<SelcalViewModel>();
        builder.Services.AddSingleton<IdentifierPage>();
        builder.Services.AddSingleton<IdentifierViewModel>();
        builder.Services.AddSingleton<TrackedSignalsPage>();
        builder.Services.AddSingleton<TrackedSignalsViewModel>();
        builder.Services.AddSingleton<MasterLogPage>();
        builder.Services.AddSingleton<MasterLogViewModel>();
        builder.Services.AddSingleton<FrequenciesPage>();
        builder.Services.AddSingleton<FrequenciesViewModel>();
        builder.Services.AddSingleton<SimulatorPage>();
        builder.Services.AddSingleton<SimulatorViewModel>();
        builder.Services.AddSingleton<SettingsPage>();
        builder.Services.AddSingleton<SettingsViewModel>();

        return builder.Build();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception");
        MessageBox.Show($"An unexpected error occurred:\n\n{e.Exception.Message}\n\nDetails are in the log folder.",
            "FlexDecoder", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
