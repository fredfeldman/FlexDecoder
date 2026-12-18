using FlexDecoder.Core.Tracking;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Services;

/// <summary>Drops aircraft that have not been heard for <see cref="MaxAge"/>.</summary>
public sealed class AircraftExpiryService(IAircraftTracker tracker, TimeProvider time, ILogger<AircraftExpiryService> logger)
    : BackgroundService
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var removed = tracker.RemoveStale(time.GetUtcNow() - MaxAge);
            if (removed > 0)
            {
                logger.LogDebug("Removed {Count} aircraft not heard for {MaxAge}", removed, MaxAge);
            }
        }
    }
}
