using System.Collections.Immutable;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture;

/// <summary>
/// Persists a Silo-layout instance's first-boot pause before its capture service ever starts (#1966; cutover contract
/// 8.1). The installer runs CameraAgent once in this mode, with the instance's own state mounts and settings but no web
/// host, camera module or capture loop: it creates the raw-ingress journal, whose schema transaction writes the pause,
/// and reports the durable status. A retry over the state it left is idempotent; any other existing state is refused.
/// </summary>
public static class FirstBootStateInitializer
{
    public const string Argument = "--hvo-initialize-first-boot-state";

    public static async Task<FirstBootPauseStatus> InitializeAsync(
        CameraAgentHostOptions options, IConfiguration configuration, FirstBootPauseIdentity seed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(seed);
        var section = configuration.GetSection("CameraAgent:Silo");
        var silo = section.Exists() ? SiloInstalledSettings.Read(section) : null;
        if (silo is not { WriterGeneration: > 1 })
            return await InitializeAsync(options.RawIngressRoot, options.RawIngressSqliteBusyTimeoutSeconds, seed, cancellationToken)
                .ConfigureAwait(false);

        var root = Path.Combine(Path.GetFullPath(options.RawIngressRoot), ".silo");
        if (!Directory.Exists(root))
            throw new InvalidDataException("The recovered Silo writer State is missing.");
        using var state = SiloStateRoot.Acquire(root);
        _ = SiloLocalGenerationAuthority.Read(state.Root, silo.Binding, silo.WriterGeneration, silo.WriterAuthoritySha256);
        return await InitializeRecoveryAsync(options, seed, silo.WriterGeneration, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<FirstBootPauseStatus> InitializeAsync(
        string rawIngressRoot,
        int busyTimeoutSeconds,
        FirstBootPauseIdentity seed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var journalDirectory = Path.Combine(Path.GetFullPath(rawIngressRoot), "journal");
        Directory.CreateDirectory(journalDirectory);
        var databasePath = Path.Combine(journalDirectory, "raw-ingress.db");
        await new SqliteRawCaptureJournal(databasePath, busyTimeoutSeconds, firstBootPause: seed)
            .InitializeAsync(cancellationToken).ConfigureAwait(false);
        var status = await new SqliteCaptureControlStore(databasePath, busyTimeoutSeconds, TimeProvider.System)
            .ReadFirstBootPauseAsync(seed, cancellationToken).ConfigureAwait(false);
        if (!status.Seeded || status.Resumed || status.State != "paused" || status.Version != 1 || !status.InForce)
            throw new InvalidDataException("The capture state is not the new instance's first-boot pause.");
        return status;
    }

    internal static async Task<FirstBootPauseStatus> InitializeRecoveryAsync(
        CameraAgentHostOptions options, FirstBootPauseIdentity seed, long generation, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(generation, 2);
        var databasePath = Path.Combine(Path.GetFullPath(options.RawIngressRoot), "journal", "raw-ingress.db");
        if (!File.Exists(databasePath))
            throw new InvalidDataException("The recovered capture-control journal is missing.");
        var floor = SiloGenerationWitnessRecord.FirstIdentity(generation);
        var store = new SqliteCaptureControlStore(databasePath, options.RawIngressSqliteBusyTimeoutSeconds, TimeProvider.System);
        var before = await store.ReadFirstBootPauseAsync(seed, cancellationToken, readOnly: true).ConfigureAwait(false);
        if (before.Version >= floor && (before.Version != floor || !before.Seeded || !before.InForce || before.Resumed || before.State != "paused"))
            throw new InvalidDataException("The capture-control journal already reached this recovery generation.");
        await HoldProvidersAsync(options, seed, cancellationToken).ConfigureAwait(false);
        await store.SeedRecoveryPauseAsync(seed, floor, cancellationToken).ConfigureAwait(false);
        var status = await store.ReadFirstBootPauseAsync(seed, cancellationToken).ConfigureAwait(false);
        if (!status.Seeded || status.Resumed || status.State != "paused" || status.Version != floor || !status.InForce)
            throw new InvalidDataException("The recovered writer does not hold its new capture-control pause.");
        return status;
    }

    private static async Task HoldProvidersAsync(CameraAgentHostOptions options, FirstBootPauseIdentity seed, CancellationToken cancellationToken)
    {
        using var orbital = new SqliteOrbitalElementsStore(OrbitalElementsServiceCollectionExtensions.CreateStoreSettings(options),
            TimeProvider.System, NullLogger<SqliteOrbitalElementsStore>.Instance);
        await orbital.HoldAfterRecoveryAsync(cancellationToken).ConfigureAwait(false);

        using var weather = new SqliteSwpcStore(SpaceWeatherServiceCollectionExtensions.CreateStoreSettings(options),
            NullLogger<SqliteSwpcStore>.Instance);
        var now = DateTimeOffset.UtcNow;
        var state = await weather.ReadAsync(now, cancellationToken).ConfigureAwait(false);
        if (state.ProviderHalt is not null)
            return;
        var result = await weather.ChangeHaltAsync(new SwpcHaltCommand(seed.Id, state.Revision, now,
            new(null, new("space-weather.recovery-provider-authority-unknown", now)),
            state.Products.ToImmutableDictionary(static item => item.Key, static item => item.Value.Checkpoint)),
            cancellationToken).ConfigureAwait(false);
        if (result.View.ProviderHalt is null)
            throw new InvalidDataException("The space-weather provider could not be held during recovery.");
    }
}
