using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Services;

/// <summary>
/// Keeps the HFDL ground-station frequencies current and learns HF voice frequencies from
/// messages. What it learns is noted in the master log database (first and last heard, count),
/// and restored into the ground-station list and the frequency database at start.
/// </summary>
public sealed class FrequencyLearningService(
    HfdlDecoderMode hfdl,
    IGroundStationDirectory stations,
    IFrequencyDatabase frequencies,
    MasterLog masterLog,
    ILogger<FrequencyLearningService> logger) : IHostedService
{
    /// <summary>USB voice: the dial frequency is given; speech sits 300–3000 Hz above it.</summary>
    private const double VoiceOffsetHz = 1650;

    private readonly HfdlFrequencyWatcher _watcher = new(stations);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var noted = masterLog.NotedFrequencies();
            foreach (var n in noted.Where(n => n.Type == "hfdl" && n.Evidence == FrequencyEvidence.Heard && n.StationId is not null))
            {
                stations.Heard(n.StationId!.Value, Math.Round(n.FrequencyHz / 100) / 10, n.Last);
            }

            foreach (var n in noted.Where(n => n.Evidence == FrequencyEvidence.Mentioned))
            {
                frequencies.Learn(Voice(n.FrequencyHz, n.Name, n.Note));
            }

            logger.LogInformation("Restored {Count} frequencies noted on the air", noted.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not restore the noted frequencies");
        }

        hfdl.BurstDecoded += OnBurst;
        _watcher.SystemTableReceived += OnSystemTable;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        hfdl.BurstDecoded -= OnBurst;
        _watcher.SystemTableReceived -= OnSystemTable;
        return Task.CompletedTask;
    }

    private void OnBurst(object? sender, HfdlReception reception)
    {
        // Squitters from the simulator would teach made-up frequencies.
        if (reception.Pdu is null || SimulatedStream.Is(reception.Source))
        {
            return;
        }

        foreach (var note in _watcher.Apply(reception))
        {
            masterLog.Note(note);
            if (note.Evidence == FrequencyEvidence.Mentioned && frequencies.Learn(Voice(note.FrequencyHz, note.Name, note.Note)))
            {
                logger.LogInformation("Learned HF voice frequency {Khz} kHz: {Note}", note.FrequencyHz / 1e3, note.Note);
            }
        }
    }

    private void OnSystemTable(object? sender, (SystemTable Table, bool Applied) e)
    {
        var frequencies = e.Table.Stations.Sum(s => s.FrequenciesKhz.Count);
        if (e.Applied)
        {
            logger.LogInformation("HFDL system table v{Version} received and applied: {Stations} stations, {Frequencies} frequencies",
                e.Table.Version, e.Table.Stations.Count, frequencies);
        }
        else
        {
            logger.LogDebug("HFDL system table v{Version} received; v{Current} is in use", e.Table.Version, stations.SystemTableVersion);
        }
    }

    private static KnownFrequency Voice(double hz, string name, string note) =>
        new(hz, "hfvoice", name, ModeCategory.Aviation, VoiceOffsetHz, 2700, LearnedFrom: note);
}
