using System.Globalization;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Orbital;

/// <summary>Schedules private GP polls independently of the public CelesTrak automation.</summary>
internal sealed partial class SpaceTrackOrbitalRefreshService(
    SpaceTrackOrbitalCatalog catalog,
    SpaceTrackGpClient client,
    IOptions<CameraAgentHostOptions> options,
    TimeProvider timeProvider,
    ILoggerFactory loggers,
    ILogger<SpaceTrackOrbitalRefreshService> logger) : BackgroundService
{
    private static readonly TimeSpan SlotTolerance = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.OrbitalElements.SpaceTrack;
        if (!settings.Enabled)
        {
            return;
        }
        if (catalog.Store is not { } store)
        {
            ConfigurationMissing(logger, "orbital.space-track-private-directory");
            return;
        }
        if (!client.HasCredentials)
        {
            ConfigurationMissing(logger, "orbital.space-track-credentials-missing");
            return;
        }

        var job = new OrbitalElementsRefreshJob(store, client, options, timeProvider, telemetry: null,
            loggers.CreateLogger<OrbitalElementsRefreshJob>(), catalog.Reader, spaceTrack: true);
        var pendingResume = settings.ResumeHaltSinceUtc;
        DateTimeOffset? nextSlotFloor = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var state = await store.GetStateAsync(stoppingToken).ConfigureAwait(false);
                if (pendingResume is { } expected && state.Halt?.SinceUtc == expected)
                {
                    var request = new OrbitalResumeRequest(expected,
                        "space-track-resume-" + expected.UtcTicks.ToString(CultureInfo.InvariantCulture),
                        "local-operator", "Operator confirmed Space-Track access in host configuration.");
                    state = (await store.ResumeProviderAsync(request, stoppingToken).ConfigureAwait(false)).State;
                }
                pendingResume = null;
                if (state.Halt is { } halt)
                {
                    ProviderHalted(logger, halt.SinceUtc.ToString("O", CultureInfo.InvariantCulture), halt.HttpStatusCode);
                    return;
                }

                var now = timeProvider.GetUtcNow();
                var floor = state.NextPermittedAttemptUtc;
                if (floor is null || nextSlotFloor > floor)
                {
                    floor = nextSlotFloor;
                }
                var (due, end) = NextPollWindow(now, floor, store.PhaseOffset);
                var wait = due - now;
                await Task.Delay(wait > TimeSpan.FromHours(2) ? TimeSpan.FromHours(2) : wait, timeProvider, stoppingToken)
                    .ConfigureAwait(false);
                var observed = timeProvider.GetUtcNow();
                if (observed < due || observed >= end)
                {
                    continue;
                }
                // Admission can fail without writing a durable floor. Consume the slot even in that case.
                nextSlotFloor = end;
                var execution = await job.ExecuteAsync("space-track-" + due.UtcTicks.ToString(CultureInfo.InvariantCulture),
                    OrbitalAttemptTrigger.Scheduled, due, stoppingToken).ConfigureAwait(false);
                PollCompleted(logger, execution.Outcome.ToString());
            }
            catch (Exception exception) when (exception is OrbitalStorageException or InvalidDataException)
            {
                StorageUnavailable(logger, exception is OrbitalStorageException storage ? storage.ReasonCode : "orbital.storage-integrity");
                await Task.Delay(TimeSpan.FromMinutes(5), timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal static (DateTimeOffset Due, DateTimeOffset End) NextPollWindow(DateTimeOffset now, DateTimeOffset? floor, TimeSpan phase)
    {
        var eligible = floor is { } next && next > now ? next : now;
        var bucket = (int)phase.TotalSeconds % 40;
        var minute = bucket < 20 ? 5 + bucket : 15 + bucket;
        var slot = new DateTimeOffset(eligible.Year, eligible.Month, eligible.Day, eligible.Hour, minute, 0, TimeSpan.Zero);
        var duration = minute is 24 or 54 ? TimeSpan.FromMinutes(1) : SlotTolerance;
        if (eligible >= slot + duration)
        {
            slot = slot.AddHours(1);
        }
        return (eligible > slot ? eligible : slot, slot + duration);
    }

    [LoggerMessage(7780, LogLevel.Warning, "Space-Track refresh is unavailable ({ReasonCode}).")]
    private static partial void ConfigurationMissing(ILogger logger, string reasonCode);

    [LoggerMessage(7781, LogLevel.Warning, "Space-Track refresh halted at {SinceUtc} (HTTP {Status}); operator resume required.")]
    private static partial void ProviderHalted(ILogger logger, string sinceUtc, int? status);

    [LoggerMessage(7782, LogLevel.Information, "Space-Track GP poll completed with {Outcome}.")]
    private static partial void PollCompleted(ILogger logger, string outcome);

    [LoggerMessage(7783, LogLevel.Warning, "Space-Track store is unavailable ({ReasonCode}).")]
    private static partial void StorageUnavailable(ILogger logger, string reasonCode);
}
