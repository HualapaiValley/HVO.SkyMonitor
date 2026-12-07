using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public static class SmallBodyServiceCollectionExtensions
{
    /// <summary>Registers optional small-body infrastructure. The host's automation runner supplies scheduled occurrences.</summary>
    public static IServiceCollection AddSmallBodyEphemeris(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<SmallBodyOptions>().Bind(configuration.GetSection(SmallBodyOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(nameof(SmallBodyAcquisitionClient), static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                Credentials = null,
                PreAuthenticate = false,
                ActivityHeadersPropagator = null,
                MaxResponseHeadersLength = 32,
                MaxResponseDrainSize = 0,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 1
            });
        services.TryAddSingleton<ISmallBodyAcquisitionClient>(static provider => new SmallBodyAcquisitionClient(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(SmallBodyAcquisitionClient)),
            provider.GetRequiredService<IOptions<SmallBodyOptions>>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(static provider => new SmallBodySnapshotStore(RawRoot(provider),
            provider.GetRequiredService<IOptions<SmallBodyOptions>>().Value.Enabled, provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<ISmallBodySnapshotStore>(static provider => provider.GetRequiredService<SmallBodySnapshotStore>());
        services.TryAddSingleton<ISmallBodySnapshotReader>(static provider => provider.GetRequiredService<SmallBodySnapshotStore>());
        services.TryAddSingleton(static provider => new SmallBodyRefreshJournal(RawRoot(provider)));
        services.TryAddSingleton<ISmallBodyTimeDataResolver>(static provider => new SmallBodyTimeDataResolver(
            provider.GetService<CameraAgentManagedTimeDataStore>() ??
                new CameraAgentManagedTimeDataStore(Path.Combine(RawRoot(provider), CameraAgentManagedTimeDataStore.DirectoryName)),
            provider.GetRequiredService<IOptions<SmallBodyOptions>>(), CameraAgentPinnedOrbitalTimeSource.BundledDirectory));
        services.TryAddSingleton(static provider => new SmallBodyRefreshService(provider.GetRequiredService<SmallBodySnapshotStore>(),
            provider.GetRequiredService<SmallBodyRefreshJournal>(), provider.GetRequiredService<ISmallBodyAcquisitionClient>(),
            provider.GetRequiredService<DeploymentLocation.IDeploymentLocationStore>(), provider.GetRequiredService<IOptions<SmallBodyOptions>>(),
            provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<SmallBodyObservingService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILocalAutomationPeriodicTaskAdapter, SmallBodyAutomationAdapter>());
        services.AddHostedService<SmallBodyStartup>();
        services.AddHealthChecks().AddCheck<SmallBodyHealth>("small-body-ephemeris", tags: ["optional"]);
        return services;
    }

    private static string RawRoot(IServiceProvider provider) =>
        provider.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.RawIngressRoot;

    private sealed class SmallBodyStartup(SmallBodyRefreshService refresh, ISmallBodyTimeDataResolver timeData,
        IOptions<SmallBodyOptions> options, TimeProvider clock) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await refresh.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (options.Value.Enabled)
            {
                var now = clock.GetUtcNow();
                await timeData.ResolveAsync(new OrbitalUtcInterval(now, now), cancellationToken).ConfigureAwait(false);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SmallBodyHealth(SmallBodyRefreshService refresh) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            var status = await refresh.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!status.Enabled)
                return HealthCheckResult.Healthy(status.Reason);
            if (status.Reason == nameof(SmallBodyRefreshOutcome.StorageUnavailable))
                return HealthCheckResult.Degraded(status.Reason);
            if (status.WatchlistCount == 0)
                return HealthCheckResult.Healthy(status.Reason);

            return status.Reason is not (nameof(SmallBodyRefreshOutcome.Interrupted) or
                    nameof(SmallBodyRefreshOutcome.Halted) or nameof(SmallBodyRefreshOutcome.AllFailed) or nameof(SmallBodyRefreshOutcome.ObserverMismatch)) &&
                status.ObserverBindingMatchesCurrentSite && status.ProviderHalt is null &&
                status.PerObjectSummary.All(static body => body.Freshness == SmallBodyFreshness.Fresh && body.LastErrorReason is null)
                ? HealthCheckResult.Healthy(status.Reason) : HealthCheckResult.Degraded(status.Reason);
        }
    }
}
