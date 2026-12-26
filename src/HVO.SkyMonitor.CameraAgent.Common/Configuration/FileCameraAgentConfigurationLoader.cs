using Microsoft.Extensions.Hosting;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Logging;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Configuration;

public sealed class FileCameraAgentConfigurationLoader(
    IOptions<CameraAgentHostOptions> options,
    ILogger<FileCameraAgentConfigurationLoader> logger,
    IDeploymentLocationStore? deploymentLocationStore = null,
    ICaptureAgentIdentityProvider? captureAgentIdentityProvider = null,
    IHostApplicationLifetime? hostLifetime = null,
    TimeProvider? timeProvider = null,
    ICameraModuleConfigurationValidator? moduleConfigurationValidator = null,
    IAstrometricCatalogSource? astrometricCatalog = null) : ICameraAgentConfigurationLoader
{
    // Opt-in attribution only: no listener means no activities or measurement state.
    internal const string ActivitySourceName = "HVO.SkyMonitor.CameraAgent.Configuration";
    internal static ActivitySource ActivitySource { get; } = new(ActivitySourceName);
    private const string SampleAgentId = "use-local-device-id";
    private const string StorageOptionsMustBeObject = "Storage.Options must be a JSON object.";
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters =
        {
            new JsonStringEnumConverter<CaptureCadenceMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<AutomaticControlOwnership>(allowIntegerValues: false),
            new JsonStringEnumConverter<CaptureMeteringCfaSelection>(allowIntegerValues: false),
            new JsonStringEnumConverter<ExposureGainPreference>(allowIntegerValues: false),
            new JsonStringEnumConverter<SampleByteOrder>(allowIntegerValues: false),
            new JsonStringEnumConverter<CaptureProcessingPersistenceMode>(allowIntegerValues: false),
            new JsonStringEnumConverter()
        }
    };

    private readonly CameraAgentHostOptions _options = options.Value;
    private readonly ILogger<FileCameraAgentConfigurationLoader> _logger = logger;
    private readonly IDeploymentLocationStore? _deploymentLocationStore = deploymentLocationStore;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private readonly object _refreshSync = new();
    private Task<CameraModuleConfig?>? _refresh;
    private string? _failedRetryKey;
    private string? _lastConfigurationSha256;
    private DateTimeOffset _nextRefreshUtc;

    public Task<CameraModuleConfig> LoadAsync(CancellationToken cancellationToken)
        => LoadCurrentAsync(startup: false, cancellationToken);

    Task<CameraModuleConfig> ICameraAgentConfigurationLoader.LoadForStartupReconciliationAsync(CancellationToken cancellationToken)
        => LoadCurrentAsync(startup: true, cancellationToken);

    private async Task<CameraModuleConfig> LoadCurrentAsync(bool startup, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var configuration = (await LoadCoreAsync(strictRetainedValidation: false, cancellationToken,
                    startup: startup).ConfigureAwait(false)).Configuration;
                if (_deploymentLocationStore?.RequiresRetainedIntegrityScrub == true)
                {
                    if (startup) throw new InvalidDataException("Retained integrity requires recovery before qualification.");
                    if (hostLifetime is not null) _ = QueueFullScrub(force: false, hostLifetime.ApplicationStopping);
                }
                return configuration;
            }
            catch (InstallationVerificationPendingException exception) when (exception.ConfigurationChanged)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt >= 2) throw new InvalidOperationException("Camera agent configuration kept changing during loading.");
                // Read and validate a new byte snapshot; never reconcile the stale one.
            }
        }
    }

    public async Task<CameraModuleConfig> LoadForRetainedIntegrityScrubAsync(CancellationToken cancellationToken)
    {
        var result = hostLifetime is null
            ? (await LoadCoreAsync(false, cancellationToken, fullScrub: true).ConfigureAwait(false)).Configuration
            : await QueueFullScrub(force: true, hostLifetime.ApplicationStopping).WaitAsync(cancellationToken).ConfigureAwait(false);
        return result is not null && _deploymentLocationStore?.RequiresRetainedIntegrityScrub != true
            ? result : throw new InvalidDataException("Retained integrity requires recovery before qualification.");
    }

    public bool RetainedIntegrityRecoveryRequired
    {
        get { lock (_refreshSync) return _failedRetryKey is not null && _failedRetryKey == RetryKey(); }
    }

    public async Task RequestRetainedIntegrityScrubAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && _deploymentLocationStore?.RetainedIntegrityRefreshDue != true) return;
        _ = await QueueFullScrub(force, hostLifetime?.ApplicationStopping ?? cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DrainRetainedIntegrityScrubAsync(CancellationToken cancellationToken)
    {
        Task<CameraModuleConfig?>? refresh;
        lock (_refreshSync) refresh = _refresh;
        if (refresh is not null) _ = await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CameraModuleConfig> LoadForInstallationVerificationAsync(CancellationToken cancellationToken)
        => (await LoadInstallationSnapshotAsync(cancellationToken).ConfigureAwait(false)).Configuration;

    public async Task<InstallationConfigurationSnapshot> LoadInstallationSnapshotAsync(CancellationToken cancellationToken)
    {
        try { return await LoadCoreAsync(strictRetainedValidation: true, cancellationToken).ConfigureAwait(false); }
        catch (InstallationVerificationPendingException exception)
        {
            if (exception.RequiresScrub && hostLifetime is not null) _ = QueueFullScrub(force: false, hostLifetime.ApplicationStopping);
            throw;
        }
    }

    private string RetryKey() => RetryKey(Volatile.Read(ref _lastConfigurationSha256));

    private string RetryKey(string? configurationSha256) =>
        string.Concat(_deploymentLocationStore?.RetainedIntegrityRetryKey, ":", configurationSha256);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Host-owned qualification observes every failure and exposes only sanitized recovery state.")]
    private Task<CameraModuleConfig?> QueueFullScrub(bool force, CancellationToken stoppingToken)
    {
        lock (_refreshSync)
        {
            if (_refresh is { IsCompleted: false }) return _refresh;
            if (!force && (RetainedIntegrityRecoveryRequired || _timeProvider.GetUtcNow() < _nextRefreshUtc))
                return Task.FromResult<CameraModuleConfig?>(null);
            _refresh = Task.Run<CameraModuleConfig?>(async () =>
            {
                var attemptedRetryKey = RetryKey();
                try
                {
                    if (hostLifetime is not null && !hostLifetime.ApplicationStarted.IsCancellationRequested)
                    {
                        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        using var registration = hostLifetime.ApplicationStarted.Register(() => started.TrySetResult());
                        await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
                    }
                    InstallationConfigurationSnapshot snapshot;
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            attemptedRetryKey = RetryKey();
                            snapshot = await LoadCoreAsync(false, stoppingToken, fullScrub: true, forceFullScrub: force,
                                onScrubAttempt: key => attemptedRetryKey = key).ConfigureAwait(false);
                            break;
                        }
                        catch (InstallationVerificationPendingException exception) when (exception.ConfigurationChanged && attempt < 2)
                        {
                            stoppingToken.ThrowIfCancellationRequested();
                            // A stale scan cannot latch recovery for a newer valid
                            // input. Re-read that snapshot, with the same finite
                            // three-attempt bound as an ordinary configuration load.
                        }
                    }
                    // Location qualification can become due again after the store releases
                    // its gate. That newer edit was not part of this attempt.
                    lock (_refreshSync) _failedRetryKey = _deploymentLocationStore?.RequiresRetainedIntegrityScrub == true
                        ? attemptedRetryKey : null;
                    return snapshot.Configuration;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return null; }
                catch (Exception)
                {
                    lock (_refreshSync) _failedRetryKey = attemptedRetryKey;
                    if (RetryKey() == attemptedRetryKey) DeploymentLocationLog.RetainedIntegrityUnqualified(_logger);
                    return null;
                }
                finally { lock (_refreshSync) _nextRefreshUtc = _timeProvider.GetUtcNow().AddSeconds(30); }
            }, CancellationToken.None);
            return _refresh;
        }
    }

    private async Task<InstallationConfigurationSnapshot> LoadCoreAsync(bool strictRetainedValidation, CancellationToken cancellationToken,
        bool fullScrub = false, bool forceFullScrub = true, bool startup = false, Action<string>? onScrubAttempt = null)
    {
        using var activity = ActivitySource.StartActivity("configuration.load");
        var path = Path.GetFullPath(_options.ConfigFilePath);
        if (!File.Exists(path))
        {
            _logger.ConfigurationFileMissing(path);
            throw new FileNotFoundException("Camera agent configuration file was not found.", path);
        }

        var snapshotBytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var snapshotDigest = System.Security.Cryptography.SHA256.HashData(snapshotBytes);
        CameraModuleDocument? document;
        string configurationSha256;
        using (ActivitySource.StartActivity("configuration.deserialize"))
        {
            using var snapshot = JsonDocument.Parse(snapshotBytes);
            configurationSha256 = CaptureContractJson.ComputeCanonicalJsonSha256(snapshot.RootElement);
            Volatile.Write(ref _lastConfigurationSha256, configurationSha256);
            onScrubAttempt?.Invoke(RetryKey(configurationSha256));
            document = DeserializeDocument(snapshot.RootElement);
        }

        if (document is null)
        {
            _logger.ConfigurationFileInvalid(path);
            throw new InvalidOperationException("Camera agent configuration is invalid.");
        }

        var agentId = string.IsNullOrWhiteSpace(_options.AgentId) ? document.AgentId : _options.AgentId;
        if ((string.IsNullOrWhiteSpace(agentId) || agentId == SampleAgentId) && captureAgentIdentityProvider is not null)
        {
            agentId = await captureAgentIdentityProvider.GetAgentIdAsync(cancellationToken).ConfigureAwait(false);
        }
        var locationSeed = new DeploymentLocationSeed(
            _options.DeploymentLocation.LocationId,
            _options.DeploymentLocation.Source,
            _options.DeploymentLocation.HorizontalAccuracyMeters,
            _options.DeploymentLocation.EffectiveFromUtc,
            _options.DeploymentLocation.EffectiveUntilUtc,
            _options.Observatory,
            _options.DeploymentLocation.SourceKind);
        var location = DeploymentLocationSnapshot.Create(
            locationSeed.LocationId,
            1,
            locationSeed.Source,
            locationSeed.HorizontalAccuracyMeters,
            locationSeed.EffectiveFromUtc ?? DateTimeOffset.UnixEpoch,
            locationSeed.EffectiveUntilUtc,
            locationSeed.Coordinates.LatitudeDegrees,
            locationSeed.Coordinates.LongitudeDegrees,
            locationSeed.Coordinates.ElevationMeters,
            locationSeed.Coordinates.TimeZoneId);
        var config = new CameraModuleConfig(
            Observatory: _options.Observatory,
            Module: document.Module,
            Rig: document.Rig,
            Pipeline: document.Pipeline with
            {
                DependencyPolicy = CapturePipelineDependencyPolicies.ForLoadedPolicy(document.Pipeline.DependencyPolicy)
            },
            AgentId: agentId)
        {
            DeploymentLocation = location,
            Schedule = document.Schedule,
            CenteredExposure = document.CenteredExposure
        };

        ValidateCurrentFileContract(config);
        var validatedSchedule = ValidateConfigCore(config);
        if (config.CenteredExposure?.StackPreset == CenteredExposureProfile.RegisteredStack)
            config = await CenteredStackPreset.BindAsync(config, astrometricCatalog, cancellationToken).ConfigureAwait(false);
        if (config.CenteredExposure is not null)
            moduleConfigurationValidator?.Validate(config);
        if (_deploymentLocationStore is not null)
        {
            bool ConfigurationStillCurrent() => File.Exists(path) &&
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(snapshotDigest);
            onScrubAttempt?.Invoke(RetryKey(configurationSha256));
            if (startup)
                location = await _deploymentLocationStore.ReconcileStartupAsync(locationSeed, ConfigurationStillCurrent, cancellationToken).ConfigureAwait(false);
            else
                location = fullScrub
                    ? forceFullScrub
                        ? await _deploymentLocationStore.FullScrubCurrentAsync(locationSeed, ConfigurationStillCurrent, cancellationToken).ConfigureAwait(false)
                        : await _deploymentLocationStore.ScrubCurrentAsync(locationSeed, ConfigurationStillCurrent, cancellationToken).ConfigureAwait(false)
                    : await _deploymentLocationStore.LoadCurrentAsync(locationSeed, strictRetainedValidation,
                        ConfigurationStillCurrent, cancellationToken).ConfigureAwait(false);
            config = config with { DeploymentLocation = location };
            if (config.Schedule is not null)
            {
                _ = ValidateScheduleCompatibility(config, validatedSchedule);
            }
        }
        _logger.ConfigurationLoaded(path);
        return new InstallationConfigurationSnapshot(config, configurationSha256);
    }

    /// <summary>Reads the configured rig and file identity without running startup reconciliation.</summary>
    public static async Task<(CameraRigConfig Rig, string ConfigurationSha256)> ReadContinuityConfigurationAsync(
        string path, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(Path.GetFullPath(path), cancellationToken).ConfigureAwait(false);
        using var snapshot = JsonDocument.Parse(bytes);
        var document = DeserializeDocument(snapshot.RootElement);
        return (document?.Rig ?? throw new InvalidDataException("Camera agent configuration has no rig."),
            CaptureContractJson.ComputeCanonicalJsonSha256(snapshot.RootElement));
    }

    private static CameraModuleDocument? DeserializeDocument(JsonElement snapshot)
    {
        var document = snapshot.Deserialize<CameraModuleDocument>(SerializerOptions);
        RejectExplicitNullStorageOptions(snapshot, document?.Pipeline?.Steps);
        return document;
    }

    private static void RejectExplicitNullStorageOptions(JsonElement configuration, IReadOnlyList<CaptureProcessingStepConfig>? steps)
    {
        if (steps is not { Count: > 0 }) return;

        // The nullable JSON element treats an omitted options member and explicit JSON null alike.
        var sourceSteps = configuration.GetProperty("pipeline").GetProperty("steps");
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is { Options: null } step && IsStorageStep(step) && sourceSteps[index].TryGetProperty("options", out _))
                throw new InvalidOperationException(StorageOptionsMustBeObject);
        }
    }

    private static bool IsStorageStep(CaptureProcessingStepConfig step) =>
        string.Equals(step.Type, "Storage", StringComparison.OrdinalIgnoreCase);

    internal static void ValidateConfig(CameraModuleConfig config)
        => _ = ValidateConfigCore(config);

    private static ScheduleCompatibilityInputs ValidateConfigCore(CameraModuleConfig config)
    {
        using var activity = ActivitySource.StartActivity("configuration.validate");
        if (config.Module is null || string.IsNullOrWhiteSpace(config.Module.Type))
        {
            throw new InvalidOperationException("Camera module type must be specified.");
        }

        if (string.IsNullOrWhiteSpace(config.AgentId))
        {
            throw new InvalidOperationException("An AgentId or a local device identity is required.");
        }

        foreach (var step in config.Pipeline.Steps)
        {
            if (!IsStorageStep(step) || step.Options is not { } storage)
                continue;
            if (storage.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(StorageOptionsMustBeObject);

            foreach (var option in storage.EnumerateObject())
            {
                var key = option.Name.ToUpperInvariant();
                if (key is "STORAGEROOT" or "RETENTIONDAYS" or "QUEUEFORUPLOAD" or "POLICIES")
                    throw new InvalidOperationException($"Storage option '{option.Name}' is a retired filesystem setting. Configure capture publication for Silo and set retention through the Silo policy.");
                if (key is not ("UPDATELATESTFRAME" or "PUBLISHARCHIVE") ||
                    option.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException("Storage accepts only the Silo publication options updateLatestFrame and publishArchive, both boolean.");
            }
        }

        var locationValidation = config.DeploymentLocation?.Validate()
            ?? CaptureContractValidationResult.Failure(CaptureContractReasonCodes.InvalidLocation, "location");
        if (!locationValidation.IsValid)
        {
            throw new InvalidOperationException(
                $"Deployment location is invalid ({locationValidation.ReasonCode}, {locationValidation.FieldPath}).");
        }

        if (config.CenteredExposure is { } centered && !centered.IsValid())
        {
            throw new InvalidOperationException("Centered exposure requires a valid camera identity and supported execution version.");
        }

        var scheduleValidation = CaptureScheduleContract.Validate(config.Schedule);
        if (!scheduleValidation.IsValid)
        {
            throw new InvalidOperationException(
                $"Capture schedule is invalid ({scheduleValidation.ReasonCode}, {scheduleValidation.FieldPath}).");
        }
        var validatedSchedule = ValidateScheduleCompatibility(config);

        if (config.Rig.Sensor.WidthPixels <= 0 || config.Rig.Sensor.HeightPixels <= 0)
        {
            throw new InvalidOperationException("Sensor resolution must be greater than zero.");
        }
        if (config.Rig.Readout is not null)
        {
            try
            {
                _ = SensorReadoutResolver.Resolve(config.Rig.Sensor, config.Rig.Readout);
                _ = RigProjectionContextFactory.Create(config.Rig);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or OverflowException)
            {
                throw new InvalidOperationException("Configured sensor readout is invalid.", exception);
            }
        }

        if (config.Rig.Pipeline.CaptureInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CaptureInterval must be greater than zero.");
        }
        var initialBackoff = config.Rig.Pipeline.CaptureFailureInitialDelay ?? TimeSpan.FromMilliseconds(250);
        var maximumBackoff = config.Rig.Pipeline.CaptureFailureMaximumDelay ?? TimeSpan.FromSeconds(30);
        if (initialBackoff <= TimeSpan.Zero || maximumBackoff < initialBackoff)
        {
            throw new InvalidOperationException(
                "Capture failure backoff delays must be positive and the maximum must not be less than the initial delay.");
        }

        if (!Enum.IsDefined(config.Rig.Pipeline.CadenceMode))
        {
            throw new InvalidOperationException("Capture cadence mode is invalid.");
        }

        ValidateControlPolicy(config.Rig);
        return validatedSchedule;
    }

    private static void ValidateCurrentFileContract(CameraModuleConfig config)
    {
        if (config.Pipeline.SchemaVersion != CapturePipelineSchemaVersions.ExplicitV2)
        {
            throw new InvalidOperationException(
                $"Unsupported current capture pipeline schema '{config.Pipeline.SchemaVersion}'.");
        }
        if (config.Pipeline.DependencyPolicy != CapturePipelineDependencyPolicy.RejectEnabledHardDependent)
        {
            throw new InvalidOperationException(
                $"Unsupported current capture pipeline dependency policy '{config.Pipeline.DependencyPolicy}'.");
        }
        if (config.Rig.ControlPolicy is { AutoExposure: not null } or { AutoGain: not null })
        {
            throw new InvalidOperationException(
                "Current CameraAgent file configuration cannot use legacy automatic-control directives.");
        }
        if (config.Schedule is not { } schedule || schedule.WeeklyWindows.Count == 0)
        {
            throw new InvalidOperationException(
                "Current CameraAgent file configuration requires at least one recurring weekly schedule window.");
        }
        if (schedule.LegacyAlwaysOpen || schedule.LegacySetpointProfileId is not null)
        {
            throw new InvalidOperationException(
                "Current CameraAgent file configuration cannot use legacy schedule compatibility fields or admission/source values.");
        }
    }

    private static ScheduleCompatibilityInputs ValidateScheduleCompatibility(
        CameraModuleConfig config,
        ScheduleCompatibilityInputs? validatedSchedule = null)
    {
        using var activity = ActivitySource.StartActivity("configuration.schedule-compatibility");
        var schedule = config.Schedule!;
        var envelope = config.Rig.Pipeline.Envelope;
        if (envelope is not null && schedule.SetpointProfiles.Any(profile =>
                profile.Exposure < envelope.MinExposure || profile.Exposure > envelope.MaxExposure ||
                profile.Gain < envelope.MinGain || profile.Gain > envelope.MaxGain))
        {
            throw new InvalidOperationException("Capture schedule setpoints must be within the rig exposure envelope.");
        }
        var sensorResponse = config.Rig.Sensor.SimulationResponse;
        if (sensorResponse is not null && schedule.SetpointProfiles.Any(profile =>
                profile.Gain < sensorResponse.MinimumGainControl ||
                profile.Gain > sensorResponse.MaximumGainControl))
        {
            throw new InvalidOperationException("Capture schedule gains must be within the sensor response range.");
        }

        try
        {
            var observer = config.ResolveObservatory();
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(observer.TimeZoneId);
            var inputs = ScheduleCompatibilityInputs.Capture(config, observer, timeZone);
            if (inputs.Matches(validatedSchedule))
            {
                return inputs;
            }
            var solarEvents = new AstronomyEngineSolarEventCalculator();
            using (ActivitySource.StartActivity("configuration.schedule-expand-366-days"))
            {
                _ = CaptureScheduleIntervalExpander.Expand(
                    schedule,
                    new DateOnly(2024, 1, 1),
                    366,
                    timeZone,
                    observer,
                    solarEvents);
            }
            foreach (var date in (schedule.DateExceptions ?? []).Select(static rule => rule.Date).Distinct())
            {
                _ = CaptureScheduleIntervalExpander.Expand(
                    schedule,
                    date,
                    1,
                    timeZone,
                    observer,
                    solarEvents);
            }
            return inputs;
        }
        catch (Exception exception) when (exception is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new InvalidOperationException("Capture schedule expansion is invalid.", exception);
        }
    }

    // A successful result is held only by this LoadAsync invocation. Compare complete
    // values, including nested schedule/control collections, rather than record/list
    // references or a hash. Expansion dates and the solar implementation are constants
    // above; the resolved time-zone rules are compared as well as the observer's ID.
    internal sealed record ScheduleCompatibilityInputs(
        string ScheduleJson,
        string RigCompatibilityJson,
        ObservatoryLocation Observer,
        TimeZoneInfo TimeZone)
    {
        private static readonly JsonSerializerOptions SnapshotOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        internal static ScheduleCompatibilityInputs Capture(
            CameraModuleConfig config, ObservatoryLocation observer, TimeZoneInfo timeZone)
            => new(
                JsonSerializer.Serialize(config.Schedule, SnapshotOptions),
                JsonSerializer.Serialize(new
                {
                    config.Rig.Pipeline.Envelope,
                    config.Rig.Sensor.SimulationResponse,
                    config.Rig.ControlPolicy
                }, SnapshotOptions),
                observer,
                timeZone);

        internal bool Matches(ScheduleCompatibilityInputs? other)
            => other is not null &&
                string.Equals(ScheduleJson, other.ScheduleJson, StringComparison.Ordinal) &&
                string.Equals(RigCompatibilityJson, other.RigCompatibilityJson, StringComparison.Ordinal) &&
                Observer == other.Observer && TimeZone.HasSameRules(other.TimeZone);
    }

    private static void ValidateControlPolicy(CameraRigConfig rig)
    {
        var policy = rig.ControlPolicy;
        if (policy is null || policy.ExposureControl == AutomaticControlOwnership.Unspecified ||
            policy.GainControl == AutomaticControlOwnership.Unspecified)
        {
            throw new InvalidOperationException("Camera control ownership must be configured explicitly.");
        }

        if (!Enum.IsDefined(policy.ExposureControl) || !Enum.IsDefined(policy.GainControl) ||
            policy.ExposureControl == AutomaticControlOwnership.CameraNative &&
            policy.GainControl == AutomaticControlOwnership.HostMetered ||
            policy.ExposureControl == AutomaticControlOwnership.HostMetered &&
            policy.GainControl == AutomaticControlOwnership.CameraNative)
        {
            throw new InvalidOperationException(
                "Camera-native and host-metered ownership cannot be mixed in one control policy.");
        }

        var hostMetered = policy.ExposureControl == AutomaticControlOwnership.HostMetered ||
            policy.GainControl == AutomaticControlOwnership.HostMetered;
        if (!hostMetered)
        {
            return;
        }

        var meter = policy.Metering ?? new CaptureMeteringPolicy();
        var solar = policy.SolarRegimes ?? new CaptureSolarRegimePolicy();
        var envelope = rig.Pipeline.Envelope;
        var readout = rig.Readout is null ? null : SensorReadoutResolver.Resolve(rig.Sensor, rig.Readout).Layout;
        var effectiveFormat = readout?.PixelFormat ?? rig.Sensor.PixelFormat;
        var effectiveWidth = readout?.Width ?? rig.Sensor.WidthPixels;
        var effectiveHeight = readout?.Height ?? rig.Sensor.HeightPixels;
        if (envelope is null ||
            effectiveFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16) ||
            meter.XStride <= 0 || meter.YStride <= 0 ||
            !double.IsFinite(meter.SaturationFraction) ||
            meter.SaturationFraction is <= 0 or > 1 ||
            meter.CfaSelection == CaptureMeteringCfaSelection.None ||
            (meter.CfaSelection & ~CaptureMeteringCfaSelection.All) != 0 ||
            !double.IsFinite(solar.DayAltitudeThresholdDegrees) ||
            !double.IsFinite(solar.NightAltitudeThresholdDegrees) ||
            solar.DayAltitudeThresholdDegrees is < -90 or > 90 ||
            solar.NightAltitudeThresholdDegrees is < -90 or > 90 ||
            solar.DayAltitudeThresholdDegrees <= solar.NightAltitudeThresholdDegrees)
        {
            throw new InvalidOperationException(
                "Host-metered control requires a valid envelope, sparse meter, and solar regime policy.");
        }
        var hasInvalidBayerStride = effectiveFormat == CameraPixelFormat.BayerRggb16 &&
            ((meter.XStride & 1) != 0 || (meter.YStride & 1) != 0);
        var hasInvalidExcludedRegion = meter.ExcludedRegions?.Any(
            region => region is null || !FitsFrame(region, effectiveWidth, effectiveHeight)) == true;
        var hasInvalidImageCircle = meter.UseImageCircle &&
            (rig.Optics.ImageCircleRadiusPixels is not { } radius || !double.IsFinite(radius) || radius <= 0);
        if (hasInvalidBayerStride || !Enum.IsDefined(rig.Readout?.ByteOrder ?? rig.Sensor.ByteOrder) ||
            !FitsFrame(meter.Region, effectiveWidth, effectiveHeight) || hasInvalidExcludedRegion || hasInvalidImageCircle)
        {
            throw new InvalidOperationException(
                "Host metering regions, byte order, Bayer strides, and image-circle policy must match the sensor.");
        }
        if (envelope.MinExposure <= TimeSpan.Zero || envelope.MaxExposure < envelope.MinExposure ||
            !double.IsFinite(envelope.MinGain) || envelope.MinGain < 0 ||
            !double.IsFinite(envelope.MaxGain) ||
            envelope.MaxGain < envelope.MinGain || envelope.TargetAduLevel is <= 0 or >= 1 ||
            !double.IsFinite(envelope.TargetAduLevel) ||
            !double.IsFinite(envelope.Hysteresis ?? 0.05) ||
            (envelope.Hysteresis ?? 0.05) is < 0 or >= 1 ||
            !double.IsFinite(envelope.AdjustmentFactor ?? 1.25) ||
            (envelope.AdjustmentFactor ?? 1.25) <= 1 ||
            !double.IsFinite(envelope.GainStep ?? 10) || (envelope.GainStep ?? 10) <= 0 ||
            !Enum.IsDefined(envelope.Preference) ||
            !ValidDefaults(envelope.DayDefaults, envelope) ||
            !ValidDefaults(envelope.NightDefaults, envelope) ||
            envelope.TwilightDefaults is { } twilight && !ValidDefaults(twilight, envelope))
        {
            throw new InvalidOperationException("Host-metered exposure envelope is invalid.");
        }
    }

    private static bool FitsFrame(SensorCrop? region, int width, int height)
        => region is null || region is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } value &&
            value.X <= width - value.Width && value.Y <= height - value.Height;

    private static bool ValidDefaults(ExposureDefaults? value, ExposureEnvelope envelope)
        => value is not null &&
            value.Exposure >= envelope.MinExposure && value.Exposure <= envelope.MaxExposure &&
            double.IsFinite(value.Gain) && value.Gain >= envelope.MinGain && value.Gain <= envelope.MaxGain;
}

internal sealed record CameraModuleDocument(
    string AgentId,
    CameraModuleDescriptor Module,
    CameraRigConfig Rig,
    [property: JsonRequired] CapturePipelineConfig Pipeline,
    [property: JsonRequired] CaptureScheduleDefinition Schedule,
    CenteredExposureProfile? CenteredExposure = null);
