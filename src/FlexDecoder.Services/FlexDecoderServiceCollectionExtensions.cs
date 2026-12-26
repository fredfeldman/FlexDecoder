using System.IO;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Core.Trunking;
using FlexDecoder.Engine;
using FlexDecoder.Identify;
using FlexDecoder.Modes.Ale;
using FlexDecoder.Modes.AcarsVhf;
using FlexDecoder.Modes.Paging;
using FlexDecoder.Modes.Dmr;
using FlexDecoder.Modes.Ais;
using FlexDecoder.Modes.Beacon406;
using FlexDecoder.Modes.Radiosonde;
using FlexDecoder.Modes.Aprs;
using FlexDecoder.Modes.DStar;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Ft8;
using FlexDecoder.Modes.Atsc3;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Modes.Pactor;
using FlexDecoder.Modes.Psk;
using FlexDecoder.Modes.Stanag;
using FlexDecoder.Modes.Tones;
using FlexDecoder.Modes.Tones.Cw;
using FlexDecoder.Modes.Vdl2;
using FlexDecoder.Modes.Wefax;
using FlexDecoder.Modes.Wspr;
using FlexDecoder.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Services;

public static class FlexDecoderServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything that receives and decodes, with no window: settings, the frequency
    /// and ground-station databases, every decoder mode, the engine, the identifier, the stores,
    /// and the hosted services (receiver, message history, frequency learning, aircraft expiry).
    /// The WPF app adds its pages on top; a headless host can use this alone.
    /// Needs logging (<see cref="ILoggerFactory"/>) registered by the host.
    /// </summary>
    public static IServiceCollection AddFlexDecoderCore(this IServiceCollection services)
    {
        services.AddSingleton<ISettingsService>(sp =>
            new JsonSettingsService(AppPaths.SettingsFile, sp.GetRequiredService<ILogger<JsonSettingsService>>()));
        services.AddSingleton(TimeProvider.System);

        // A newer HFDL system table received on the air is saved here and used from then on.
        services.AddSingleton<IGroundStationDirectory>(_ => new BuiltInGroundStationDirectory(Path.Combine(AppPaths.Root, "systable.json")));
        services.AddSingleton<IFrequencyDatabase, FrequencyDatabase>();

        AddModes(services);

        services.AddSingleton<DecoderEngine>();
        services.AddSingleton(sp => new SignatureDatabase(sp.GetServices<IDecoderMode>()));
        services.AddSingleton(sp => new SignalIdentifier(
            sp.GetRequiredService<SignatureDatabase>(), sp.GetRequiredService<IFrequencyDatabase>(), sp.GetServices<IDecoderMode>()));
        services.AddSingleton(_ => new ActivityLog(Path.Combine(AppPaths.Root, "activity.jsonl")));
        services.AddSingleton(_ => new SignalTracker(Path.Combine(AppPaths.Root, "tracked-signals.json")));
        services.AddSingleton(sp => new MasterLog(Path.Combine(AppPaths.Root, "masterlog.db"),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<MasterLog>()));

        services.AddSingleton<ReceiverService>();
        services.AddHostedService(sp => sp.GetRequiredService<ReceiverService>());
        services.AddSingleton<MessageService>();
        services.AddHostedService(sp => sp.GetRequiredService<MessageService>());
        services.AddHostedService<FrequencyLearningService>();
        return services;
    }

    /// <summary>Decoder modes: each is an <see cref="IDecoderMode"/>; the engine offers every one registered here.</summary>
    private static void AddModes(IServiceCollection services)
    {
        services.AddSingleton<IAircraftTracker, AircraftTracker>();
        services.AddHostedService<AircraftExpiryService>();
        services.AddSingleton<HfdlDecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<HfdlDecoderMode>());
        services.AddSingleton<AleDecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<AleDecoderMode>());
        services.AddSingleton<NavtexDecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<NavtexDecoderMode>());
        services.AddSingleton<DscDecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<DscDecoderMode>());
        services.AddSingleton(sp => new VhfDscDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<VhfDscDecoderMode>());
        services.AddSingleton(sp => new SameDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<SameDecoderMode>());
        services.AddSingleton(sp => new SitorBDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>(), Path.Combine(AppPaths.Root, "SitorB")));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<SitorBDecoderMode>());
        services.AddSingleton<IDecoderMode, RttyDecoderMode>();
        services.AddSingleton<IDecoderMode, PactorDecoderMode>();
        services.AddSingleton<IDecoderMode, Pactor3DecoderMode>();
        services.AddSingleton(sp => new WefaxDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>(), Path.Combine(AppPaths.Root, "Images")));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<WefaxDecoderMode>());
        services.AddSingleton<PskDecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<PskDecoderMode>());
        services.AddSingleton<Ft8DecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<Ft8DecoderMode>());
        services.AddSingleton<Ft4DecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<Ft4DecoderMode>());
        services.AddSingleton<IDecoderMode, Stanag4285DecoderMode>();
        services.AddSingleton<IDecoderMode, MilStd110ADecoderMode>();
        services.AddSingleton<IDecoderMode, Ale3GDecoderMode>();
        services.AddSingleton(sp => new AprsDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<AprsDecoderMode>());
        services.AddSingleton(sp =>
        {
            // Every packet decoded feeds the station list the map draws from.
            var tracker = new AprsStationTracker();
            sp.GetRequiredService<AprsDecoderMode>().PacketDecoded += (_, r) => tracker.Add(r);
            return tracker;
        });
        services.AddSingleton(sp => new AisDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<AisDecoderMode>());
        services.AddSingleton(sp =>
        {
            // Every message decoded feeds the vessel list the map draws from.
            var tracker = new VesselTracker();
            sp.GetRequiredService<AisDecoderMode>().MessageDecoded += (_, r) => tracker.Add(r);
            return tracker;
        });
        services.AddSingleton(sp => new Beacon406DecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<Beacon406DecoderMode>());
        services.AddSingleton(sp =>
        {
            // Every message decoded feeds the beacon list the map draws from.
            var tracker = new BeaconTracker();
            sp.GetRequiredService<Beacon406DecoderMode>().MessageDecoded += (_, r) => tracker.Add(r);
            return tracker;
        });
        services.AddSingleton(sp => new RadiosondeDecoderMode(sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<RadiosondeDecoderMode>());
        services.AddSingleton<RadiosondeChannelMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<RadiosondeChannelMode>());
        services.AddSingleton(sp =>
        {
            // Every frame of either mode feeds the sonde list the map draws from.
            var tracker = new SondeTracker();
            sp.GetRequiredService<RadiosondeDecoderMode>().FrameDecoded += (_, r) => tracker.Add(r);
            sp.GetRequiredService<RadiosondeChannelMode>().FrameDecoded += (_, r) => tracker.Add(r);
            return tracker;
        });
        services.AddSingleton(sp => new Vdl2DecoderMode(
            sp.GetRequiredService<IAircraftTracker>(), sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<Vdl2DecoderMode>());
        services.AddSingleton(sp => new AcarsVhfDecoderMode(
            sp.GetRequiredService<IAircraftTracker>(), sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<AcarsVhfDecoderMode>());
        services.AddSingleton(sp => new PocsagDecoderMode(sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<PocsagDecoderMode>());

        // Trunked systems: one tracker for every protocol that follows control channels (DMR Tier III now).
        services.AddSingleton<TrunkTracker>();
        services.AddSingleton(sp => new DmrDecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>(), sp.GetRequiredService<TrunkTracker>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<DmrDecoderMode>());
        services.AddSingleton<ITrunkingMode>(sp => sp.GetRequiredService<DmrDecoderMode>());

        services.AddSingleton(sp => new DStarDecoderMode(sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<DStarDecoderMode>());
        services.AddSingleton(sp => new Atsc3DecoderMode(
            sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<Atsc3DecoderMode>());
        services.AddSingleton<WsprDecoderMode>();
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<WsprDecoderMode>());
        services.AddSingleton<SelcalMode>(sp => new SelcalMode(sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<SelcalMode>());
        services.AddSingleton(sp => new CwDecoderMode(sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<IFrequencyDatabase>()));
        services.AddSingleton<IDecoderMode>(sp => sp.GetRequiredService<CwDecoderMode>());
        services.AddSingleton<IDecoderMode, CarrierMode>();
    }
}
