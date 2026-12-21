using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Calibration;
using HVO.SkyMonitor.CameraAgent.Common.Logging;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.AgentCore;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.Common.Configuration;

public sealed partial class CameraAgentConfigurationInitializer(
    ICameraAgentConfigurationLoader loader,
    ICameraAgentConfigurationAccessor accessor,
    ICaptureProcessingPipelineFactory pipelineFactory,
    ILogger<CameraAgentConfigurationInitializer> logger,
    SqliteCaptureScheduleStore? scheduleStore = null,
    SqliteCalibrationLibraryStore? calibrationLibrary = null,
    SqliteNamedRigProfileStore? namedRigProfiles = null,
    DeploymentLocation.IDeploymentLocationStore? deploymentLocationStore = null,
    IHostApplicationLifetime? hostLifetime = null,
    Func<CameraModuleConfig, CancellationToken, Task>? applyProductDefaults = null,
    Func<CancellationToken, Task>? seedNightlyDefaults = null,
    IProcessingGraphOperations? graphs = null) : IHostedService
{
    private readonly ICameraAgentConfigurationLoader _loader = loader;
    private readonly ICameraAgentConfigurationAccessor _accessor = accessor;
    private readonly ICaptureProcessingPipelineFactory _pipelineFactory = pipelineFactory;
    private readonly ILogger<CameraAgentConfigurationInitializer> _logger = logger;
    private readonly SqliteCaptureScheduleStore? _scheduleStore = scheduleStore;
    private readonly SqliteCalibrationLibraryStore? _calibrationLibrary = calibrationLibrary;
    private readonly SqliteNamedRigProfileStore? _namedRigProfiles = namedRigProfiles;

    private CameraModuleConfig StartupProfile(CameraModuleConfig configuration)
        => configuration.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack && graphs is not null
            ? graphs.ExpandConfiguredProfile(configuration)
            : configuration;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Optional product initialization failures must leave capture available; no exception detail is exposed.")]
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var config = await _loader.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (_accessor.IsConfigured) return;
        if (deploymentLocationStore is { } locations &&
            (locations.Active is null || !locations.RecentRetainedEvidenceReady)) return;
        // Schedule/calibration initialization can reconcile retained raw evidence.
        // Keep that work after Kestrel startup; the host-owned service calls this
        // again after ApplicationStarted, before publishing capture configuration.
        if (hostLifetime is not null && !hostLifetime.ApplicationStarted.IsCancellationRequested) return;
        // A real edit can arrive between the initial background result and this
        // capture initialization. Join a fresh, bounded-snapshot reconciliation
        // instead of leaving capture unpublished until the daily timer fires.
        if (deploymentLocationStore?.RequiresDeploymentLocationReconciliation == true)
            config = await _loader.LoadForRetainedIntegrityScrubAsync(cancellationToken).ConfigureAwait(false);
        _pipelineFactory.SetFilePipeline(config.Pipeline);
        if (_scheduleStore is not null)
        {
            var schedule = await _scheduleStore.InitializeAsync(config,
                configuration => _pipelineFactory.CreateBootstrapGraph(StartupProfile(configuration)).DisposeSteps(), cancellationToken).ConfigureAwait(false);
            if (_namedRigProfiles is not null)
            {
                var startupSelection = (await _namedRigProfiles.GetAsync(cancellationToken).ConfigureAwait(false)).Selection;
                _namedRigProfiles.SnapshotStartupPendingSelection(startupSelection);
                if (startupSelection.PendingRevisionId is null)
                    _ = await _namedRigProfiles.ImportActiveAsync(schedule.ActiveRevision, cancellationToken).ConfigureAwait(false);
            }
            config = schedule.ActiveRevision.Profile.ApplyTo(config);
            FileCameraAgentConfigurationLoader.ValidateConfig(config);
            if (!string.Equals(LocalCaptureProfileContract.ComputeEffectiveSha256(config),
                schedule.ActiveRevision.ProfileSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The active capture profile hash does not match the runtime configuration.");
            if (_namedRigProfiles is not null)
            {
                var catalog = await _namedRigProfiles.GetAsync(cancellationToken).ConfigureAwait(false);
                var active = catalog.Revisions.SingleOrDefault(revision => revision.RevisionId == catalog.Selection.ActiveRevisionId);
                if (active is null || !SqliteCaptureScheduleStore.SameEquipment(schedule.ActiveRevision.Profile,
                    active.Module, active.Rig))
                    throw new InvalidDataException("The active named rig differs from the active capture profile.");
            }
        }
        if (_calibrationLibrary is not null)
        {
            await _calibrationLibrary.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        var expanded = StartupProfile(config);
        var graph = _scheduleStore is null ? _pipelineFactory.CreateBootstrapGraph(expanded) : _pipelineFactory.CreateActiveProfileGraph(expanded);
        _pipelineFactory.RecordStartupPresentationOmissions(graph);
        graph.DisposeSteps();
        try
        {
            if (applyProductDefaults is not null)
                await applyProductDefaults(config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            NightlyPresetsUnavailable(_logger, exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        _accessor.SetConfiguration(config);
        _logger.ConfigurationInitialized(config.ModuleType);

        try
        {
            if (seedNightlyDefaults is not null)
                await seedNightlyDefaults(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            NightlySeedUnavailable(_logger, exception);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(11304, LogLevel.Warning, "Installer nightly product presets could not be resolved. Capture configuration can still be used.")]
    private static partial void NightlyPresetsUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(11305, LogLevel.Warning, "Installer nightly automation defaults could not be saved. Seeding will retry on the next start.")]
    private static partial void NightlySeedUnavailable(ILogger logger, Exception exception);
}
