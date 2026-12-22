using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using Microsoft.Extensions.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal sealed class ProcessingGraphOperationsCoordinator :
    IProcessingGraphOperations,
    IDisposable
{
    private const string ConfiguredGraphName = "configured-basic";
    internal const string VirtualSkySceneCompatibilityGraphName = "virtualsky-scene-compatibility";
    internal const string VirtualSkySharedFitCompatibilityGraphName = "virtualsky-shared-fit-compatibility";
    internal const string AstrometryConsumerCompatibilityGraphName = "astrometry-consumer-compatibility";
    private static readonly HashSet<string> LocalPolicyStepAliases = new(
        ["Storage", "Telemetry"],
        StringComparer.OrdinalIgnoreCase);
    internal static string LocalPolicyNodeDescription => string.Join(
        " and ",
        LocalPolicyStepAliases.Order(StringComparer.OrdinalIgnoreCase));
    private const string SceneContentGraphName = "scene-content";
    private const string RetiredPresentationGraphName = "retired-presentation-projection";
    private readonly ICaptureProcessingPipelineFactory _pipelineFactory;
    private readonly SqliteCaptureProcessingStore _store;
    private readonly ProcessingGraphExecutionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ProcessingReplayWakeup _replayWakeup;
    private readonly ICameraAgentConfigurationAccessor? _configurationAccessor;
    private readonly Func<CameraModuleConfig?>? _currentCaptureProfile;
    private readonly Func<IAstrometricCatalogSource?>? _astrometricCatalog;
    private readonly ICenteredExposureGraphExtension[] _centeredExtensions;
    /// <summary>
    /// Serializes configured-basic refreshes (<see cref="EnsureConfiguredBasicAsync"/>) so a single pipeline identity
    /// compiles and persists exactly once. Lock order (see <see cref="RawIngressLifecycleLock"/>): callers that hold
    /// the raw-ingress lifecycle lock may acquire this gate (raw-ingress accept and recovery binding call
    /// <see cref="PrepareLiveExecutionAsync"/> under the lifecycle lock), so this gate must never be held while
    /// waiting for the lifecycle lock.
    /// </summary>
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private CameraModuleConfig? _baseConfiguration;
    private string? _configuredPipelineIdentity;
    private bool _configuredPipelineRetained;
    private string[]? _configuredPresentationOmissions;
    private SupersessionCheck? _supersessionCheck;
    private SceneCompatibilityCandidate? _sceneCompatibilityCandidate;
    private SceneCompatibilityCandidate? _sceneContentCandidate;
    private readonly SceneContentSettings? _sceneContent;
    private string? _configuredModuleType;

    public ProcessingGraphOperationsCoordinator(
        ICaptureProcessingPipelineFactory pipelineFactory,
        SqliteCaptureProcessingStore store,
        IOptions<CameraAgentHostOptions> options,
        TimeProvider timeProvider,
        ProcessingReplayWakeup replayWakeup,
        ICameraAgentConfigurationAccessor? configurationAccessor = null,
        Func<CameraModuleConfig?>? currentCaptureProfile = null,
        IEnumerable<ICenteredExposureGraphExtension>? centeredExtensions = null,
        Func<IAstrometricCatalogSource?>? astrometricCatalog = null,
        SceneContentSettings? sceneContent = null)
    {
        _pipelineFactory = pipelineFactory;
        _store = store;
        _options = options.Value.ProcessingGraphs;
        _timeProvider = timeProvider;
        _replayWakeup = replayWakeup;
        _configurationAccessor = configurationAccessor;
        _currentCaptureProfile = currentCaptureProfile;
        _astrometricCatalog = astrometricCatalog;
        _sceneContent = sceneContent;
        _centeredExtensions = centeredExtensions?.ToArray() ?? [];
    }

    public CameraModuleConfig ExpandConfiguredProfile(CameraModuleConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.CenteredExposure is null) return configuration;

        var pipeline = configuration.Pipeline;
        foreach (var extension in _centeredExtensions) pipeline = extension.Configure(pipeline);
        return IProcessingGraphOperations.PrepareAuthoredDraft(configuration with { Pipeline = pipeline });
    }

    internal ValueTask<ProcessingGraphRegistryState> EnsureConfiguredBasicAsync(
        CameraModuleConfig configuration,
        CancellationToken cancellationToken)
        => EnsureConfiguredBasicAsync(configuration, retainedCapture: false, cancellationToken);

    private async ValueTask<ProcessingGraphRegistryState> EnsureConfiguredBasicAsync(
        CameraModuleConfig configuration,
        bool retainedCapture,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var sourceConfiguration = configuration;
        if (!retainedCapture) configuration = ExpandConfiguredProfile(sourceConfiguration);
        EnsureExplicitPipeline(configuration.Pipeline, allowRetainedPolicy: retainedCapture);
        await _configurationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!retainedCapture || sourceConfiguration.CenteredExposure is null)
                Volatile.Write(ref _baseConfiguration, sourceConfiguration);
            var pipelineIdentity = CaptureContractJson.ComputeCanonicalJsonSha256(configuration.Pipeline);
            if (string.Equals(_configuredPipelineIdentity, pipelineIdentity, StringComparison.Ordinal) &&
                _configuredPipelineRetained == retainedCapture &&
                string.Equals(_configuredModuleType, configuration.ModuleType, StringComparison.OrdinalIgnoreCase))
            {
                return await _store.ReadRegistryAsync(cancellationToken).ConfigureAwait(false);
            }
            var revisionName = pipelineIdentity[..16];
            var compilation = retainedCapture ? CaptureProcessingGraphCompilation.RetainedCapture : CaptureProcessingGraphCompilation.ActiveProfile;
            var revision = CreateRevisionSnapshot(
                configuration,
                ConfiguredGraphName,
                revisionName,
                _timeProvider.GetUtcNow(),
                ProcessingGraphRevisionLifecycle.Validated, compilation: compilation);
            var occupant = await _store.ReadRevisionIdByNameAsync(ConfiguredGraphName, revisionName, cancellationToken)
                .ConfigureAwait(false);
            if (occupant is not null && !string.Equals(occupant, revision.State.RevisionId, StringComparison.Ordinal))
            {
                // The persisted configured-basic revision for this pipeline configuration was compiled by an earlier
                // contract (for example schema-6 rows that predate output media types) and therefore has different
                // immutable identities. Revision rows are append-only, so supersede it under a deterministic name
                // derived from the current compiled contract instead of colliding on the unique (name, revision) pair.
                revision = CreateRevisionSnapshot(
                    configuration,
                    ConfiguredGraphName,
                    SupersededRevisionName(revisionName, revision.State),
                    _timeProvider.GetUtcNow(),
                    ProcessingGraphRevisionLifecycle.Validated, compilation: compilation);
            }
            EnsureLiveEligible(revision);
            var state = await _store.UpsertConfiguredBasicRevisionAsync(revision, cancellationToken,
                switchReferencePreset: !retainedCapture && configuration.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack).ConfigureAwait(false);
            if (!retainedCapture)
                Volatile.Write(ref _configuredPresentationOmissions, revision.PresentationOmissions.ToArray());
            _configuredPipelineIdentity = pipelineIdentity;
            _configuredPipelineRetained = retainedCapture;
            _configuredModuleType = configuration.ModuleType;
            return state;
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    internal ValueTask<(ProcessingLiveExecutionSeed Seed, CameraModuleConfig Configuration)> PrepareLiveExecutionAsync(
        CameraModuleConfig configuration,
        Guid captureId,
        Guid artifactId,
        DateTimeOffset acceptedUtc,
        CancellationToken cancellationToken)
        => PrepareLiveExecutionAsync(configuration, captureId, artifactId, acceptedUtc, retainedCapture: false, cancellationToken);

    internal ValueTask<(ProcessingLiveExecutionSeed Seed, CameraModuleConfig Configuration)> PrepareRecoveredLiveExecutionAsync(
        CameraModuleConfig configuration,
        Guid captureId,
        Guid artifactId,
        DateTimeOffset acceptedUtc,
        CancellationToken cancellationToken,
        string? revisionId = null)
        => PrepareLiveExecutionAsync(configuration, captureId, artifactId, acceptedUtc, retainedCapture: true, cancellationToken, revisionId);

    internal async ValueTask<ProcessingGraphRevisionSnapshot> SelectLiveRevisionAsync(
        CameraModuleConfig configuration,
        bool retainedCapture,
        CancellationToken cancellationToken,
        string? revisionId = null)
    {
        if (revisionId is null || configuration.CenteredExposure is null)
            _ = await EnsureConfiguredBasicAsync(configuration, retainedCapture, cancellationToken).ConfigureAwait(false);
        var revision = revisionId is null
            ? await _store.ReadActiveRevisionAsync(cancellationToken).ConfigureAwait(false)
            : await _store.ReadRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false);
        if (revision.State.ValidatedUtc is null)
            throw new ProcessingGraphStoreConflictException("A live capture requires a validated immutable graph revision.");
        EnsureLiveEligible(revision);
        if (revisionId is null)
            EnsureMeasurementProfile(revision.Pipeline, configuration);
        if (!retainedCapture && revisionId is null)
        {
            // New exposures can use the current projection of the graph. Recovery keeps the plan bound at admission.
            var compilation = CaptureProcessingGraphCompilation.ActiveProfile;
            var ordinaryCapture = configuration.CenteredExposure is null;
            var legacyScene = ordinaryCapture ? LegacyVirtualSkySceneGraph.FindLegacyScene(configuration, revision.Pipeline) : null;
            if (CaptureProcessingPipelineFactory.HasRetiredPresentationKinds(revision.Pipeline) ||
                legacyScene is not null || ordinaryCapture && revision.HasHistoricalAstrometryConsumerEdge())
            {
                (revision, compilation) = await ResolveLiveCompatibilityRevisionAsync(configuration, revision, legacyScene, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (_sceneContent?.Running is { } content)
                revision = await ResolveSceneContentRevisionAsync(configuration, revision, content, compilation, cancellationToken)
                    .ConfigureAwait(false);
        }

        // Pin the solver field independently of the operator's presentation limits.
        // The installer scene caps labels at 300, which omits useful plate constraints.
        if (!retainedCapture && revisionId is null &&
            configuration.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack)
            revision = revision with
            {
                CenteredPredictionOptions = new()
                {
                    MaximumMagnitude = CenteredStackPreset.CatalogMagnitude,
                    MaximumResults = AstrometricCatalogData.MaximumEntries
                }
            };

        // Binding runs before raw publication and during recovery. Preserve raw evidence and its immutable graph;
        // the standard lane checks current Storage policy before executing any nodes instead of refusing capture.
        return revision;
    }

    private async ValueTask<ProcessingGraphRevisionSnapshot> ResolveSceneContentRevisionAsync(
        CameraModuleConfig configuration,
        ProcessingGraphRevisionSnapshot source,
        SceneContentProfile profile,
        CaptureProcessingGraphCompilation compilation,
        CancellationToken cancellationToken)
    {
        var sourceId = source.State.RevisionId;
        var cached = Volatile.Read(ref _sceneContentCandidate);
        if (cached is null || cached.Search.SourceId != sourceId || cached.Compilation != compilation ||
            !ReferenceEquals(cached.Configuration, configuration))
        {
            var pipeline = SceneContentPipeline.Apply(source.Pipeline, profile);
            if (ReferenceEquals(pipeline, source.Pipeline)) return source;
            var effective = configuration with { Pipeline = pipeline };
            var expectations = new ConcurrentDictionary<string, ProcessingGraphRevisionSnapshot>(StringComparer.Ordinal);
            cached = new(configuration, compilation, new SceneCompatibilityRevisionSearch(SceneContentGraphName, sourceId, name =>
                expectations.GetOrAdd(name, revision => CreateSceneCompatibilitySnapshot(effective, SceneContentGraphName,
                    revision, compilation))));
            Volatile.Write(ref _sceneContentCandidate, cached);
        }
        var revision = await _store.EnsureSceneCompatibilityRevisionAsync(cached.Search, cancellationToken).ConfigureAwait(false);
        return configuration.CenteredExposure is null ? revision : revision with
        {
            CenteredPredictionOptions = CaptureProjectedSceneStager.ResolveOptions(configuration with { Pipeline = source.Pipeline }) ?? new()
        };
    }

    private async ValueTask<(ProcessingGraphRevisionSnapshot Revision, CaptureProcessingGraphCompilation Compilation)> ResolveLiveCompatibilityRevisionAsync(
        CameraModuleConfig configuration,
        ProcessingGraphRevisionSnapshot source,
        CaptureProcessingStepConfig? legacyScene,
        CancellationToken cancellationToken)
    {
        var sourceId = source.State.RevisionId;
        var cached = Volatile.Read(ref _sceneCompatibilityCandidate);
        if (cached is null || cached.Search.SourceId != sourceId || !ReferenceEquals(cached.Configuration, configuration))
        {
            var retiredPresentation = CaptureProcessingPipelineFactory.HasRetiredPresentationKinds(source.Pipeline);
            var (graphName, pipeline) = legacyScene is null
                ? (AstrometryConsumerCompatibilityGraphName, source.Pipeline)
                : DeriveSceneCompatibilityPipeline(source, legacyScene);
            if (retiredPresentation) graphName = RetiredPresentationGraphName;
            var migrated = configuration with { Pipeline = pipeline };
            var compilation = legacyScene is null
                ? CaptureProcessingGraphCompilation.RetainedCapture
                : CaptureProcessingGraphCompilation.ActiveProfile;
            if (legacyScene is null && !retiredPresentation && !CanUpgradeAstrometryConsumerPlan(migrated, source))
                return (source, CaptureProcessingGraphCompilation.ActiveProfile);

            var expectations = new ConcurrentDictionary<string, ProcessingGraphRevisionSnapshot>(StringComparer.Ordinal);
            cached = new(configuration, compilation, new SceneCompatibilityRevisionSearch(graphName, sourceId, name =>
                expectations.GetOrAdd(name, revision => CreateSceneCompatibilitySnapshot(migrated, graphName, revision, compilation))));
            Volatile.Write(ref _sceneCompatibilityCandidate, cached);
        }

        // Cache the compilation only. A previously skipped draft can be validated while the host is running.
        var revision = await _store.EnsureSceneCompatibilityRevisionAsync(cached.Search, cancellationToken).ConfigureAwait(false);
        return (revision, cached.Compilation);
    }

    private ProcessingGraphRevisionSnapshot CreateSceneCompatibilitySnapshot(
        CameraModuleConfig configuration, string graphName, string revision, CaptureProcessingGraphCompilation compilation)
    {
        var snapshot = CreateRevisionSnapshot(configuration, graphName, revision, _timeProvider.GetUtcNow(),
            ProcessingGraphRevisionLifecycle.Validated, compilation: compilation);
        EnsureLiveEligible(snapshot);
        return snapshot;
    }

    private bool CanUpgradeAstrometryConsumerPlan(
        CameraModuleConfig configuration, ProcessingGraphRevisionSnapshot source)
    {
        try
        {
            using var graph = new DisposableProcessingGraph(_pipelineFactory.CreateRetainedGraph(configuration));
            return source.MatchesPreviousAstrometryPlan(graph.Value);
        }
        catch (Exception exception) when (IsExpectedGraphValidationFailure(exception) || exception is InvalidOperationException)
        {
            // An unrelated compilation failure is still handled by the standard lane after raw admission.
            return false;
        }
    }

    internal async ValueTask EnsureLiveStoragePolicyAsync(CameraModuleConfig configuration, CancellationToken cancellationToken)
    {
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false) ?? configuration;
        CaptureStoragePolicy.EnsureMatchesProfile(configuration.Pipeline, profile.Pipeline);
    }

    private async ValueTask<(ProcessingLiveExecutionSeed Seed, CameraModuleConfig Configuration)> PrepareLiveExecutionAsync(
        CameraModuleConfig configuration,
        Guid captureId,
        Guid artifactId,
        DateTimeOffset acceptedUtc,
        bool retainedCapture,
        CancellationToken cancellationToken,
        string? revisionId = null)
    {
        var revision = await SelectLiveRevisionAsync(configuration, retainedCapture, cancellationToken, revisionId).ConfigureAwait(false);
        return PrepareBoundLiveExecution(configuration, captureId, artifactId, acceptedUtc, revision);
    }

    internal (ProcessingLiveExecutionSeed Seed, CameraModuleConfig Configuration) PrepareBoundLiveExecution(
        CameraModuleConfig configuration,
        Guid captureId,
        Guid artifactId,
        DateTimeOffset acceptedUtc,
        ProcessingGraphRevisionSnapshot revision)
    {
        var effectiveConfiguration = configuration with { Pipeline = revision.Pipeline };
        var executionId = GetLiveExecutionId(captureId, revision.State.RevisionId);
        var durableConfiguration = effectiveConfiguration with
        {
            Observatory = new ObservatoryLocation(0, 0, 0, "UTC"),
            DeploymentLocation = null,
            DeploymentLocationRedacted = true
        };
        var canonicalConfiguration = CanonicalBytes(durableConfiguration);
        return (new ProcessingLiveExecutionSeed(
            executionId,
            captureId,
            artifactId,
            revision,
            acceptedUtc,
            acceptedUtc,
            acceptedUtc.AddSeconds(_options.LiveDeadlineSeconds),
            acceptedUtc.AddSeconds(_options.LiveMaximumQueueAgeSeconds),
            canonicalConfiguration), effectiveConfiguration);
    }

    public async ValueTask<ProcessingGraphRegistryState> GetRegistryAsync(CancellationToken cancellationToken)
    {
        // Operators reconcile while acquisition is stopped. Expose the current profile's configured-basic source
        // without requiring a new capture or a host restart. Refresh preserves a Named active selection.
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        return profile is null
            ? await _store.ReadRegistryAsync(cancellationToken).ConfigureAwait(false)
            : await EnsureConfiguredBasicAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<CaptureProcessingPlanPreview?> ReadConfiguredPlanAsync(CancellationToken cancellationToken)
    {
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        return profile is null ? null : _pipelineFactory.PreviewActiveProfilePlan(ExpandConfiguredProfile(profile));
    }

    public async ValueTask<CaptureProcessingPlanPreview> PreviewRevisionAsync(
        CapturePipelineConfig pipeline, CancellationToken cancellationToken)
    {
        EnsureExplicitPipeline(pipeline);
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("A camera configuration must be initialized before previewing graph revisions.");
        cancellationToken.ThrowIfCancellationRequested();
        var authored = PrepareNamedDraft(profile, pipeline);
        CaptureStoragePolicy.EnsureMatchesProfile(authored.Pipeline, profile.Pipeline);
        var preview = _pipelineFactory.PreviewPlan(authored);
        cancellationToken.ThrowIfCancellationRequested();
        return preview;
    }

    internal async ValueTask<(string? IncompatibleRevisionId, string? CatalogMismatchRevisionId)> ReadRegisteredStackGraphStatusAsync(
        CameraModuleConfig configuration, MeasuredAstrometryCatalogSelection? installedPin, CancellationToken cancellationToken)
    {
        var revision = await _store.ReadActiveCustomRevisionAsync(cancellationToken).ConfigureAwait(false);
        if (revision is null) return default;

        var id = revision.State.RevisionId;
        try
        {
            EnsureMeasurementProfile(revision.Pipeline, configuration);
        }
        catch (ProcessingGraphStoreConflictException)
        {
            return (id, null);
        }

        var mismatch = installedPin is not null &&
            !await CenteredStackPreset.MatchesCatalogAsync(CenteredStackPreset.ReadCatalogPins(revision.Pipeline.Steps), installedPin,
                _astrometricCatalog?.Invoke(), cancellationToken).ConfigureAwait(false);
        return (null, mismatch ? id : null);
    }

    internal async ValueTask<string?> FindActiveStoragePolicyMismatchAsync(CancellationToken cancellationToken)
    {
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        if (profile is null) return null;
        var registry = await GetRegistryAsync(cancellationToken).ConfigureAwait(false);
        // Configured-basic follows the profile automatically; only a Named selection needs operator reconciliation.
        if (registry.Mode == ProcessingGraphRegistryMode.ConfiguredBasic) return null;
        var revision = await _store.ReadRevisionAsync(registry.ActiveRevisionId, cancellationToken).ConfigureAwait(false);
        try
        {
            CaptureStoragePolicy.EnsureMatchesProfile(revision.Pipeline, profile.Pipeline);
            return null;
        }
        catch (ValidationException exception) when (exception.Message == CaptureStoragePolicy.RejectionMessage)
        {
            return revision.State.RevisionId;
        }
    }

    /// <summary>
    /// Reports a Named active revision whose stored node plans no longer match what this build compiles from the same
    /// pipeline, typically a revision compiled before an upgrade. Live work bound to it can never run, so the standard
    /// lane abandons each capture until an operator activates a compatible revision or rolls back to configured-basic.
    /// Configured-basic is recompiled from configuration at startup and is never reported. The comparison is the one the
    /// standard lane applies to each execution, and its result is cached per revision and base configuration.
    /// </summary>
    internal async ValueTask<ProcessingActiveRevisionSupersession?> FindSupersededActiveRevisionAsync(
        CancellationToken cancellationToken, CaptureProcessingState? processingState = null)
    {
        var baseConfiguration = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        if (baseConfiguration is null) return null;
        var registry = await EnsureConfiguredBasicAsync(baseConfiguration, cancellationToken).ConfigureAwait(false);
        if (registry.Mode != ProcessingGraphRegistryMode.Named)
        {
            if (Volatile.Read(ref _configuredPresentationOmissions) is { } configured)
                processingState?.SetPresentationOmissions([.. configured]);
            return null;
        }
        var cached = Volatile.Read(ref _supersessionCheck);
        if (cached is not null &&
            string.Equals(cached.RevisionId, registry.ActiveRevisionId, StringComparison.Ordinal) &&
            ReferenceEquals(cached.BaseConfiguration, baseConfiguration))
        {
            processingState?.SetPresentationOmissions(cached.PresentationOmissions);
            return cached.Result;
        }
        var revision = await _store.ReadRevisionAsync(registry.ActiveRevisionId, cancellationToken).ConfigureAwait(false);
        var stored = revision.Nodes.ToDictionary(static node => node.NodeId, StringComparer.Ordinal);
        ProcessingActiveRevisionSupersession? result = null;
        using var graph = new DisposableProcessingGraph(
            _pipelineFactory.CreateRetainedGraph(baseConfiguration with { Pipeline = revision.Pipeline }));
        foreach (var node in graph.Value.LoadedPipeline is null ? graph.Value.Nodes : [])
        {
            if (stored.TryGetValue(node.Id, out var storedNode) &&
                !string.Equals(storedNode.PlanSha256, node.PlanSha256, StringComparison.Ordinal))
            {
                result = new ProcessingActiveRevisionSupersession(
                    revision.State.RevisionId, node.Id, storedNode.PlanSha256, node.PlanSha256);
                break;
            }
        }
        var omissions = graph.Value.PresentationOmissions;
        processingState?.SetPresentationOmissions(omissions);
        Volatile.Write(ref _supersessionCheck, new SupersessionCheck(registry.ActiveRevisionId, baseConfiguration, result, omissions));
        return result;
    }

    internal void NotifyLiveWorkAccepted() => _replayWakeup.SignalLiveWork();

    internal void NotifyLiveWorkChanged() => _replayWakeup.Signal();

    public ValueTask<ProcessingGraphRevisionState> CreateRevisionAsync(
        string name,
        string revision,
        CapturePipelineConfig pipeline,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => CreateRevisionFromSourceAsync(name, revision, pipeline, null, idempotencyKey, actor, reason, cancellationToken);

    public async ValueTask<ProcessingGraphRevisionState> CreateRevisionFromSourceAsync(
        string name, string revision, CapturePipelineConfig pipeline, ProcessingGraphNodeVersions? sourceVersions,
        string idempotencyKey, string actor, string? reason, CancellationToken cancellationToken)
    {
        ValidateRevisionName(name, nameof(name));
        ValidateRevisionName(revision, nameof(revision));
        EnsureExplicitPipeline(pipeline);
        var baseConfiguration = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "A camera configuration must be initialized before named processing graph revisions can be created.");
        return await CreateRevisionAsync(
            baseConfiguration, name, revision, pipeline, idempotencyKey, actor, reason, cancellationToken, sourceVersions)
            .ConfigureAwait(false);
    }

    public async ValueTask<(ProcessingGraphRevisionState Revision, MeasuredAstrometryCatalogSelection Selection)>
        CreateReferenceAstrometryRevisionAsync(
            string basisRevisionId, string revision, double? referenceMagnitude,
            string idempotencyKey, string actor, string? reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basisRevisionId);
        ValidateRevisionName(revision, nameof(revision));
        ReferenceAstrometryPreset.ValidateMagnitude(referenceMagnitude);
        var requestSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(
            new { basisRevisionId, revision, referenceMagnitude, actor, reason });
        if (await _store.ReadReferenceAstrometryCreationAsync(
                idempotencyKey, requestSha256, actor, reason, cancellationToken).ConfigureAwait(false) is { } receipt)
        {
            var selection = ReferenceAstrometryPreset.ReadSelection(receipt.Revision.Pipeline);
            if (receipt.Legacy)
            {
                var legacyBasis = await _store.ReadRevisionAsync(basisRevisionId, cancellationToken).ConfigureAwait(false);
                if (receipt.Revision.State.Revision != revision || !ReferenceAstrometryPreset.MatchesLegacyCreation(
                        legacyBasis.Pipeline, referenceMagnitude, receipt.Revision.Pipeline, selection))
                    throw new ProcessingGraphStoreConflictException("The idempotency key was used for a different command.");
            }
            return (receipt.Revision.State, selection);
        }

        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("A camera profile must be initialized before configuring astrometry.");
        EnsureReferenceAstrometryPresetMode(profile);
        if (referenceMagnitude is null && !string.Equals(profile.ModuleType, "VirtualSky", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An explicit reference magnitude is required for this camera.", nameof(referenceMagnitude));
        EnsureReferenceAstrometryReadout(profile.Rig);
        var basis = await _store.ReadRevisionAsync(basisRevisionId, cancellationToken).ConfigureAwait(false);
        var legacyScene = LegacyVirtualSkySceneGraph.FindLegacyScene(profile, basis.Pipeline);
        // Use the capture-compatible producers while keeping the caller's immutable basis in the receipt.
        var basisPipeline = legacyScene is null ? basis.Pipeline : DeriveSceneCompatibilityPipeline(basis, legacyScene).Pipeline;
        basisPipeline = basisPipeline with
        {
            DependencyPolicy = CapturePipelineDependencyPolicies.ForLoadedPolicy(basisPipeline.DependencyPolicy)
        };
        var (pipeline, _) = await ReferenceAstrometryPreset.ApplyAsync(
            basisPipeline, referenceMagnitude, _astrometricCatalog?.Invoke(), cancellationToken, basis).ConfigureAwait(false);
        var snapshot = CreateRevisionSnapshot(profile with { Pipeline = pipeline },
            ReferenceAstrometryPreset.GraphName, revision, _timeProvider.GetUtcNow());
        var committed = await _store.InsertReferenceAstrometryRevisionAsync(
            snapshot, idempotencyKey, actor, reason, requestSha256, (candidate, durableProfile) =>
            {
                var current = durableProfile?.ApplyTo(profile) ?? _currentCaptureProfile?.Invoke() ?? profile;
                EnsureReferenceAstrometryPresetMode(current);
                CaptureStoragePolicy.EnsureMatchesProfile(candidate.Pipeline, current.Pipeline);
                if (current.Rig != profile.Rig)
                    EnsureReferenceAstrometryReadout(current.Rig);
            }, cancellationToken).ConfigureAwait(false);
        // A concurrent retry can commit another selection before this transaction starts.
        return (committed.State, ReferenceAstrometryPreset.ReadSelection(committed.Pipeline));
    }

    internal async ValueTask<ProcessingGraphRevisionState> CreateRevisionAsync(
        CameraModuleConfig baseConfiguration,
        string name,
        string revision,
        CapturePipelineConfig pipeline,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken,
        ProcessingGraphNodeVersions? sourceVersions = null)
    {
        ValidateRevisionName(name, nameof(name));
        ValidateRevisionName(revision, nameof(revision));
        EnsureExplicitPipeline(pipeline);
        var profile = await ReadCurrentProfileAsync(baseConfiguration, cancellationToken).ConfigureAwait(false) ?? baseConfiguration;
        var authored = PrepareNamedDraft(profile, pipeline);
        var snapshot = CreateRevisionSnapshot(authored, name, revision, _timeProvider.GetUtcNow());
        sourceVersions?.EnsureRetainedProducers(snapshot.ReadNodeVersions());
        return await _store.InsertNamedRevisionAsync(snapshot, idempotencyKey, actor, reason, cancellationToken,
            candidate => CaptureStoragePolicy.EnsureMatchesProfile(candidate.Pipeline,
                (_currentCaptureProfile?.Invoke() ?? profile).Pipeline)).ConfigureAwait(false);
    }

    public async ValueTask<ProcessingGraphRegistryState> ActivateRevisionAsync(
        string revisionId,
        long expectedVersion,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        using var activity = ProcessingGraphOperationsTelemetry.ActivitySource.StartActivity("processing-graph.activate");
        activity?.SetTag("processing_graph.revision_id", revisionId);
        EnsureLiveEligible(await _store.ReadRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false));
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        var rawGate = RawIngressLifecycleLock.ForRoot(_store.StorageRoot);
        await rawGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await _store.ActivateRevisionAsync(
                revisionId, expectedVersion, idempotencyKey, actor, reason, cancellationToken,
                (revision, preset, token) => EnsureCurrentRevisionPlansAsync(revision, profile, preset, token)).ConfigureAwait(false);
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
            return state;
        }
        finally
        {
            rawGate.Release();
        }
    }

    public async ValueTask<ProcessingGraphRegistryState> RollbackRevisionAsync(
        string revisionId,
        long expectedVersion,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        using var activity = ProcessingGraphOperationsTelemetry.ActivitySource.StartActivity("processing-graph.rollback");
        activity?.SetTag("processing_graph.target_revision_id", revisionId);
        EnsureLiveEligible(await _store.ReadRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false));
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        var rawGate = RawIngressLifecycleLock.ForRoot(_store.StorageRoot);
        await rawGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await _store.RollbackRevisionAsync(
                revisionId, expectedVersion, idempotencyKey, actor, reason, cancellationToken,
                (revision, preset, token) => EnsureCurrentRevisionPlansAsync(revision, profile, preset, token)).ConfigureAwait(false);
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
            return state;
        }
        finally
        {
            rawGate.Release();
        }
    }

    public async ValueTask<ProcessingGraphRevisionState> ValidateRevisionAsync(
        string revisionId,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        return await _store.ValidateRevisionAsync(revisionId, idempotencyKey, actor, reason, cancellationToken,
            revision =>
            {
                var current = _currentCaptureProfile?.Invoke() ?? profile ?? Volatile.Read(ref _baseConfiguration);
                CaptureStoragePolicy.EnsureMatchesProfile(revision.Pipeline, current?.Pipeline);
                if (current is not null)
                    EnsureMeasurementProfile(revision.Pipeline, current);
            }).ConfigureAwait(false);
    }

    public ValueTask<ProcessingGraphRegistryState> RetireRevisionAsync(
        string revisionId,
        long expectedVersion,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => _store.RetireRevisionAsync(
            revisionId, expectedVersion, idempotencyKey, actor, reason, CreateRetirementCompatibilitySearchAsync, cancellationToken);

    private async ValueTask<SceneCompatibilityRevisionSearch?> CreateRetirementCompatibilitySearchAsync(
        ProcessingGraphRevisionSnapshot source,
        ProcessingGraphRevisionSnapshot candidate,
        CancellationToken cancellationToken)
    {
        var profile = await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false);
        var legacyScene = profile is null ? LegacyVirtualSkySceneGraph.FindLegacyScene(source.Pipeline)
            : LegacyVirtualSkySceneGraph.FindLegacyScene(profile, source.Pipeline);
        var state = candidate.State;
        if (legacyScene is null &&
            (state.Name != AstrometryConsumerCompatibilityGraphName || !source.HasHistoricalAstrometryConsumerEdge()))
            return null;

        var (graphName, pipeline) = legacyScene is null
            ? (AstrometryConsumerCompatibilityGraphName, source.Pipeline)
            : DeriveSceneCompatibilityPipeline(source, legacyScene);
        var pipelineJson = CanonicalBytes(pipeline);
        if (state.Name != graphName || !candidate.PipelineJson.AsSpan().SequenceEqual(pipelineJson))
            return null;

        if (profile is not null)
        {
            var migrated = profile with { Pipeline = pipeline };
            var compilation = legacyScene is null
                ? CaptureProcessingGraphCompilation.RetainedCapture
                : CaptureProcessingGraphCompilation.ActiveProfile;
            if (legacyScene is null && !CanUpgradeAstrometryConsumerPlan(migrated, source))
                return null;
            return new(graphName, source.State.RevisionId,
                name => CreateSceneCompatibilitySnapshot(migrated, graphName, name, compilation));
        }

        // The live compiler records optional fit dependencies as supplementary for Storage and Telemetry.
        // A predecessor with required fit edges can still serve frozen history, but cannot be the fresh successor.
        if (candidate.HasHistoricalAstrometryConsumerEdge())
            return null;

        // Before a profile loads, use frozen derivation evidence. An earlier revision compiled under a
        // different plan cannot establish that the candidate would be skipped by the live compiler.
        return new(graphName, source.State.RevisionId, MatchesFrozen: stored =>
            stored.State.DefinitionIdentitySha256 == state.DefinitionIdentitySha256 &&
            stored.State.SharedPlanIdentitySha256 == state.SharedPlanIdentitySha256 &&
            stored.State.LocalPlanIdentitySha256 == state.LocalPlanIdentitySha256 &&
            stored.PipelineJson.AsSpan().SequenceEqual(pipelineJson) &&
            stored.DefinitionJson.AsSpan().SequenceEqual(candidate.DefinitionJson) &&
            stored.Nodes.SequenceEqual(candidate.Nodes) &&
            stored.State.RevisionId == ComputeRevisionId(stored.State.Name, stored.State.Revision,
                state.DefinitionIdentitySha256, state.SharedPlanIdentitySha256, state.LocalPlanIdentitySha256));
    }

    private static (string GraphName, CapturePipelineConfig Pipeline) DeriveSceneCompatibilityPipeline(
        ProcessingGraphRevisionSnapshot source, CaptureProcessingStepConfig legacyScene)
    {
        var sharedFit = LegacyVirtualSkySceneGraph.FindFitInSharedBranch(source.Pipeline, legacyScene);
        // The earlier scene successor remains bound to its historical captures.
        var graphName = sharedFit is null ? VirtualSkySceneCompatibilityGraphName : VirtualSkySharedFitCompatibilityGraphName;
        return (graphName, LegacyVirtualSkySceneGraph.Migrate(source, legacyScene, sharedFit));
    }

    public ValueTask<ProcessingReplaySubmissionResult> SubmitReplayAsync(
        ProcessingReplaySubmission submission,
        string idempotencyKey,
        string actor,
        CancellationToken cancellationToken)
        => SubmitReplayCoreAsync(submission, idempotencyKey, actor, cancellationToken);

    public ValueTask<IReadOnlyList<ProcessingGraphExecutionState>> ReadExecutionsAsync(
        ProcessingGraphExecutionClass? executionClass,
        int maximumCount,
        CancellationToken cancellationToken)
        => _store.ReadExecutionsAsync(executionClass, maximumCount, cancellationToken);

    public ValueTask<ProcessingGraphExecutionState?> ReadExecutionAsync(
        Guid executionId,
        CancellationToken cancellationToken)
        => _store.ReadExecutionAsync(executionId, cancellationToken);

    public ValueTask<ProcessingGraphExecutionDetail?> ReadExecutionDetailAsync(
        Guid executionId,
        CancellationToken cancellationToken)
        => _store.ReadExecutionDetailAsync(executionId, cancellationToken);

    public ValueTask<IReadOnlyDictionary<Guid, Guid>> ReadLiveExecutionIdsAsync(
        IReadOnlyList<Guid> captureIds, CancellationToken cancellationToken)
        => _store.ReadLiveExecutionIdsAsync(captureIds, cancellationToken);

    public ValueTask<Guid?> ReadLiveExecutionIdAsync(Guid captureId, CancellationToken cancellationToken)
        => _store.ReadLiveExecutionIdAsync(captureId, cancellationToken);

    public ValueTask<ProcessingGraphExecutionDetail?> ReadRunManifestAsync(
        Guid executionId, CancellationToken cancellationToken)
        => _store.ReadExecutionDetailAsync(executionId, cancellationToken, manifestOnly: true);

    public ValueTask<ProcessingGraphExecutionDetailWithRunManifest?> ReadExecutionDetailWithRunManifestAsync(
        Guid executionId, CancellationToken cancellationToken)
        => _store.ReadExecutionDetailWithRunManifestAsync(executionId, cancellationToken);

    public async ValueTask<CapturePipelineConfig?> ReadRevisionPipelineAsync(
        string revisionId,
        CancellationToken cancellationToken)
        => (await FindRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false))?.Pipeline;

    public async ValueTask<ProcessingGraphRevisionDefinition?> ReadRevisionDefinitionAsync(
        string revisionId, CancellationToken cancellationToken)
    {
        var snapshot = await FindRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null) return null;

        using var definition = JsonDocument.Parse(snapshot.DefinitionJson);
        return new(snapshot.State, snapshot.Pipeline, definition.RootElement.Clone());
    }

    private async ValueTask<ProcessingGraphRevisionSnapshot?> FindRevisionAsync(string revisionId, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.ReadRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    public async ValueTask<ProcessingGraphRevisionSource?> ReadRevisionSourceAsync(string revisionId, CancellationToken cancellationToken)
    {
        var snapshot = await FindRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null) return null;
        var pipeline = snapshot.Pipeline;
        if (CaptureProcessingPipelineFactory.HasRetiredPresentationKinds(pipeline) &&
            await ReadCurrentProfileAsync(null, cancellationToken).ConfigureAwait(false) is { } profile)
        {
            using var graph = new DisposableProcessingGraph(_pipelineFactory.CreateRetainedGraph(profile with { Pipeline = pipeline }));
            pipeline = graph.Value.LoadedPipeline ?? pipeline;
        }
        var versions = snapshot.ReadNodeVersions();
        if (pipeline.Steps.Any(step => versions.Find(step) is null))
            throw new InvalidDataException("A stored pipeline node has no corresponding producer in its canonical definition.");
        return new(snapshot.State, pipeline, versions);
    }

    /// <summary>
    /// Read-only accessor for the immutable revision body an evidence export projects: the canonical graph
    /// definition and the frozen plan already persisted for <paramref name="revisionId"/>. It writes nothing and
    /// changes no durable state.
    /// </summary>
    public ValueTask<ProcessingGraphRevisionSnapshot> ReadRevisionSnapshotAsync(
        string revisionId,
        CancellationToken cancellationToken)
        => _store.ReadRevisionAsync(revisionId, cancellationToken);

    public ValueTask<ProcessingGraphExecutionState> CancelReplayAsync(
        Guid executionId,
        string idempotencyKey,
        string actor,
        string? reason,
        CancellationToken cancellationToken)
        => _store.CancelReplayAsync(
            executionId, idempotencyKey, actor, reason, cancellationToken);

    private async ValueTask<ProcessingReplaySubmissionResult> SubmitReplayCoreAsync(
        ProcessingReplaySubmission submission,
        string idempotencyKey,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);
        ArgumentOutOfRangeException.ThrowIfEqual(submission.CaptureId, Guid.Empty);
        if (submission.PrimaryArtifactId == Guid.Empty || submission.Priority is < -1000 or > 1000 ||
            string.IsNullOrWhiteSpace(submission.TriggerKind) || submission.TriggerKind.Length > 64 ||
            submission.TriggerReference?.Length > 128)
        {
            throw new ArgumentException("The processing replay request is invalid.", nameof(submission));
        }
        var revision = await _store.ReadRevisionAsync(submission.GraphRevisionId, cancellationToken)
            .ConfigureAwait(false);
        if (revision.State.Lifecycle is ProcessingGraphRevisionLifecycle.Draft or ProcessingGraphRevisionLifecycle.Retired)
        {
            throw new ProcessingGraphStoreConflictException(
                "The selected processing graph revision is not eligible for replay.");
        }
        var source = await _store.ReadReplaySourceAsync(
            submission.CaptureId, submission.PrimaryArtifactId, cancellationToken).ConfigureAwait(false);
        var configuration = source.Configuration with { Pipeline = revision.Pipeline };
        var executionId = StableExecutionId(new
        {
            SchemaVersion = "cameraagent-processing-replay-execution-v1",
            IdempotencyKey = idempotencyKey,
            Actor = actor,
            CaptureId = submission.CaptureId.ToString("N"),
            ArtifactId = source.RawCapture.Manifest.Descriptor.Artifact.ArtifactId.ToString("N"),
            revision.State.RevisionId,
            submission.TriggerKind,
            submission.TriggerReference,
            submission.Priority
        });
        var result = await _store.InsertReplayAsync(
            submission,
            source,
            revision,
            executionId,
            CanonicalBytes(configuration),
            idempotencyKey,
            actor,
            cancellationToken,
            () => EnsureCompatibleRevisionPlans(revision, configuration)).ConfigureAwait(false);
        _replayWakeup.Signal();
        return result;
    }

    private async ValueTask<CameraModuleConfig?> ReadCurrentProfileAsync(CameraModuleConfig? fallback, CancellationToken cancellationToken)
    {
        if (_currentCaptureProfile?.Invoke() is { } profile) return profile;
        if (_configurationAccessor?.IsConfigured == true)
            return await _configurationAccessor.WaitForConfigurationAsync(cancellationToken).ConfigureAwait(false);
        return fallback ?? Volatile.Read(ref _baseConfiguration);
    }

    private async ValueTask EnsureCurrentRevisionPlansAsync(
        ProcessingGraphRevisionSnapshot revision, CameraModuleConfig? profile, bool referenceAstrometryPreset,
        CancellationToken cancellationToken)
    {
        var current = _currentCaptureProfile?.Invoke() ?? profile ?? Volatile.Read(ref _baseConfiguration)
            ?? throw new InvalidOperationException("A camera configuration must be initialized before selecting a processing revision.");
        CaptureStoragePolicy.EnsureMatchesProfile(revision.Pipeline, current.Pipeline);
        EnsureMeasurementProfile(revision.Pipeline, current);
        if (referenceAstrometryPreset)
            EnsureReferenceAstrometryReadout(current.Rig);
        EnsureCompatibleRevisionPlans(revision, current, allowRetiredPresentationProjection: true);
        if (referenceAstrometryPreset)
            await ReferenceAstrometryPreset.VerifySelectionAsync(
                revision.Pipeline, _astrometricCatalog?.Invoke(), cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureReferenceAstrometryPresetMode(CameraModuleConfig profile)
    {
        if (profile.CenteredExposure is not null)
            throw new ReferenceAstrometryPresetModeConflictException();
    }

    private static void EnsureReferenceAstrometryReadout(CameraRigConfig rig)
    {
        if ((rig.Readout?.PixelFormat ?? rig.Sensor.PixelFormat) is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16))
            throw new InvalidOperationException("Measured astrometry requires a linear 16-bit monochrome or Bayer readout.");
        var projection = RigProjectionContextFactory.Create(rig);
        // StellarSourceMeasurer requires at least 16 pixels per axis and has a lower pixel ceiling than the solver.
        const int minimumDimension = 16;
        if (projection.WidthPixels is < minimumDimension or > ProjectedSceneJson.MaximumDimensionPixels ||
            projection.HeightPixels is < minimumDimension or > ProjectedSceneJson.MaximumDimensionPixels ||
            (long)projection.WidthPixels * projection.HeightPixels > StellarDetector.MaximumSupportedPixels)
            throw new InvalidOperationException("The configured readout dimensions fall outside the measured astrometry recipe bounds.");
    }

    private CameraModuleConfig PrepareNamedDraft(CameraModuleConfig profile, CapturePipelineConfig pipeline)
    {
        var authored = IProcessingGraphOperations.PrepareAuthoredDraft(profile with { Pipeline = pipeline });
        EnsureMeasurementProfile(authored.Pipeline, profile);
        return authored;
    }

    private void EnsureMeasurementProfile(CapturePipelineConfig pipeline, CameraModuleConfig configuration)
    {
        if (_centeredExtensions.Any(static extension => extension is ExposureMeasurementGraphPlan))
            ExposureMeasurementGraphPlan.EnsureMatchesProfile(pipeline, configuration.CenteredExposure);
    }

    private void EnsureCompatibleRevisionPlans(ProcessingGraphRevisionSnapshot revision, CameraModuleConfig configuration,
        bool allowRetiredPresentationProjection = false)
    {
        CaptureProcessingGraph compiled;
        try
        {
            compiled = _pipelineFactory.CreateRetainedGraph(configuration with { Pipeline = revision.Pipeline });
        }
        catch (Exception exception) when (IsExpectedGraphValidationFailure(exception) || exception is InvalidOperationException)
        {
            throw new ProcessingGraphRevisionSupersededException(ProcessingGraphRevisionSupersededException.SafeMessage, exception);
        }
        using var graph = new DisposableProcessingGraph(compiled);
        if (!(allowRetiredPresentationProjection && graph.Value.LoadedPipeline is not null) && !revision.IsCompiledBy(graph.Value))
        {
            throw new ProcessingGraphRevisionSupersededException();
        }
    }

    private ProcessingGraphRevisionSnapshot CreateRevisionSnapshot(
        CameraModuleConfig configuration,
        string name,
        string revision,
        DateTimeOffset createdUtc,
        ProcessingGraphRevisionLifecycle lifecycle = ProcessingGraphRevisionLifecycle.Draft,
        ProcessingGraphDefinition? sourceDefinition = null,
        CaptureProcessingGraphCompilation compilation = CaptureProcessingGraphCompilation.Proposal)
    {
        using var graph = new DisposableProcessingGraph(compilation switch
        {
            CaptureProcessingGraphCompilation.ActiveProfile => _pipelineFactory.CreateActiveProfileGraph(configuration),
            CaptureProcessingGraphCompilation.RetainedCapture => _pipelineFactory.CreateRetainedGraph(configuration),
            _ when sourceDefinition is not null => _pipelineFactory.CreateGraph(configuration, sourceDefinition.Name, sourceDefinition.Revision),
            _ => _pipelineFactory.CreateGraph(configuration)
        });
        var sharedPlan = graph.Value.SharedPlan
            ?? throw new InvalidOperationException("Processing graph revisions require explicit pipeline v2 compilation.");
        if (sourceDefinition is not null && !ProcessingGraphJson.SerializeCanonical(sourceDefinition)
                .AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(sharedPlan.CanonicalDefinition.GetRawText())))
        {
            throw new InvalidDataException("The delivered processing graph cannot be represented by this CameraAgent.");
        }
        var localPlanIdentity = CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            SchemaVersion = "cameraagent-processing-local-plan-v1",
            SharedPlanIdentitySha256 = sharedPlan.PlanIdentitySha256,
            Nodes = graph.Value.Nodes.Select(static node => new
            {
                node.Id,
                node.PlanSha256,
                node.SharedPlanNodeIdentitySha256,
                Publication = node.Publication?.Persistence.ToString()
            }).ToArray()
        });
        var revisionId = ComputeRevisionId(
            name, revision, sharedPlan.DefinitionIdentitySha256, sharedPlan.PlanIdentitySha256, localPlanIdentity);
        var sharedNodes = sharedPlan.Nodes.ToDictionary(
            static node => node.Definition.Id,
            StringComparer.Ordinal);
        var nodes = graph.Value.Nodes.Select(node =>
        {
            var sharedNode = sharedNodes[node.Id];
            return new ProcessingExecutionNodeSeed(
                node.Id,
                node.Required,
                node.PlanSha256,
                node.SharedPlanNodeIdentitySha256,
                CanonicalText(sharedNode.Definition.Dependencies),
                CanonicalText(sharedNode.Definition.Inputs),
                CanonicalText(sharedNode.Definition.Outputs),
                sharedNode.Definition.Window is null ? null : CanonicalText(sharedNode.Definition.Window));
        }).ToImmutableArray();
        var frozenPlan = CanonicalBytes(new
        {
            SchemaVersion = "cameraagent-processing-frozen-plan-v1",
            RevisionId = revisionId,
            sharedPlan.DefinitionIdentitySha256,
            SharedPlanIdentitySha256 = sharedPlan.PlanIdentitySha256,
            LocalPlanIdentitySha256 = localPlanIdentity,
            Nodes = nodes
        });
        var state = new ProcessingGraphRevisionState(
            revisionId,
            name,
            revision,
            lifecycle,
            sharedPlan.DefinitionIdentitySha256,
            sharedPlan.PlanIdentitySha256,
            localPlanIdentity,
            createdUtc,
            lifecycle == ProcessingGraphRevisionLifecycle.Validated ? createdUtc : null,
            null,
            null);
        var pipeline = graph.Value.LoadedPipeline ?? configuration.Pipeline;
        return new(
            state,
            pipeline,
            CanonicalBytes(pipeline),
            Encoding.UTF8.GetBytes(sharedPlan.CanonicalDefinition.GetRawText()),
            frozenPlan,
            nodes)
        {
            PresentationOmissions = graph.Value.PresentationOmissions
        };
    }

    private static CapturePipelineConfig CreatePipeline(
        ProcessingGraphDefinition definition,
        CapturePipelineConfig basePipeline)
    {
        if (definition.Sources.Length != 1 ||
            !string.Equals(definition.Sources[0].Id, "$raw", StringComparison.Ordinal))
        {
            throw new InvalidDataException("CameraAgent delivery supports only the canonical raw source.");
        }
        var baseById = basePipeline.Steps.ToDictionary(
            static step => string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id.Trim(),
            StringComparer.OrdinalIgnoreCase);
        var incomingById = definition.Nodes.ToDictionary(static node => node.Id, StringComparer.OrdinalIgnoreCase);
        if (basePipeline.Steps.Any(step =>
                step.Enabled != false &&
                LocalPolicyStepAliases.Contains(step.Type) &&
                (!incomingById.TryGetValue(
                        string.IsNullOrWhiteSpace(step.Id) ? step.Type : step.Id.Trim(),
                        out var incoming) ||
                    !string.Equals(incoming.StepAlias, step.Type, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidDataException(
                $"The delivered graph must preserve every required local {LocalPolicyNodeDescription} node.");
        }
        var steps = definition.Nodes.Select(node =>
        {
            baseById.TryGetValue(node.Id, out var local);
            var matchesLocalType = local is not null &&
                string.Equals(local.Type, node.StepAlias, StringComparison.OrdinalIgnoreCase);
            if (LocalPolicyStepAliases.Contains(node.StepAlias))
            {
                if (!matchesLocalType || local!.Enabled == false)
                {
                    throw new InvalidDataException(
                        $"The delivered graph cannot add or replace local {LocalPolicyNodeDescription} policy.");
                }
                return local;
            }
            return new CaptureProcessingStepConfig(
                node.StepAlias,
                node.Id,
                node.Order,
                node.EffectiveOptions,
                node.Dependencies.Select(static dependency => dependency.ProducerId).ToArray(),
                node.FailurePolicy == ProcessingGraphNodeFailurePolicy.Required,
                node.Enabled,
                matchesLocalType ? local!.Publication : null);
        }).ToList();
        return new(steps);
    }

    internal static bool IsExpectedGraphValidationFailure(Exception exception)
        => exception is ArgumentException or ValidationException or InvalidDataException or
            ProcessingGraphStoreConflictException or KeyNotFoundException or JsonException or NotSupportedException or
            FormatException or OverflowException or OptionsValidationException;

    internal static bool IsSha256(string value)
        => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string ComputeRevisionId(string name, string revision, string definitionIdentitySha256,
        string sharedPlanIdentitySha256, string localPlanIdentitySha256)
        => CaptureContractJson.ComputeCanonicalJsonSha256(new
        {
            SchemaVersion = "cameraagent-processing-graph-revision-v1",
            Name = name,
            Revision = revision,
            DefinitionIdentitySha256 = definitionIdentitySha256,
            PlanIdentitySha256 = sharedPlanIdentitySha256,
            LocalPlanIdentitySha256 = localPlanIdentitySha256
        });

    private static byte[] CanonicalBytes<T>(T value)
        => Encoding.UTF8.GetBytes(CaptureContractJson.Canonicalize(
            CaptureContractJson.SerializeToElement(value)).GetRawText());

    private static string CanonicalText<T>(T value)
        => Encoding.UTF8.GetString(CanonicalBytes(value));

    internal static Guid GetLiveExecutionId(Guid captureId, string revisionId) => StableExecutionId(new
    {
        Class = ProcessingGraphExecutionClass.Live.ToString(),
        CaptureId = captureId.ToString("N"),
        RevisionId = revisionId
    });

    private static Guid StableExecutionId<T>(T value)
    {
        var hash = Convert.FromHexString(CaptureContractJson.ComputeCanonicalJsonSha256(value));
        return new Guid(hash.AsSpan(0, 16));
    }

    internal static string SupersededRevisionName(string revisionName, ProcessingGraphRevisionState state)
        => string.Concat(
            revisionName,
            "-",
            CaptureContractJson.ComputeCanonicalJsonSha256(new
            {
                SchemaVersion = "cameraagent-processing-configured-basic-contract-v1",
                state.DefinitionIdentitySha256,
                state.SharedPlanIdentitySha256,
                state.LocalPlanIdentitySha256
            })[..16]);

    internal static void EnsureExplicitPipeline(CapturePipelineConfig pipeline, bool allowRetainedPolicy = false)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        var policy = allowRetainedPolicy
            ? CapturePipelineDependencyPolicies.ForLoadedPolicy(pipeline.DependencyPolicy)
            : pipeline.DependencyPolicy;
        if (pipeline.SchemaVersion != CapturePipelineSchemaVersions.ExplicitV2 ||
            policy != CapturePipelineDependencyPolicy.RejectEnabledHardDependent)
        {
            throw new InvalidOperationException(
                "Durable processing graph revisions require cameraagent-capture-pipeline-v2 with reject-enabled-hard-dependent-v1 policy.");
        }
    }

    internal static void EnsureLiveEligible(ProcessingGraphRevisionSnapshot revision)
    {
        if (revision.Nodes.Any(static node => node.WindowJson is { } windowJson &&
                JsonSerializer.Deserialize<ProcessingGraphWindowRequirement>(windowJson, SerializerOptions)?.Kind ==
                ProcessingGraphWindowKind.Centered))
        {
            throw new ProcessingGraphStoreConflictException(
                "Centered processing windows are replay-only and cannot be activated for immediate live execution.");
        }
    }

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    internal static void ValidateRevisionName(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl))
        {
            throw new ArgumentException("The processing graph revision name is invalid.", parameterName);
        }
    }

    private sealed record SupersessionCheck(
        string RevisionId,
        CameraModuleConfig BaseConfiguration,
        ProcessingActiveRevisionSupersession? Result,
        ImmutableArray<string> PresentationOmissions);

    private sealed record SceneCompatibilityCandidate(
        CameraModuleConfig Configuration,
        CaptureProcessingGraphCompilation Compilation,
        SceneCompatibilityRevisionSearch Search);

    private sealed class DisposableProcessingGraph(CaptureProcessingGraph value) : IDisposable
    {
        internal CaptureProcessingGraph Value { get; } = value;

        public void Dispose() => Value.DisposeSteps();
    }

    public void Dispose() => _configurationGate.Dispose();
}

/// <summary>A Named active revision compiled under a node plan this build no longer produces.</summary>
internal sealed record ProcessingActiveRevisionSupersession(
    string RevisionId,
    string NodeId,
    string StoredPlanSha256,
    string CurrentPlanSha256);
