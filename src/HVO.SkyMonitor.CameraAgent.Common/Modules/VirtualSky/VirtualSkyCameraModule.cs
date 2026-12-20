using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;

/// <summary>Catalog-backed deterministic virtual monochrome, RGB, or RGGB RAW16 camera.</summary>
/// <remarks>
/// When the host provides <paramref name="sceneObjectBound"/>, each capture reads it once and keeps that many of the
/// brightest stars whose support crosses the frame, plus constellation endpoint stars and solar-system bodies.
/// With no host override, the profile's configured limit or the ordinary renderer default applies.
/// </remarks>
public sealed class VirtualSkyCameraModule(
    TimeProvider timeProvider,
    ICelestialCatalog catalog,
    IProjectedSceneStore sceneStore,
    IConstellationTopology? constellationTopology = null,
    IPlanetEphemeris? planetEphemeris = null,
    IProjectedSceneStagingStore? stagingStore = null,
    ISceneObjectBound? sceneObjectBound = null,
    IVirtualSkyGraphSelection? graphSelection = null,
    SceneContentSettings? sceneContent = null) :
    ICameraModule,
    ICameraSetpointController,
    ICameraBoundExposureCapture,
    ICameraModuleConfigurationPreflight,
    ICameraFocusPreviewCapture,
    ICameraSimulatedSkyRegime
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly AstronomyEnginePlanetEphemeris SolarBackgroundEphemeris = new();
    private static readonly JsonSerializerOptions ProjectedSceneSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly JsonSerializerOptions SceneIdentitySerializerOptions = CreateSceneIdentitySerializerOptions();
    private static readonly VirtualSimulatedFocusOptions DefaultSimulatedFocus = new();
    private CameraModuleConfig? _config;
    private VirtualSkyCameraModuleOptions _options = new();
    private CuratedDeepSkyOptions? _curatedAnnotations;
    private OpenNgcDeepSkyOptions? _deepSkyAnnotations;
    private VirtualCloudField? _cloudField;
    private VirtualTransientScenario? _transientScenario;
    private VirtualSkyNamedPass? _namedPass;
    private ResolvedSensorReadout? _resolvedReadout;
    private readonly object _virtualCalibrationCacheLock = new();
    private readonly object _fixedSequenceLock = new();
    private PreparedVirtualCalibration? _preparedVirtualCalibration;
    private long _captureSequence;
    private long _fixedSequenceElapsedTicks;
    private long _focusPreviewSequence;
    private bool _stageProjectedScene;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string DisplayName => "Virtual Sky Camera";
    public string ModuleType => "VirtualSky";
    public CameraModuleCapabilities Capabilities => CameraModuleCapabilities.StillFrames;

    /// <summary>
    /// A controlled night sky stays dark at every real Sun altitude, so capture control must not apply day or twilight
    /// defaults to it. The daylight modes brighten with the real Sun and keep its regime.
    /// </summary>
    CaptureSolarRegime? ICameraSimulatedSkyRegime.SimulatedSolarRegime =>
        _config is not null && _options.IlluminationMode == VirtualSkyIlluminationMode.ControlledNight
            ? CaptureSolarRegime.Night
            : null;

    async Task ICameraBoundExposureCapture.InitializeBoundAsync(
        CameraModuleConfig configuration, Func<string, CancellationToken, ValueTask> fenceAttachment,
        CancellationToken cancellationToken)
    {
        await fenceAttachment("virtual-sky-v1", cancellationToken).ConfigureAwait(false);
        await InitializeAsync(configuration, cancellationToken).ConfigureAwait(false);
    }

    public Task InitializeAsync(CameraModuleConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_virtualCalibrationCacheLock)
        {
            _preparedVirtualCalibration = null;
        }
        var (options, readout) = ValidateConfiguration(config);
        var preparedPass = options.NamedOrbitalPass is { } namedPass
            ? VirtualSkyNamedPass.Prepare(namedPass, config, options, readout, cancellationToken)
            : null;
        _options = options;
        _resolvedReadout = readout;
        _namedPass = preparedPass;
        _config = config;
        _curatedAnnotations = ResolveCuratedAnnotations();
        _deepSkyAnnotations = _options.DeepSky ?? ResolveDeepSkyAnnotations();
        if (_deepSkyAnnotations is not null) _ = _deepSkyAnnotations.ToSelection();
        if (_deepSkyAnnotations is { Enabled: true } && _curatedAnnotations is { Enabled: true })
            throw new InvalidOperationException("Choose either the general deep-sky query or the legacy curated preset.");
        if (_curatedAnnotations is not null)
        {
            _ = _curatedAnnotations.ToSelection();
        }
        _stageProjectedScene = config.Pipeline.Steps.Any(step => step.Enabled != false && IsProjectedSceneStep(step));
        if (_options.CloudScenario is { } configuredCloud)
        {
            _options.CloudScenario = configuredCloud with
            {
                ScenarioId = configuredCloud.ComputeCanonicalScenarioId()
            };
        }
        _cloudField = _options.CloudScenario is null ? null : new VirtualCloudField(_options.CloudScenario);
        if (_options.TransientScenario is { } configuredTransient)
        {
            _options.TransientScenario = configuredTransient with
            {
                ScenarioId = configuredTransient.ComputeCanonicalScenarioId()
            };
        }
        var transientDefinition = _namedPass?.Definition ?? _options.TransientScenario;
        _transientScenario = transientDefinition is null ? null : new VirtualTransientScenario(transientDefinition);
        _captureSequence = 0;
        _fixedSequenceElapsedTicks = 0;
        return Task.CompletedTask;
    }

    void ICameraModuleConfigurationPreflight.ValidateConfiguration(CameraModuleConfig config)
    {
        var (options, readout) = ValidateConfiguration(config);
        if (options.NamedOrbitalPass is { } namedPass)
        {
            try
            {
                _ = VirtualSkyNamedPass.Prepare(namedPass, config, options, readout, CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("The configured named orbital pass package could not be validated.", exception);
            }
        }
    }

    private static void ValidatePixelFormat(CameraModuleConfig config, VirtualSkyCameraModuleOptions options)
    {
        var pixelFormat = config.Rig.Sensor.PixelFormat;
        if (options.Asi174Sensor.Enabled && pixelFormat != CameraPixelFormat.Mono16 ||
            options.Asi178Sensor.Enabled && pixelFormat != CameraPixelFormat.BayerRggb16 ||
            options.Asi676Enabled && pixelFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16) ||
            pixelFormat == CameraPixelFormat.BayerRggb16 &&
            !options.Asi178Sensor.Enabled && !options.Asi676Enabled && options.SyntheticCalibration is null &&
            config.Rig.Sensor.SimulationResponse is null ||
            options.SyntheticCalibration is not null &&
            (pixelFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16) ||
                options.Asi174Sensor.Enabled || options.Asi178Sensor.Enabled || options.Asi676Enabled))
        {
            throw new ArgumentException("The configured physical sensor model must match the raw pixel format.", nameof(config));
        }
    }

    public ValueTask<DateTimeOffset> ApplySetpointAsync(
        CaptureSetpoint setpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setpoint);
        cancellationToken.ThrowIfCancellationRequested();
        if (setpoint.Exposure < TimeSpan.Zero || !double.IsFinite(setpoint.Gain) || setpoint.Gain < 0 ||
            setpoint.TargetFps is { } fps && (!double.IsFinite(fps) || fps <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(setpoint));
        }
        return ValueTask.FromResult(timeProvider.GetUtcNow().ToUniversalTime());
    }

    private ExposureAttemptKey? _lastBoundAttempt;

    public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken)
        => _config?.CenteredExposure is null
            ? CaptureCoreAsync(request, null, cancellationToken)
            : throw new InvalidOperationException("Centered exposure requires a reserved acquisition attempt.");

    public bool EnforcesBoundStartLimit => true;

    public Task<CaptureResult> CaptureBoundAsync(
        ExposureAttemptKey attempt, CaptureRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(request);
        if (_config?.CenteredExposure is not { } centered || request.RequestedSetpoint is null ||
            attempt.Camera != new CameraKey(_config.AgentId!, centered.CameraId) ||
            _lastBoundAttempt is { } prior && prior.RunId == attempt.RunId && prior.Ordinal >= attempt.Ordinal)
            throw new InvalidOperationException("Centered exposure requires a fresh attempt and explicit settings.");

        _lastBoundAttempt = attempt;
        return CaptureCoreAsync(request, null, cancellationToken);
    }

    private VirtualSimulatedFocusOptions SimulatedFocusOptions => _options.SimulatedFocus ?? DefaultSimulatedFocus;

    /// <summary>The declared simulated focus model, or <see langword="null"/> when it is disabled.</summary>
    public CameraSimulatedFocusModel? SimulatedFocus => _config is not null && SimulatedFocusOptions.Enabled
        ? SimulatedFocusOptions.Describe(_options.PsfSigmaPixels)
        : null;

    public CameraFocusPreviewFidelity FocusPreviewFidelity => SimulatedFocusOptions.Enabled
        ? new(
            "virtual-simulated-defocus",
            false,
            string.Create(CultureInfo.InvariantCulture,
                $"Virtual camera: star images are rendered with the declared Gaussian defocus model {VirtualSimulatedFocusOptions.ModelId} (sigma {_options.PsfSigmaPixels:0.###} px at the declared best position {SimulatedFocusOptions.BestPosition:0.###}, plus {SimulatedFocusOptions.DefocusSigmaPixelsPerStep:0.####} px per simulated step, capped at {SimulatedFocusOptions.MaximumSigmaPixels:0.###} px). Positions are simulated units, not a lens or motor, so this session exercises manual focusing and measurement but does not qualify physical focus."))
        : new(
            "virtual-fixed-psf",
            false,
            string.Create(CultureInfo.InvariantCulture,
                $"Virtual camera: stars are rendered with a fixed PSF (sigma {_options.PsfSigmaPixels:0.###} px, expected FWHM about {_options.PsfSigmaPixels * 2.3548:0.##} px). Turning a focus ring cannot change it, so this session exercises the measurement path but does not qualify physical focus."));

    /// <summary>
    /// Renders one preview at the requested setpoint and simulated focus position without advancing the capture
    /// sequence or fixed-sequence timeline, without retaining the scene in the projected-scene store, and without
    /// staging any artifact or waiting for an exposure. Ordinary captures wait in real time and never use the
    /// simulated focus model.
    /// </summary>
    public Task<CaptureResult> CaptureFocusPreviewAsync(
        CameraFocusPreviewRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Capture);
        if (request.SimulatedFocusPosition is { } position)
        {
            var model = SimulatedFocus ?? throw new InvalidOperationException(
                "VirtualSky simulated focus is disabled; a focus position cannot be applied.");
            if (!model.Contains(position))
            {
                throw new ArgumentOutOfRangeException(nameof(request), "The simulated focus position is outside the declared range.");
            }
        }
        return CaptureCoreAsync(request.Capture, request, cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Best-effort stage cleanup must preserve the original capture failure or cancellation.")]
    private async Task<CaptureResult> CaptureCoreAsync(
        CaptureRequest request,
        CameraFocusPreviewRequest? preview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var focusModel = preview is not null && SimulatedFocusOptions.Enabled ? SimulatedFocusOptions : null;
        var focusPosition = focusModel is null ? (double?)null : preview!.SimulatedFocusPosition ?? focusModel.DefaultPosition;
        var psfSigmaPixels = focusModel is null
            ? _options.PsfSigmaPixels
            : focusModel.SigmaPixels(_options.PsfSigmaPixels, focusPosition!.Value);
        var psfRadiusPixels = focusModel is null
            ? _options.PsfRadiusPixels
            : VirtualSimulatedFocusOptions.RadiusPixels(_options.PsfRadiusPixels, psfSigmaPixels);
        var config = _config ?? throw new InvalidOperationException("Module has not been initialized.");
        var captureGraph = request.BoundGraph is { } boundGraph && request.BoundGraphRevisionId is { } boundRevision
            ? new VirtualSkyGraphSelection(boundRevision, boundGraph)
            : preview is null && graphSelection is not null
                ? await graphSelection.ReadAsync(config, cancellationToken).ConfigureAwait(false) : null;
        var captureDeepSky = _options.DeepSky ?? (captureGraph is null ? _deepSkyAnnotations : ResolveDeepSkyAnnotations(captureGraph.Pipeline));
        var captureCurated = captureGraph is null ? _curatedAnnotations : ResolveCuratedAnnotations(captureGraph.Pipeline);
        var stageProjectedScene = captureGraph is null ? _stageProjectedScene : captureGraph.Pipeline.Steps.Any(step => step.Enabled != false && IsProjectedSceneStep(step));
        if (captureDeepSky is { Enabled: true } && captureCurated is { Enabled: true })
            throw new InvalidOperationException("Choose either the general deep-sky query or the legacy curated preset.");
        if (preview is null && captureDeepSky is { Enabled: true } && (!stageProjectedScene || stagingStore is null))
            throw new InvalidOperationException("Deep-sky captures require a retained ProjectedScene step and staging store.");
        if (preview is null && captureCurated is { Enabled: true } &&
            (!stageProjectedScene || stagingStore is null))
            throw new InvalidOperationException("Curated captures require a retained ProjectedScene step and staging store.");
        if (request.Mode != CaptureMode.Still)
        {
            throw new NotSupportedException("Virtual sky camera supports still captures only.");
        }

        var setpoint = request.RequestedSetpoint ?? new CaptureSetpoint(
            config.Rig.Pipeline.NightExposure, config.Rig.Pipeline.NightGain, null, null);
        if (setpoint.Exposure < TimeSpan.Zero || setpoint.Exposure > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(request), "Virtual exposure must be between zero and one day.");
        // The operational acquisition clock is independent of the requested/fixed scene clocks below.
        // Wait before rendering or staging so an interrupted exposure owns no incomplete frame or artifact.
        cancellationToken.ThrowIfCancellationRequested();
        var exposureStartedUtc = preview is null
            ? timeProvider.GetUtcNow().ToUniversalTime()
            : request.RequestedStartUtc;
        request.RequireOpenBoundStart(exposureStartedUtc);
        var exposureEndedUtc = preview is null ? exposureStartedUtc + setpoint.Exposure : exposureStartedUtc;
        if (preview is null)
        {
            var exposureTimestamp = timeProvider.GetTimestamp();
            var remaining = setpoint.Exposure;
            while (remaining > TimeSpan.Zero)
            {
                // Task.Delay has millisecond resolution. Round up and verify elapsed time so a short exposure
                // or an early timer callback cannot complete acquisition before the effective setpoint.
                var delay = TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
                await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
                remaining = setpoint.Exposure - timeProvider.GetElapsedTime(exposureTimestamp);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        var processingStartedTimestamp = timeProvider.GetTimestamp();
        var sensor = config.Rig.Sensor;
        var outputProjection = RigProjectionContextFactory.Create(config.Rig);
        var useNativeReadout = RequiresNativeReadout(config.Rig, _resolvedReadout);
        var renderProjection = useNativeReadout
            ? RigProjectionContextFactory.CreateNativeRoi(config.Rig)
            : outputProjection;
        var configuredMetadata = new CatalogMetadata(
            _options.CatalogName,
            _options.CatalogVersion,
            _options.CatalogSourceUrl,
            _options.CatalogChecksumSha256,
            _options.CatalogLicense,
            _options.CatalogSchemaVersion);
        var metadata = (catalog as ICelestialCatalogMetadataSource)?.Metadata ?? configuredMetadata;
        long? fixedSequence = null;
        var namedPass = preview is null ? _namedPass : null;
        var timelineUtc = namedPass is null ? request.RequestedStartUtc : exposureStartedUtc;
        if (_options.FixedSequenceStartUtc is { } fixedSequenceStartUtc)
        {
            lock (_fixedSequenceLock)
            {
                timelineUtc = fixedSequenceStartUtc.AddTicks(_fixedSequenceElapsedTicks);
                // A focus preview observes the current timeline position; only real captures advance it.
                if (preview is null)
                {
                    fixedSequence = _captureSequence++;
                    _fixedSequenceElapsedTicks = checked(_fixedSequenceElapsedTicks + request.TargetInterval.Ticks);
                }
            }
        }
        var virtualExposure = VirtualExposureProvenance.Create(request.RequestedStartUtc, timelineUtc,
            _options.FixedSceneUtc ?? timelineUtc, setpoint.Exposure,
            (namedPass is not null, _options.FixedSceneUtc.HasValue, _options.FixedSequenceStartUtc.HasValue) switch
            {
                (true, false, _) => VirtualExposureTimeMapping.ShutterUtc,
                (true, true, _) => VirtualExposureTimeMapping.FixedCelestialAndShutterUtc,
                (false, false, false) => VirtualExposureTimeMapping.RequestUtc,
                (false, true, false) => VirtualExposureTimeMapping.FixedCelestialUtc,
                (false, false, true) => VirtualExposureTimeMapping.FixedScenarioUtc,
                (false, true, true) => VirtualExposureTimeMapping.FixedCelestialAndScenarioUtc
            });
        var sceneUtc = virtualExposure.CelestialMidpointUtc;
        // Deployment validity binds the operational capture, not a shifted celestial clock.
        var observatory = config.ResolveObservatory(namedPass is null ? request.RequestedStartUtc : exposureStartedUtc);
        if (namedPass is not null && VirtualSkyNamedPass.ToObserver(observatory) != namedPass.Observer)
            throw new InvalidOperationException("The named orbital pass observer no longer matches the capture site.");
        var cloud = _cloudField is null ? null : new VirtualCloudRenderContext(_cloudField, timelineUtc, setpoint.Exposure);
        var transient = _transientScenario is null || preview is not null && _namedPass is not null
            ? null
            : new VirtualTransientRenderContext(_transientScenario, timelineUtc, setpoint.Exposure);
        LinearSceneRenderOptions initialRenderOptions = sensor.PixelFormat switch
        {
            CameraPixelFormat.Mono16 => CreateMonoOptions(setpoint, 0, renderProjection, cloud, transient),
            CameraPixelFormat.BayerRggb16 => CreateBayerOptions(setpoint, 0, renderProjection, cloud, transient),
            CameraPixelFormat.Rgb24 => CreateRgbOptions(setpoint, cloud, transient),
            _ => throw new UnreachableException()
        };
        if (focusModel is not null)
        {
            initialRenderOptions = initialRenderOptions with
            {
                PsfSigmaPixels = psfSigmaPixels,
                PsfRadiusPixels = psfRadiusPixels
            };
        }
        var solarBackground = SolarAltitudeClassifier.Classify(SolarBackgroundEphemeris, sceneUtc,
            observatory.LatitudeDegrees, observatory.LongitudeDegrees, 0, -18);
        var sunDirection = SolarAltitudeClassifier.DirectionAt(SolarBackgroundEphemeris, sceneUtc,
            observatory.LatitudeDegrees, observatory.LongitudeDegrees);
        var diskSite = new ObserverLocation(observatory.LatitudeDegrees, observatory.LongitudeDegrees, observatory.ElevationMeters);
        initialRenderOptions = initialRenderOptions with
        {
            BackgroundElectronsPerSecond = StellarSkyBackgroundModel.Resolve(
                initialRenderOptions.BackgroundElectronsPerSecond,
                _options.IlluminationMode == VirtualSkyIlluminationMode.ControlledNight ? -90 : solarBackground.AltitudeDegrees,
                _options.BackgroundElectronsPerSecond),
            SkyIllumination = _options.IlluminationMode == VirtualSkyIlluminationMode.SolarDriven &&
                !_options.BackgroundElectronsPerSecond.HasValue ? new SolarSkyIllumination(renderProjection, sunDirection) : null,
            SolarDisks = _options.RenderSolarSystemDisks ? new SolarDiskRenderPlan(renderProjection,
                [SolarDiskEphemeris.Get(SolarSystemBody.Sun, sceneUtc, diskSite), SolarDiskEphemeris.Get(SolarSystemBody.Moon, sceneUtc, diskSite)],
                _options.MagnitudeZeroElectronsPerSecond,
                // The scene below uses the geometric horizon without refraction; the renderer validates the binding.
                new SolarDiskRenderSettings(initialRenderOptions.PsfSigmaPixels, initialRenderOptions.PsfRadiusPixels,
                    HorizonPolicy.GeometricHorizon), cancellationToken) : null
        };
        var queryCeiling = StellarExposureRenderPlan.BestCaseMagnitudeCeiling(initialRenderOptions,
            _options.MinimumStellarSignalToNoise);
        var content = sceneContent?.Running;
        var depth = content?.Depth;
        var catalogMagnitude = depth?.VirtualSkyMaximumMagnitude ?? _options.MaximumMagnitude;
        var selectedMagnitude = Math.Min(catalogMagnitude, queryCeiling ?? -30);
        // Read once per capture so a limit the operator saves applies to the next exposure.
        var exhaustiveStars = depth is null
            ? _options.StellarCandidateSelection == VirtualSkyStellarCandidateSelection.Exhaustive
            : depth.VirtualSkySelection == SceneStellarSelection.Exhaustive;
        var stellarSelection = exhaustiveStars
            ? StellarCandidateSelection.Exhaustive
            : StellarCandidateSelection.BrightestSupported;
        var stellarLimit = depth?.VirtualSkyMaximumCandidates ?? (exhaustiveStars
            ? _options.MaximumResults
            : sceneObjectBound?.VirtualSkyOverride ?? _options.BrightestCandidateCap);
        if (stellarLimit is < 1 or > 100000)
        {
            throw new InvalidOperationException("The scene object limit must be between 1 and 100000.");
        }
        var sceneRequest = new VisibleSceneRequest(
            sceneUtc,
            new ObserverLocation(observatory.LatitudeDegrees, observatory.LongitudeDegrees,
                observatory.ElevationMeters),
            renderProjection,
            // The midpoint query follows the renderer admission depth. Publication applies its own object budget.
            new CatalogQuery(selectedMagnitude, stellarLimit),
            metadata,
            horizonPolicy: HorizonPolicy.GeometricHorizon,
            projectionVersion: config.Rig.Optics.CalibrationVersion,
            algorithmVersion: "visible-scene-iau1976-constellation-v2",
            constellationIds: content?.ConstellationIds ?? _options.ConstellationIds,
            solarSystemBodies: ParseSolarSystemBodies(_options.SolarSystemBodies),
            includeConstellationEndpointStars: _options.IncludeConstellationEndpointStars);
        using var stageProcess = Process.GetCurrentProcess();
        TimeSpan ReadProcessCpu()
        {
            stageProcess.Refresh();
            return stageProcess.TotalProcessorTime;
        }
        var projectionCpuStarted = ReadProcessCpu();
        var projectionStarted = Stopwatch.GetTimestamp();
        var stellarGeometry = await new StellarExposureGeometryBuilder(catalog, constellationTopology).BuildAsync(sceneRequest,
            virtualExposure.CelestialStartUtc, setpoint.Exposure,
            new StellarExposureGeometryOptions(stellarLimit, _options.MaximumStellarSamples,
                Math.Min(_options.MaximumStellarStepPixels,
                    TemporalPointSpreadRaster.MaximumTemporalStepPixels(psfSigmaPixels, psfRadiusPixels)),
                psfRadiusPixels,
                _cloudField?.Definition.TemporalSampleCount ?? 1,
                Selection: stellarSelection), cancellationToken).ConfigureAwait(false);
        var projectionMilliseconds = Stopwatch.GetElapsedTime(projectionStarted).TotalMilliseconds;
        var projectionProcessCpuMilliseconds = (ReadProcessCpu() - projectionCpuStarted).TotalMilliseconds;
        var stellarSettings = new StellarExposureRenderSettings(_options.MinimumStellarSignalToNoise,
            _options.MaximumStellarKernelCellVisits, _options.MaximumStellarSparsePixels,
            useNativeReadout ? _resolvedReadout!.Geometry.BinX : 1,
            useNativeReadout ? _resolvedReadout!.Geometry.BinY : 1,
            !useNativeReadout || _resolvedReadout!.Profile.BinningAlgorithm != FrameBinningAlgorithm.DigitalSumV1);
        var predictionCpuStarted = ReadProcessCpu();
        var predictionStarted = Stopwatch.GetTimestamp();
        var stellarPlan = StellarExposureRenderPlan.Prepare(stellarGeometry, initialRenderOptions, stellarSettings, cancellationToken);
        var predictionMilliseconds = Stopwatch.GetElapsedTime(predictionStarted).TotalMilliseconds;
        var predictionProcessCpuMilliseconds = (ReadProcessCpu() - predictionCpuStarted).TotalMilliseconds;
        DeepSkyRenderPlan? deepSkyPlan = null;
        IDeepSkyCatalog? activeRenderDeepSkyCatalog = null;
        PerCaptureOutlineCachingDeepSkyCatalog? outlineCachingCatalog = null;
        DeepSkyObject[]? dsoCandidates = null;
        var dsoQueryMatchCount = 0;
        var deepSkyCandidateSelectMilliseconds = 0d;
        var deepSkyPrepareMilliseconds = 0d;
        var deepSkyPrepareProcessCpuMilliseconds = 0d;
        if (_options.RenderDeepSkySources is { Enabled: true } deepSkyRender)
        {
            var dsoCpuStarted = ReadProcessCpu();
            var dsoStarted = Stopwatch.GetTimestamp();
            activeRenderDeepSkyCatalog = (catalog as IDeepSkyCatalogSource)?.DeepSky;
            if (activeRenderDeepSkyCatalog is null && deepSkyRender.SyntheticScenario is not { AdditionalObjects.Count: > 0 })
            {
                throw new InvalidOperationException(
                    "Extended deep-sky rendering requires an installed deep-sky catalog or declared synthetic scenario.");
            }
            var captureDeepSkyCatalog = activeRenderDeepSkyCatalog;
            if (activeRenderDeepSkyCatalog is not null &&
                activeRenderDeepSkyCatalog is not DeepSkyCatalog &&
                string.IsNullOrWhiteSpace(activeRenderDeepSkyCatalog.Semantics.SnapshotIdentity?.DatabaseSha256))
            {
                outlineCachingCatalog = new PerCaptureOutlineCachingDeepSkyCatalog(activeRenderDeepSkyCatalog);
                captureDeepSkyCatalog = outlineCachingCatalog;
            }
            if (SelectDeepSkyRenderCandidates(captureDeepSkyCatalog, deepSkyRender, sceneRequest) is { } selectedCandidates)
            {
                dsoCandidates = selectedCandidates.Candidates;
                dsoQueryMatchCount = selectedCandidates.QueryMatchCount;
            }
            deepSkyCandidateSelectMilliseconds = Stopwatch.GetElapsedTime(dsoStarted).TotalMilliseconds;
            var dsoSettings = new DeepSkyRenderSettings(
                MinimumSignalToNoise: deepSkyRender.MinimumSignalToNoise,
                MaximumCandidates: deepSkyRender.MaximumCandidates,
                MaximumRenderedSources: deepSkyRender.MaximumRenderedSources,
                SamplesPerProjectedPixel: deepSkyRender.SamplesPerProjectedPixel,
                PsfSigmaPixels: initialRenderOptions.PsfSigmaPixels,
                PsfRadiusPixels: initialRenderOptions.PsfRadiusPixels,
                HorizonPolicy: sceneRequest.HorizonPolicy,
                Refraction: sceneRequest.Refraction,
                PreferCatalogOutlines: deepSkyRender.PreferCatalogOutlines,
                PreferredOutlineLevel: deepSkyRender.PreferredOutlineLevel,
                AllowSurfaceBrightnessB25Fallback: deepSkyRender.AllowSurfaceBrightnessB25Fallback,
                CelestialDiffuseBackgroundElectronsPerSecond: deepSkyRender.CelestialDiffuseBackgroundElectronsPerSecond,
                DigitalBinX: useNativeReadout ? _resolvedReadout!.Geometry.BinX : 1,
                DigitalBinY: useNativeReadout ? _resolvedReadout!.Geometry.BinY : 1,
                DigitalAverage: !useNativeReadout || _resolvedReadout!.Profile.BinningAlgorithm != FrameBinningAlgorithm.DigitalSumV1,
                SyntheticScenario: deepSkyRender.SyntheticScenario,
                ExposureStartUtc: virtualExposure.CelestialStartUtc,
                MaximumTemporalSamples: _options.MaximumStellarSamples,
                MaximumTemporalStepPixels: Math.Min(_options.MaximumStellarStepPixels,
                    TemporalPointSpreadRaster.MaximumTemporalStepPixels(psfSigmaPixels, psfRadiusPixels)),
                MinimumTemporalSamples: _cloudField?.Definition.TemporalSampleCount ?? 1);
            deepSkyPlan = DeepSkyRenderPlan.Prepare(
                sceneRequest,
                captureDeepSkyCatalog,
                dsoCandidates,
                stellarPlan.Sources.Select(static source => source.Source.Source),
                initialRenderOptions with { StellarExposure = stellarPlan },
                dsoSettings,
                cancellationToken);
            deepSkyPrepareMilliseconds = Stopwatch.GetElapsedTime(dsoStarted).TotalMilliseconds;
            deepSkyPrepareProcessCpuMilliseconds = (ReadProcessCpu() - dsoCpuStarted).TotalMilliseconds;
        }
        var referenceCpuStarted = ReadProcessCpu();
        var referenceStarted = Stopwatch.GetTimestamp();
        // The publication query can differ from renderer admission. Keep only stars that actually
        // contributed photons so the canonical VirtualSky stage retains its render authority.
        var referenceRequest = depth is not null && preview is null && stageProjectedScene
            ? new VisibleSceneRequest(sceneRequest.Utc, sceneRequest.Observer, sceneRequest.Projection,
                new CatalogQuery(depth.ProjectedSceneMaximumMagnitude, depth.ProjectedSceneMaximumResults), metadata,
                horizonPolicy: sceneRequest.HorizonPolicy, projectionVersion: sceneRequest.ProjectionVersion,
                algorithmVersion: sceneRequest.AlgorithmVersion, constellationIds: sceneRequest.ConstellationIds,
                solarSystemBodies: sceneRequest.SolarSystemBodies,
                includeConstellationEndpointStars: sceneRequest.IncludeConstellationEndpointStars)
            : sceneRequest;
        var renderScene = (await new VisibleSceneBuilder(catalog, constellationTopology, planetEphemeris)
            .BuildAsync(referenceRequest, cancellationToken).ConfigureAwait(false))
            .WithSelectedStars(stellarPlan.Sources.Select(static source => source.Source.Source.Id).ToHashSet(StringComparer.Ordinal));
        if (initialRenderOptions.SolarDisks is { } resolvedDisks)
        {
            // Annotations outline the same topocentric disks the sensor receives.
            renderScene = renderScene.WithResolvedBodies(resolvedDisks.Disks);
        }
        if (captureDeepSky is { Enabled: true } selected)
        {
            var deepSky = (catalog as IDeepSkyCatalogSource)?.DeepSky
                ?? throw new InvalidOperationException("Deep-sky annotations require an independently selected deep-sky catalog.");
            renderScene = renderScene.WithCuratedDeepSky(deepSky, selected.ToSelection());
        }
        else if (captureCurated is { Enabled: true } curated)
        {
            var deepSky = (catalog as IDeepSkyCatalogSource)?.DeepSky
                ?? throw new InvalidOperationException("Curated annotation requires an approved composed catalog.");
            renderScene = renderScene.WithCuratedDeepSky(deepSky, curated.ToSelection());
        }
        var referenceMilliseconds = Stopwatch.GetElapsedTime(referenceStarted).TotalMilliseconds;
        var referenceProcessCpuMilliseconds = (ReadProcessCpu() - referenceCpuStarted).TotalMilliseconds;
        var scene = useNativeReadout
            ? VisibleSceneReadoutTransform.ToOutput(
                renderScene, outputProjection, _resolvedReadout!.Geometry.BinX, _resolvedReadout.Geometry.BinY)
            : renderScene;
        var layout = _resolvedReadout is null
            ? new ImageLayout(sensor.WidthPixels, sensor.HeightPixels, sensor.PixelFormat,
                sensor.StrideBytes ?? checked(sensor.WidthPixels * ImageLayout.BytesPerPixel(sensor.PixelFormat)))
            : new ImageLayout(
                _resolvedReadout.Layout.Width,
                _resolvedReadout.Layout.Height,
                _resolvedReadout.Layout.PixelFormat,
                _resolvedReadout.Layout.StrideBytes);
        var sceneId = CreateSceneId(
            sceneRequest,
            setpoint,
            _options,
            sensor,
            planetEphemeris?.ModelVersion,
            constellationTopology?.Metadata);
        if (config.Rig.Readout is not null)
        {
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(
                sceneId,
                "\n",
                CaptureContractJson.ComputeCanonicalJsonSha256(config.Rig.Readout)))));
        }
        CatalogSnapshotIdentity? resolvedRenderDeepSkyCatalogIdentity = null;
        if (_options.RenderDeepSkySources is { Enabled: true } deepSkyRenderIdentity)
        {
            resolvedRenderDeepSkyCatalogIdentity = ResolveRenderDeepSkyCatalogIdentity(
                activeRenderDeepSkyCatalog,
                outlineCachingCatalog,
                dsoCandidates,
                dsoQueryMatchCount,
                deepSkyRenderIdentity.PreferCatalogOutlines,
                deepSkyRenderIdentity.SyntheticScenario);
            var renderCatalogIdentity = activeRenderDeepSkyCatalog is null
                ? "none"
                : CaptureContractJson.ComputeCanonicalJsonSha256(
                    activeRenderDeepSkyCatalog.Semantics with
                    {
                        SnapshotIdentity = resolvedRenderDeepSkyCatalogIdentity is { } snapshot
                            ? snapshot with { DatabaseSha256 = snapshot.DatabaseSha256.ToUpperInvariant() }
                            : null
                    });
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(
                sceneId,
                "\ndeep-sky-render-v1\n",
                DeepSkyRenderPlan.AlgorithmVersion,
                "\n",
                DeepSkySimulationParameters.CurrentSchemaVersion,
                "\n",
                CaptureContractJson.ComputeCanonicalJsonSha256(deepSkyRenderIdentity),
                "\n",
                renderCatalogIdentity))));
        }
        // The full identity binds both logical clocks. Controlled fixed-field realizations use
        // a separate celestial identity so advancing transient time does not redraw quiet noise.
        var stellarNoiseIdentity = sceneId;
        if (captureCurated is { Enabled: true } curatedIdentity)
        {
            // Presentation changes its scene authority, never the seed of the raw star/noise renderer.
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(
                sceneId, "\ncurated-annotations-v1\n", JsonSerializer.Serialize(curatedIdentity.ToSelection())))));
        }
        if (captureDeepSky is { Enabled: true } deepSkyIdentity)
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(sceneId,
                "\nopenngc-query-v1\n", JsonSerializer.Serialize(deepSkyIdentity.ToSelection()), "\n",
                JsonSerializer.Serialize(renderScene.DeepSky?.CatalogIdentity)))));
        if (captureGraph is not null)
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sceneId + "\ngraph\n" + captureGraph.RevisionId)));
        sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(sceneId, "\n",
            CaptureContractJson.ComputeCanonicalJsonSha256(virtualExposure)))));
        if (namedPass is not null)
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(sceneId, "\n",
                namedPass.ParametersSha256))));
        if (preview is not null)
        {
            // A preview never shares an identity with a capture of the same instant, and binds the focus model.
            sceneId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(sceneId,
                "\nfocus-preview\n",
                focusModel?.ParametersSha256(_options.PsfSigmaPixels) ?? "fixed-psf", "\n",
                focusPosition?.ToString("R", CultureInfo.InvariantCulture) ?? "none"))));
        }
        var stageKey = preview is null && stageProjectedScene && stagingStore is not null
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
            : null;
        // Previews draw noise from their own negative sequence so the capture sequence is never consumed.
        var captureSequence = preview is not null
            ? -Interlocked.Increment(ref _focusPreviewSequence)
            : fixedSequence ?? (_cloudField is null && _transientScenario is null
                ? Interlocked.Increment(ref _captureSequence) - 1
                : CreateDeterministicCaptureSequence(stellarNoiseIdentity));
        var finalRenderOptions = initialRenderOptions with
        {
            StellarExposure = stellarPlan,
            DeepSkySources = deepSkyPlan,
            Seed = unchecked((namedPass?.Definition.Seed ?? 0) + (sensor.PixelFormat switch
            {
                CameraPixelFormat.Mono16 => CreateMonoOptions(setpoint, captureSequence, renderProjection, cloud, transient).Seed,
                CameraPixelFormat.BayerRggb16 => CreateBayerOptions(setpoint, captureSequence, renderProjection, cloud, transient).Seed,
                _ => initialRenderOptions.Seed
            }))
        };
        var renderCpuStarted = ReadProcessCpu();
        var renderStarted = Stopwatch.GetTimestamp();
        var render = useNativeReadout
            ? RenderNativeReadout(
                renderScene, layout, (Mono16SceneRenderOptions)finalRenderOptions, cancellationToken)
            : sensor.PixelFormat switch
            {
                CameraPixelFormat.Mono16 => Mono16SceneRenderer.Render(
                    scene, layout, (Mono16SceneRenderOptions)finalRenderOptions,
                    cancellationToken),
                CameraPixelFormat.Rgb24 => Rgb24CompatibilityRenderer.Render(
                    scene, layout, (Rgb24CompatibilityRenderOptions)finalRenderOptions, cancellationToken),
                CameraPixelFormat.BayerRggb16 => BayerRggb16Renderer.Render(
                    scene, layout, (BayerRggb16RenderOptions)finalRenderOptions,
                    cancellationToken),
                _ => throw new UnreachableException()
            };
        var renderMilliseconds = Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
        var renderProcessCpuMilliseconds = (ReadProcessCpu() - renderCpuStarted).TotalMilliseconds;
        if (_options.SyntheticCalibration is { } syntheticCalibration)
        {
            var affected = SyntheticCalibrationReferenceGenerator.ApplyToLightWithStatistics(
                new Linear16Frame(
                    layout.Width,
                    layout.Height,
                    layout.StrideBytes,
                    layout.PixelFormat,
                    render.Pixels),
                setpoint.Exposure,
                syntheticCalibration,
                cancellationToken);
            render = render with
            {
                Pixels = affected.PixelData,
                AlgorithmVersion = $"{render.AlgorithmVersion}+{SyntheticCalibrationReferenceGenerator.AlgorithmVersion}",
                Statistics = affected.Statistics
            };
        }
        PreparedVirtualCalibration? preparedVirtualCalibration = null;
        if (_options.VirtualCalibration is { } virtualCalibration)
        {
            preparedVirtualCalibration = GetOrCreatePreparedVirtualCalibration(
                _resolvedReadout!.Layout,
                virtualCalibration,
                setpoint.Gain,
                cancellationToken);
            var affected = VirtualCalibrationSourceGenerator.ApplyToLightWithStatistics(
                new CalibrationSourceFrame(_resolvedReadout!.Layout, render.Pixels),
                setpoint.Exposure,
                preparedVirtualCalibration,
                cancellationToken);
            render = render with
            {
                Pixels = affected.PixelData,
                AlgorithmVersion = $"{render.AlgorithmVersion}+{affected.AlgorithmVersion}",
                Statistics = affected.Statistics
            };
        }
        if (preview is null && stageKey is null)
        {
            sceneStore.Put(sceneId, scene);
        }
        var cloudProvenance = CreateCloudProvenance(_options.CloudScenario, timelineUtc, setpoint.Exposure);
        var transientProvenance = CreateTransientProvenance(
            transient is null ? null : namedPass?.Definition ?? _options.TransientScenario,
            timelineUtc, setpoint.Exposure, namedPass);
        var provenance = new SceneProvenance(
            sceneId,
            config.Rig.ProfileVersion,
            metadata.Name,
            metadata.Version,
            metadata.Checksum,
            config.Rig.Optics.ProjectionModel,
            RigProjectionContextFactory.AlgorithmVersion,
            sceneRequest.AlgorithmVersion,
            sensor.SensorRecipeVersion,
            metadata.SourceUrl,
            metadata.License,
            metadata.SchemaVersion,
            (catalog as ICelestialCatalogMetadataSource)?.PreprocessingVersion,
            stageKey is not null ? null : scene.Objects.Select(static item => new ProjectedObjectProvenance(
                item.Id, item.DisplayName, item.Pixel.X, item.Pixel.Y, item.Magnitude)).ToArray(),
            stageKey is not null ? null : scene.Segments.Select(static item => new ProjectedSegmentProvenance(
                item.ConstellationId, item.FromObjectId, item.ToObjectId,
                item.FromPixel.X, item.FromPixel.Y, item.ToPixel.X, item.ToPixel.Y, item.PartIndex)).ToArray(),
            sceneRequest.SolarSystemBodies.Count > 0 ? planetEphemeris?.ModelVersion : null,
            sceneRequest.ConstellationIds.Count > 0 ? constellationTopology?.Metadata.Version : null,
            sceneRequest.ConstellationIds.Count > 0 ? constellationTopology?.Metadata.SourceUrl : null,
            sceneRequest.ConstellationIds.Count > 0 ? constellationTopology?.Metadata.SourceSha256 : null,
            sceneRequest.ConstellationIds.Count > 0 ? constellationTopology?.Metadata.License : null,
            sceneRequest.ConstellationIds.Count > 0 ? constellationTopology?.Metadata.PreprocessingVersion : null,
            sceneRequest.ConstellationIds,
            sceneRequest.IncludeConstellationEndpointStars,
            RigProfileHashSha256: RigProjectionContextFactory.CreateProfileHashSha256(config.Rig),
            ProjectionCalibrationVersion: config.Rig.Optics.CalibrationVersion,
            CloudScenario: cloudProvenance,
            TransientScenario: transientProvenance,
            SceneUtc: sceneRequest.Utc,
            ProjectedSceneStageSchemaVersion: stageKey is null
                ? null
                : StagedProjectedSceneDocument.CurrentSchemaVersion,
            ProjectedSceneStageKey: stageKey,
            VirtualExposure: virtualExposure,
            ProjectedSceneSchemaVersion: stageKey is null ? null : scene.ProjectedSceneSchemaVersion,
            CatalogId: renderScene.ComputationProvenance.CatalogId,
            CatalogPackageVersion: renderScene.ComputationProvenance.CatalogPackageVersion,
            DeepSkyCatalog: renderScene.DeepSky?.CatalogIdentity ?? resolvedRenderDeepSkyCatalogIdentity,
            CaptureGraphRevisionId: captureGraph?.RevisionId);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sceneId"] = sceneId,
            ["stellarNoiseIdentity"] = stellarNoiseIdentity,
            ["stellarPhotometryModel"] = StellarVisibilityModel.AlgorithmVersion,
            ["stellarPhotometricBand"] = StellarVisibilityModel.PhotometricBand,
            ["stellarPredictionIdentityVersion"] = StellarExposureRenderPlan.PredictionIdentityVersion,
            ["stellarPredictionsSha256"] = stellarPlan.ComputePredictionsSha256(cancellationToken),
            ["stellarCandidateCount"] = stellarGeometry.CandidateCount.ToString(CultureInfo.InvariantCulture),
            ["stellarDirectionEvaluations"] = stellarGeometry.DirectionEvaluations.ToString(CultureInfo.InvariantCulture),
            ["stellarMaximumDirectionEvaluations"] = stellarGeometry.MaximumDirectionEvaluations.ToString(CultureInfo.InvariantCulture),
            ["stellarSupportedCount"] = stellarPlan.Predictions.Count.ToString(CultureInfo.InvariantCulture),
            ["stellarAdmittedCount"] = stellarPlan.Sources.Count.ToString(CultureInfo.InvariantCulture),
            ["stellarTemporalSamples"] = stellarPlan.TemporalSampleCount.ToString(CultureInfo.InvariantCulture),
            ["stellarPredictionCellVisits"] = stellarPlan.PredictionKernelCellVisits.ToString(CultureInfo.InvariantCulture),
            ["stellarRenderCellVisits"] = (render.StellarStatistics?.RenderKernelCellVisits ?? 0).ToString(CultureInfo.InvariantCulture),
            ["stellarNativeBufferPixels"] = (render.StellarStatistics?.NativeBufferPixels ?? 0).ToString(CultureInfo.InvariantCulture),
            ["stellarRenderPlanes"] = (render.StellarStatistics?.RenderPlanes ?? 0).ToString(CultureInfo.InvariantCulture),
            ["stellarMaximumCandidates"] = stellarLimit.ToString(CultureInfo.InvariantCulture),
            ["stellarCandidateSelection"] = stellarSelection.ToString(),
            ["stellarMaximumTemporalSamples"] = _options.MaximumStellarSamples.ToString(CultureInfo.InvariantCulture),
            ["stellarMaximumSampleMotionPixels"] = stellarGeometry.MaximumSampleMotionPixels.ToString("R", CultureInfo.InvariantCulture),
            ["stellarMaximumKernelCellVisitsPerPlane"] = _options.MaximumStellarKernelCellVisits.ToString(CultureInfo.InvariantCulture),
            ["stellarMaximumSparsePixels"] = _options.MaximumStellarSparsePixels.ToString(CultureInfo.InvariantCulture),
            ["stellarProjectionMilliseconds"] = projectionMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarProjectionProcessCpuMilliseconds"] = projectionProcessCpuMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarPredictionMilliseconds"] = predictionMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarPredictionProcessCpuMilliseconds"] = predictionProcessCpuMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarReferenceSceneMilliseconds"] = referenceMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarReferenceSceneProcessCpuMilliseconds"] = referenceProcessCpuMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarRenderMilliseconds"] = renderMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarRenderProcessCpuMilliseconds"] = renderProcessCpuMilliseconds.ToString("R", CultureInfo.InvariantCulture),
            ["stellarQueryCeiling"] = selectedMagnitude.ToString("R", CultureInfo.InvariantCulture),
            ["stellarSensitivityCeiling"] = queryCeiling?.ToString("R", CultureInfo.InvariantCulture) ?? "no-source-photons",
            ["stellarCatalogFidelityCeiling"] = catalogMagnitude.ToString("R", CultureInfo.InvariantCulture),
            ["stellarCatalogDepthLimiting"] = (queryCeiling is { } ceiling && catalogMagnitude <= ceiling).ToString(),
            ["stellarSkyBackgroundModel"] = StellarSkyBackgroundModel.AlgorithmVersion,
            ["stellarSolarBackgroundEphemerisModel"] = SolarBackgroundEphemeris.ModelVersion,
            ["stellarBackgroundElectronsPerSecond"] = initialRenderOptions.BackgroundElectronsPerSecond.ToString("R", CultureInfo.InvariantCulture),
            ["stellarSolarAltitudeDegrees"] = solarBackground.AltitudeDegrees.ToString("R", CultureInfo.InvariantCulture),
            ["stellarSolarRegime"] = solarBackground.Regime.ToString(),
            ["stellarBackgroundExplicit"] = _options.BackgroundElectronsPerSecond.HasValue.ToString(),
            ["skyIlluminationMode"] = _options.IlluminationMode.ToString(),
            ["skyIlluminationAlgorithm"] = initialRenderOptions.SkyIllumination is null
                ? StellarSkyBackgroundModel.AlgorithmVersion : SolarSkyIllumination.AlgorithmVersion,
            ["skyIlluminationEffective"] = _options.BackgroundElectronsPerSecond.HasValue
                ? "ExplicitUniformElectronRate" : _options.IlluminationMode.ToString(),
            ["skyExplicitBackgroundElectronsPerSecond"] = _options.BackgroundElectronsPerSecond?.ToString("R", CultureInfo.InvariantCulture) ?? "none",
            ["skySolarAzimuthDegrees"] = sunDirection.AzimuthDegrees.ToString("R", CultureInfo.InvariantCulture),
            ["visibleObjectCount"] = scene.Objects.Count.ToString(CultureInfo.InvariantCulture),
            ["constellationStrokeCount"] = scene.Segments.Count.ToString(CultureInfo.InvariantCulture),
            ["renderAlgorithm"] = render.AlgorithmVersion,
            ["renderMean"] = render.Statistics.Mean.ToString("R", CultureInfo.InvariantCulture),
            ["compatibilityLabel"] = render.CompatibilityLabel,
            ["includeConstellationEndpointStars"] = sceneRequest.IncludeConstellationEndpointStars.ToString()
        };
        if (preview is not null)
        {
            extra["focusPreview"] = "true";
            extra["focusPreviewFidelity"] = focusModel is null ? "virtual-fixed-psf" : "virtual-simulated-defocus";
            extra["psfSigmaPixels"] = psfSigmaPixels.ToString("R", CultureInfo.InvariantCulture);
            extra["psfRadiusPixels"] = psfRadiusPixels.ToString("R", CultureInfo.InvariantCulture);
            extra["psfBaseSigmaPixels"] = _options.PsfSigmaPixels.ToString("R", CultureInfo.InvariantCulture);
            extra["psfBaseRadiusPixels"] = _options.PsfRadiusPixels.ToString("R", CultureInfo.InvariantCulture);
            extra["simulatedFocusEnabled"] = SimulatedFocusOptions.Enabled.ToString();
        }
        if (focusModel is not null)
        {
            extra["simulatedFocusModel"] = VirtualSimulatedFocusOptions.ModelId;
            extra["simulatedFocusUnits"] = VirtualSimulatedFocusOptions.Units;
            extra["simulatedFocusPosition"] = focusPosition!.Value.ToString("R", CultureInfo.InvariantCulture);
            extra["simulatedFocusBestPosition"] = focusModel.BestPosition.ToString("R", CultureInfo.InvariantCulture);
            extra["simulatedFocusSigmaPixelsPerStep"] = focusModel.DefocusSigmaPixelsPerStep.ToString("R", CultureInfo.InvariantCulture);
            extra["simulatedFocusMaximumSigmaPixels"] = focusModel.MaximumSigmaPixels.ToString("R", CultureInfo.InvariantCulture);
            extra["simulatedFocusParametersSha256"] = focusModel.ParametersSha256(_options.PsfSigmaPixels);
        }
        if (initialRenderOptions.SolarDisks is { } diskPlan)
        {
            extra["solarDiskEphemeris"] = SolarDiskEphemeris.AlgorithmVersion;
            extra["solarDiskAlgorithm"] = SolarDiskRenderPlan.AlgorithmVersion;
            extra["solarDiskAppearance"] = JsonSerializer.Serialize(diskPlan.Disks);
        }
        if (deepSkyPlan is not null)
        {
            var deliveredDiagnostics = render.DeepSkyDiagnostics ?? deepSkyPlan.Diagnostics;
            var deliveredStatistics = render.DeepSkyStatistics ?? deepSkyPlan.Statistics;
            var serializeStarted = Stopwatch.GetTimestamp();
            var serializedDiagnostics = JsonSerializer.Serialize(deliveredDiagnostics, SerializerOptions);
            var deepSkyDiagnosticsSerializeMilliseconds = Stopwatch.GetElapsedTime(serializeStarted).TotalMilliseconds;

            extra["deepSkyRenderAlgorithm"] = DeepSkyRenderPlan.AlgorithmVersion;
            extra["deepSkyProfileSchemaVersion"] = DeepSkySimulationParameters.CurrentSchemaVersion;
            extra["deepSkyDiagnosticIdentityVersion"] = DeepSkyRenderPlan.DiagnosticIdentityVersion;
            extra["deepSkyDiagnosticsSha256"] = deliveredStatistics.DiagnosticsSha256;
            if (!string.Equals(deliveredStatistics.DiagnosticsSha256, deepSkyPlan.Statistics.DiagnosticsSha256, StringComparison.Ordinal))
            {
                extra["deepSkyNativeDiagnosticsSha256"] = deepSkyPlan.Statistics.DiagnosticsSha256;
            }
            extra["deepSkyCandidateCount"] = deliveredStatistics.CandidateCount.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyEligibleCount"] = deliveredStatistics.EligibleCount.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyAdmittedCount"] = deliveredStatistics.AdmittedCount.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyAnnotationOnlyCount"] = deliveredStatistics.AnnotationOnlyCount.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyUnresolvedPsfCount"] = deliveredStatistics.UnresolvedPsfCount.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyDarkAttenuationCount"] = deliveredStatistics.DarkAttenuationCount.ToString(CultureInfo.InvariantCulture);
            extra["deepSkySampledPoints"] = deliveredStatistics.TotalSampledPoints.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyRasterizedPixels"] = deliveredStatistics.TotalRasterizedPixels.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyKernelCellVisits"] = deliveredStatistics.TotalKernelCellVisits.ToString(CultureInfo.InvariantCulture);
            extra["deepSkyCandidateSelectMilliseconds"] = deepSkyCandidateSelectMilliseconds.ToString("R", CultureInfo.InvariantCulture);
            extra["deepSkyPrepareMilliseconds"] = deepSkyPrepareMilliseconds.ToString("R", CultureInfo.InvariantCulture);
            extra["deepSkyPrepareProcessCpuMilliseconds"] = deepSkyPrepareProcessCpuMilliseconds.ToString("R", CultureInfo.InvariantCulture);
            extra["deepSkyDiagnosticsSerializeMilliseconds"] = deepSkyDiagnosticsSerializeMilliseconds.ToString("R", CultureInfo.InvariantCulture);
            extra["deepSkyDiagnosticsBytes"] = Encoding.UTF8.GetByteCount(serializedDiagnostics).ToString(CultureInfo.InvariantCulture);
            extra["deepSkyDiagnostics"] = serializedDiagnostics;
        }
        if (cloudProvenance is not null)
        {
            extra["cloudScenarioId"] = cloudProvenance.ScenarioId;
            extra["cloudParametersSha256"] = cloudProvenance.ParametersSha256;
            extra["cloudAlgorithm"] = cloudProvenance.AlgorithmVersion;
        }
        if (transientProvenance is not null)
        {
            extra["transientScenarioId"] = transientProvenance.ScenarioId;
            extra["transientParametersSha256"] = transientProvenance.ParametersSha256;
            extra["transientAlgorithm"] = transientProvenance.AlgorithmVersion;
        }
        if (_options.SyntheticCalibration is { } calibration)
        {
            extra["syntheticCalibrationSchema"] = calibration.SchemaVersion;
            extra["syntheticCalibrationModelSha256"] =
                SyntheticCalibrationReferenceGenerator.ComputeModelIdentitySha256(calibration);
            extra["blackLevelAdu"] = calibration.BiasPedestalAdu.ToString(CultureInfo.InvariantCulture);
            extra["whiteLevelAdu"] = ushort.MaxValue.ToString(CultureInfo.InvariantCulture);
        }
        if (_options.VirtualCalibration is { } virtualCalibrationMetadata &&
            preparedVirtualCalibration is { } appliedVirtualCalibration)
        {
            extra["virtualCalibrationSchema"] = virtualCalibrationMetadata.SourceModel.SchemaVersion;
            extra["virtualCalibrationModelSha256"] = appliedVirtualCalibration.ModelIdentitySha256;
            extra["virtualCalibrationAlgorithm"] = VirtualCalibrationSourceGenerator.LightCorruptionAlgorithmVersion;
        }
        if (sensor.SimulationResponse is { } configuredResponse)
        {
            var response = ConfiguredSensorResponseResolver.Resolve(configuredResponse, setpoint.Gain);
            extra["sensorModel"] = configuredResponse.ModelVersion;
            extra["gainUnits"] = configuredResponse.GainUnits;
            extra["electronsPerAdu"] = response.ElectronsPerAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["readNoiseElectrons"] = response.ReadNoiseElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["fullWellElectrons"] = response.FullWellElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["sensorAdcBitDepth"] = response.AdcBitDepth.ToString(CultureInfo.InvariantCulture);
            extra["blackLevelAdu"] = response.BlackLevelAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["whiteLevelAdu"] = ((1 << response.AdcBitDepth) - 1).ToString(CultureInfo.InvariantCulture);
            extra["captureSequence"] = captureSequence.ToString(CultureInfo.InvariantCulture);
            if (configuredResponse.CalibrationStatus is { } calibrationStatus)
            {
                extra["responseCalibrationStatus"] = calibrationStatus;
            }
            if (sensor.PixelFormat == CameraPixelFormat.BayerRggb16)
            {
                extra["containerBitDepth"] = "16";
                extra["cfaPattern"] = "RGGB";
                extra["channelResponseModel"] = configuredResponse.ColorResponse!.Model;
            }
        }
        else if (_options.Asi174Sensor.Enabled)
        {
            var response = Asi174MmSensorModel.Resolve(setpoint.Gain, _options.Asi174Sensor.BlackLevelAdu);
            extra["sensorModel"] = Asi174MmSensorModel.Version;
            extra["gainUnits"] = "ZWO 0.1 dB";
            extra["electronsPerAdu"] = response.ElectronsPerAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["readNoiseElectrons"] = response.ReadNoiseElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["fullWellElectrons"] = response.FullWellElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["adcBitDepth"] = response.AdcBitDepth.ToString(CultureInfo.InvariantCulture);
            extra["blackLevelAdu"] = response.BlackLevelAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["whiteLevelAdu"] = "4095";
            extra["captureSequence"] = captureSequence.ToString(CultureInfo.InvariantCulture);
        }
        else if (_options.Asi178Sensor.Enabled)
        {
            var response = Asi178McSensorModel.Resolve(setpoint.Gain, _options.Asi178Sensor.BlackLevelContainerAdu);
            extra["sensorModel"] = Asi178McSensorModel.Version;
            extra["gainUnits"] = "ZWO 0.1 dB";
            extra["electronsPerAdu"] = response.ElectronsPerAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["readNoiseElectrons"] = response.ReadNoiseElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["fullWellElectrons"] = response.FullWellElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["sensorAdcBitDepth"] = "14";
            extra["containerBitDepth"] = "16";
            extra["cfaPattern"] = "RGGB";
            extra["blackLevelAdu"] = MapAsi178NativeCodeToRaw16(response.BlackLevelAdu).ToString(CultureInfo.InvariantCulture);
            extra["whiteLevelAdu"] = ushort.MaxValue.ToString(CultureInfo.InvariantCulture);
            extra["captureSequence"] = captureSequence.ToString(CultureInfo.InvariantCulture);
        }
        else if (_options.Asi676Enabled)
        {
            var response = Asi676SensorModel.Resolve(setpoint.Gain, _options.Asi676Sensor!.BlackLevelAdu);
            extra["sensorModel"] = Asi676SensorModel.Version;
            extra["gainUnits"] = "ZWO 0.1 dB";
            extra["electronsPerAdu"] = response.ElectronsPerAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["readNoiseElectrons"] = response.ReadNoiseElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["fullWellElectrons"] = response.FullWellElectrons.ToString("R", CultureInfo.InvariantCulture);
            extra["sensorAdcBitDepth"] = "12";
            extra["containerBitDepth"] = "16";
            extra["blackLevelAdu"] = response.BlackLevelAdu.ToString("R", CultureInfo.InvariantCulture);
            extra["whiteLevelAdu"] = "4095";
            extra["responseCalibrationStatus"] = "provisional-published-envelope";
            extra["captureSequence"] = captureSequence.ToString(CultureInfo.InvariantCulture);
            if (sensor.PixelFormat == CameraPixelFormat.BayerRggb16)
            {
                extra["cfaPattern"] = "RGGB";
                extra["channelResponseModel"] = "neutral-uncharacterized";
            }
        }
        if (_resolvedReadout is { } configuredReadout)
        {
            if (configuredReadout.Layout.BlackLevel is { } blackLevel)
            {
                extra["blackLevelAdu"] = blackLevel.ToString("R", CultureInfo.InvariantCulture);
            }
            if (configuredReadout.Layout.WhiteLevel is { } whiteLevel)
            {
                extra["whiteLevelAdu"] = whiteLevel.ToString("R", CultureInfo.InvariantCulture);
            }
        }
        var frameLayout = _resolvedReadout?.Layout ?? CreateFrameLayout(sensor, layout, extra);
        var layoutValidation = frameLayout.Validate();
        if (!layoutValidation.IsValid)
        {
            throw new InvalidOperationException($"VirtualSky produced an invalid frame layout ({layoutValidation.ReasonCode}).");
        }
        var frame = new CameraFrame(
            request.RequestedStartUtc.ToUniversalTime(), layout.Width, layout.Height, layout.PixelFormat,
            render.Pixels,
            new FrameMetadata(
                setpoint.Exposure,
                setpoint.Gain,
                _options.VirtualCalibration?.TemperatureC ?? _options.SyntheticCalibration?.TemperatureC ?? double.NaN,
                "VirtualSky",
                extra,
                Offset: _options.VirtualCalibration?.Offset,
                Scene: provenance),
            layout.StrideBytes)
        {
            Layout = frameLayout
        };
        cancellationToken.ThrowIfCancellationRequested();
        var readoutCompletedUtc = preview is null ? timeProvider.GetUtcNow().ToUniversalTime() : exposureEndedUtc;
        var result = new CaptureResult(frame, setpoint, timeProvider.GetElapsedTime(processingStartedTimestamp), request.Mode, false)
        {
            AcquisitionTiming = new CaptureAcquisitionTiming(
                exposureStartedUtc,
                exposureEndedUtc,
                readoutCompletedUtc < exposureEndedUtc ? exposureEndedUtc : readoutCompletedUtc)
        };
        if (stageKey is null || stagingStore is null) return result;
        var staged = false;
        try
        {
            var publishedScene = await stagingStore.StageVirtualSceneAsync(stageKey, sceneId, scene, cancellationToken)
                .ConfigureAwait(false);
            staged = true;
            cancellationToken.ThrowIfCancellationRequested();
            extra["visibleObjectCount"] = publishedScene.Objects.Count.ToString(CultureInfo.InvariantCulture);
            sceneStore.Put(sceneId, publishedScene);
            return result;
        }
        catch
        {
            try
            {
                if (stagingStore is ProjectedSceneStagingStore durableStaging)
                {
                    if (staged) await durableStaging.Lifecycle.ResolvePendingAsync(stageKey).ConfigureAwait(false);
                    durableStaging.Lifecycle.RequestReconciliation();
                }
                else
                {
                    await stagingStore.DeleteAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Capture failure or cancellation remains authoritative; host startup reconciles any orphan.
            }
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_virtualCalibrationCacheLock)
        {
            _preparedVirtualCalibration = null;
        }
        return ValueTask.CompletedTask;
    }

    private static (VirtualSkyCameraModuleOptions Options, ResolvedSensorReadout? Readout) ValidateConfiguration(
        CameraModuleConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var options = config.ModuleOptions is { } serialized
            ? JsonSerializer.Deserialize<VirtualSkyCameraModuleOptions>(serialized.GetRawText(), SerializerOptions)
                ?? new VirtualSkyCameraModuleOptions()
            : new VirtualSkyCameraModuleOptions();
        options.Validate();
        ValidateRig(config.Rig, options);
        var readout = config.Rig.Readout is null
            ? null
            : SensorReadoutResolver.Resolve(config.Rig.Sensor, config.Rig.Readout);
        ValidateVirtualCalibration(options.VirtualCalibration, readout);
        var outputWidth = readout?.Layout.Width ?? config.Rig.Sensor.WidthPixels;
        var outputHeight = readout?.Layout.Height ?? config.Rig.Sensor.HeightPixels;
        options.SyntheticCalibration?.Validate(outputWidth, outputHeight);
        options.TransientScenario?.ValidateSensorBounds(
            config.Rig.Sensor.WidthPixels,
            config.Rig.Sensor.HeightPixels);
        ValidatePixelFormat(config, options);
        return (options, readout);
    }

    private static void ValidateVirtualCalibration(
        VirtualCalibrationLightOptions? calibration,
        ResolvedSensorReadout? readout)
    {
        if (calibration is null)
        {
            return;
        }
        calibration.Validate();
        if (readout is null)
        {
            throw new ArgumentException(
                "Virtual calibration light corruption requires an explicit native readout.",
                nameof(readout));
        }
        _ = VirtualCalibrationSourceGenerator.Generate(
            VirtualCalibrationSourceKind.Bias,
            0,
            readout.Layout,
            calibration.BiasExposure,
            0,
            calibration.Offset,
            calibration.TemperatureC,
            calibration.SourceModel);
    }

    private PreparedVirtualCalibration GetOrCreatePreparedVirtualCalibration(
        FrameLayoutDescriptor layout,
        VirtualCalibrationLightOptions calibration,
        double gain,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var modelIdentitySha256 =
            VirtualCalibrationSourceGenerator.ComputeModelIdentitySha256(calibration.SourceModel);
        lock (_virtualCalibrationCacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_preparedVirtualCalibration is { } prepared &&
                prepared.Layout == layout &&
                prepared.BiasExposure == calibration.BiasExposure &&
                prepared.DarkExposure == calibration.DarkExposure &&
                prepared.FlatExposure == calibration.FlatExposure &&
                prepared.DefectExposure == calibration.DefectExposure &&
                prepared.Gain == gain &&
                prepared.Offset == calibration.Offset &&
                prepared.TemperatureC == calibration.TemperatureC &&
                string.Equals(prepared.ModelIdentitySha256, modelIdentitySha256, StringComparison.Ordinal))
            {
                return prepared;
            }

            prepared = VirtualCalibrationSourceGenerator.Prepare(
                layout,
                calibration.BiasExposure,
                calibration.DarkExposure,
                calibration.FlatExposure,
                calibration.DefectExposure,
                gain,
                calibration.Offset,
                calibration.TemperatureC,
                calibration.SourceModel,
                cancellationToken);
            _preparedVirtualCalibration = prepared;
            return prepared;
        }
    }

    private Mono16SceneRenderOptions CreateMonoOptions(
        CaptureSetpoint setpoint,
        long captureSequence,
        ProjectionContext projection,
        VirtualCloudRenderContext? cloud,
        VirtualTransientRenderContext? transient)
    {
        var configured = _config!.Rig.Sensor.SimulationResponse;
        var response = configured is not null
            ? ConfiguredSensorResponseResolver.Resolve(configured, setpoint.Gain)
            : _options.Asi174Sensor.Enabled
                ? Asi174MmSensorModel.Resolve(setpoint.Gain, _options.Asi174Sensor.BlackLevelAdu)
                : _options.Asi676Enabled
                    ? Asi676SensorModel.Resolve(setpoint.Gain, _options.Asi676Sensor!.BlackLevelAdu)
                    : null;
        var electronDomain = response is not null;
        return new Mono16SceneRenderOptions
        {
            ExposureSeconds = setpoint.Exposure.TotalSeconds,
            Gain = setpoint.Gain,
            MagnitudeZeroElectronsPerSecond = _options.MagnitudeZeroElectronsPerSecond,
            BackgroundElectronsPerSecond = _options.BackgroundElectronsPerSecond ?? (electronDomain
                ? SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(
                    _options.BortleClass,
                    _options.MagnitudeZeroElectronsPerSecond,
                    projection.FocalLengthXPixels,
                    projection.FocalLengthYPixels)
                : _options.ResolveBackgroundElectronsPerSecond()),
            PsfSigmaPixels = _options.PsfSigmaPixels,
            PsfRadiusPixels = _options.PsfRadiusPixels,
            VignettingStrength = _options.SyntheticCalibration is null ? _options.VignettingStrength : 0,
            Bias = _options.SyntheticCalibration is not null || electronDomain ? 0 : _options.Bias,
            ReadNoiseStandardDeviation = electronDomain ? 0 : _options.ReadNoiseStandardDeviation,
            ShotNoiseEnabled = configured?.ShotNoiseEnabled ??
                (_options.Asi174Sensor.Enabled || _options.Asi676Enabled || _options.ShotNoiseEnabled),
            DarkCurrentElectronsPerSecond = _options.SyntheticCalibration is null ? _options.DarkCurrentElectronsPerSecond : 0,
            DarkNoiseEnabled = (configured?.DarkNoiseEnabled ??
                (_options.Asi174Sensor.Enabled || _options.Asi676Enabled)) &&
                _options.DarkCurrentElectronsPerSecond > 0,
            Seed = electronDomain
                ? unchecked(_options.Seed + (int)(captureSequence * 104729))
                : _options.Seed,
            Cloud = cloud,
            Transient = transient,
            SensorResponse = response
        };
    }

    private Rgb24CompatibilityRenderOptions CreateRgbOptions(
        CaptureSetpoint setpoint,
        VirtualCloudRenderContext? cloud,
        VirtualTransientRenderContext? transient) => new()
        {
            ExposureSeconds = setpoint.Exposure.TotalSeconds,
            Gain = setpoint.Gain,
            MagnitudeZeroElectronsPerSecond = _options.MagnitudeZeroElectronsPerSecond,
            BackgroundElectronsPerSecond = _options.ResolveBackgroundElectronsPerSecond(),
            PsfSigmaPixels = _options.PsfSigmaPixels,
            PsfRadiusPixels = _options.PsfRadiusPixels,
            VignettingStrength = _options.SyntheticCalibration is null ? _options.VignettingStrength : 0,
            Bias = _options.Bias,
            ReadNoiseStandardDeviation = _options.ReadNoiseStandardDeviation,
            ShotNoiseEnabled = _options.ShotNoiseEnabled,
            DarkCurrentElectronsPerSecond = _options.SyntheticCalibration is null ? _options.DarkCurrentElectronsPerSecond : 0,
            Seed = _options.Seed,
            Cloud = cloud,
            Transient = transient
        };

    private BayerRggb16RenderOptions CreateBayerOptions(
        CaptureSetpoint setpoint,
        long captureSequence,
        ProjectionContext projection,
        VirtualCloudRenderContext? cloud,
        VirtualTransientRenderContext? transient) => new()
        {
            ExposureSeconds = setpoint.Exposure.TotalSeconds,
            Gain = setpoint.Gain,
            MagnitudeZeroElectronsPerSecond = _options.MagnitudeZeroElectronsPerSecond,
            BackgroundElectronsPerSecond = _config!.Rig.Sensor.SimulationResponse is not null
                ? _options.BackgroundElectronsPerSecond ?? SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(
                    _options.BortleClass,
                    _options.MagnitudeZeroElectronsPerSecond,
                    projection.FocalLengthXPixels,
                    projection.FocalLengthYPixels)
                : _options.ResolveBackgroundElectronsPerSecond(projection),
            PsfSigmaPixels = _options.PsfSigmaPixels,
            PsfRadiusPixels = _options.PsfRadiusPixels,
            VignettingStrength = _options.SyntheticCalibration is null ? _options.VignettingStrength : 0,
            ShotNoiseEnabled = _config.Rig.Sensor.SimulationResponse?.ShotNoiseEnabled ?? true,
            DarkCurrentElectronsPerSecond = _options.SyntheticCalibration is null ? _options.DarkCurrentElectronsPerSecond : 0,
            DarkNoiseEnabled = (_config.Rig.Sensor.SimulationResponse?.DarkNoiseEnabled ?? true) &&
                _options.SyntheticCalibration is null && _options.DarkCurrentElectronsPerSecond > 0,
            Seed = unchecked(_options.Seed + (int)(captureSequence * 104729)),
            Cloud = cloud,
            Transient = transient,
            ChannelResponse = ResolveBayerChannelResponse(_config.Rig.Sensor, _options),
            SensorResponse = _config.Rig.Sensor.SimulationResponse is { } configuredResponse
                ? ConfiguredSensorResponseResolver.Resolve(configuredResponse, setpoint.Gain)
                : _options.Asi178Sensor.Enabled
                    ? Asi178McSensorModel.Resolve(setpoint.Gain, _options.Asi178Sensor.BlackLevelContainerAdu)
                    : _options.Asi676Enabled
                        ? Asi676SensorModel.Resolve(setpoint.Gain, _options.Asi676Sensor!.BlackLevelAdu)
                        : new MonoSensorResponse
                        {
                            AdcBitDepth = 16,
                            FullWellElectrons = ushort.MaxValue,
                            ElectronsPerAdu = 1,
                            ReadNoiseElectrons = 0,
                            BlackLevelAdu = 0,
                            CompatibilityLabel = "Synthetic calibration ideal RGGB16 input"
                        },
            StoredCodeTransform = _resolvedReadout?.Layout.StoredCodeTransform ??
                (_options.Asi178Sensor.Enabled
                    ? FrameStoredCodeTransform.FullRangeScaledV1
                    : FrameStoredCodeTransform.RightAlignedV1),
            ContainerDepthBits = _resolvedReadout?.Layout.ContainerDepthBits ?? 16
        };

    internal static RgbChannelSettings ResolveBayerChannelResponse(SensorProfile sensor, VirtualSkyCameraModuleOptions options)
        => sensor.SimulationResponse?.ColorResponse is { } configuredColor
            ? new(configuredColor.Red, configuredColor.Green, configuredColor.Blue)
            : options.SyntheticCalibration is not null || options.Asi676Enabled
                ? new(1, 1, 1)
                : new(0.94, 1, 0.8);

    private FrameLayoutDescriptor CreateFrameLayout(
        SensorProfile sensor,
        ImageLayout imageLayout,
        IReadOnlyDictionary<string, string> metadata)
    {
        var is16Bit = sensor.PixelFormat is CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16;
        var (sampleDepth, containerDepth, packing, transform, levelSpace, blackLevel, whiteLevel) = _options switch
        {
            { Asi174Sensor.Enabled: true } =>
                (12, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.RightAlignedV1,
                    FrameLevelCodeSpace.NativeSample, ResolveMetadataLevel(metadata, "blackLevelAdu"), ResolveMetadataLevel(metadata, "whiteLevelAdu")),
            { Asi178Sensor.Enabled: true } =>
                (14, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.FullRangeScaledV1,
                    FrameLevelCodeSpace.StoredContainer, ResolveMetadataLevel(metadata, "blackLevelAdu"), ResolveMetadataLevel(metadata, "whiteLevelAdu")),
            { Asi676Enabled: true } =>
                (12, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.RightAlignedV1,
                    FrameLevelCodeSpace.NativeSample, ResolveMetadataLevel(metadata, "blackLevelAdu"), ResolveMetadataLevel(metadata, "whiteLevelAdu")),
            _ => (is16Bit ? 16 : 8, is16Bit ? 16 : 8, FrameSamplePacking.ByteAligned,
                FrameStoredCodeTransform.IdentityV1, FrameLevelCodeSpace.StoredContainer,
                ResolveMetadataLevel(metadata, "blackLevelAdu"), ResolveMetadataLevel(metadata, "whiteLevelAdu"))
        };
        return new FrameLayoutDescriptor(
            imageLayout.Width,
            imageLayout.Height,
            imageLayout.StrideBytes,
            imageLayout.PixelFormat,
            is16Bit ? FrameByteOrder.LittleEndian : FrameByteOrder.NotApplicable,
            sampleDepth,
            containerDepth,
            packing,
            sensor.PixelFormat == CameraPixelFormat.BayerRggb16
                ? ColorFilterArrayPattern.Rggb
                : ColorFilterArrayPattern.None,
            blackLevel,
            whiteLevel,
            imageLayout.RequiredByteLength)
        {
            Readout = new FrameReadoutDescriptor(
                imageLayout.Width,
                imageLayout.Height,
                0,
                0,
                imageLayout.Width,
                imageLayout.Height,
                1,
                1,
                FrameBinningAlgorithm.IdentityV1,
                sensor.PixelFormat == CameraPixelFormat.BayerRggb16 ? 0 : null,
                sensor.PixelFormat == CameraPixelFormat.BayerRggb16 ? 0 : null),
            StoredCodeTransform = transform,
            LevelCodeSpace = levelSpace
        };
    }

    private SceneRenderResult RenderNativeReadout(
        VisibleScene renderScene,
        ImageLayout outputLayout,
        Mono16SceneRenderOptions options,
        CancellationToken cancellationToken)
    {
        var resolved = _resolvedReadout ?? throw new InvalidOperationException("A resolved readout is required.");
        var nativeLayout = new ImageLayout(
            resolved.Geometry.RoiWidth,
            resolved.Geometry.RoiHeight,
            CameraPixelFormat.Mono16,
            checked(resolved.Geometry.RoiWidth * 2));
        var native = Mono16SceneRenderer.Render(renderScene, nativeLayout, options, cancellationToken);
        return MonoDigitalReadoutRenderer.Apply(
            native,
            nativeLayout,
            outputLayout,
            resolved.Profile,
            options.SensorResponse?.AdcBitDepth ?? 16,
            RigProjectionContextFactory.Create(_config!.Rig),
            cancellationToken);
    }

    private static bool RequiresNativeReadout(CameraRigConfig rig, ResolvedSensorReadout? resolved)
        => resolved is not null &&
            (resolved.Geometry.RoiX != 0 || resolved.Geometry.RoiY != 0 ||
             resolved.Geometry.RoiWidth != rig.Sensor.WidthPixels ||
             resolved.Geometry.RoiHeight != rig.Sensor.HeightPixels ||
              resolved.Geometry.BinX != 1 || resolved.Geometry.BinY != 1 ||
              resolved.Layout.PixelFormat != rig.Sensor.PixelFormat ||
              rig.Sensor.PixelFormat == CameraPixelFormat.Mono16 &&
              resolved.Layout.SampleDepthBits != NominalSampleDepth(rig.Sensor.PixelFormat) ||
              resolved.Layout.ByteOrder == FrameByteOrder.BigEndian);

    private static int NominalSampleDepth(CameraPixelFormat format)
        => format is CameraPixelFormat.Mono8 or CameraPixelFormat.Rgb24 ? 8 : 16;

    private static double? ResolveMetadataLevel(IReadOnlyDictionary<string, string> metadata, string key)
        => metadata.TryGetValue(key, out var value) && double.TryParse(
            value, NumberStyles.Float, CultureInfo.InvariantCulture, out var level)
            ? level
            : null;

    private static int MapAsi178NativeCodeToRaw16(double nativeCode)
        => (int)Math.Round(nativeCode * ushort.MaxValue / 16_383, MidpointRounding.AwayFromZero);

    private static void ValidateRig(CameraRigConfig rig, VirtualSkyCameraModuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(rig);
        if (rig.Sensor.PixelFormat is not (CameraPixelFormat.Mono16 or CameraPixelFormat.Rgb24 or CameraPixelFormat.BayerRggb16))
        {
            throw new NotSupportedException("VirtualSky supports Mono16, RGB24 compatibility, or BayerRggb16 output.");
        }

        if (rig.Sensor.SimulationResponse is { } simulationResponse)
        {
            ConfiguredSensorResponseResolver.Validate(simulationResponse);
            var configuredMono = rig.Sensor.PixelFormat == CameraPixelFormat.Mono16 &&
                rig.Sensor.ColorMode == SensorColorMode.Mono &&
                rig.Sensor.ResponseMode == SensorResponseMode.Monochrome;
            var configuredBayer = rig.Sensor.PixelFormat == CameraPixelFormat.BayerRggb16 &&
                rig.Sensor.ColorMode == SensorColorMode.Color &&
                rig.Sensor.ResponseMode == SensorResponseMode.BayerRaw &&
                simulationResponse.ColorResponse is not null;
            if (rig.Readout is null || !configuredMono && !configuredBayer)
            {
                throw new NotSupportedException(
                    "A configured sensor response requires a supported native sensor and an explicit readout descriptor.");
            }
            var pipeline = rig.Pipeline;
            var gainsAreSupported = pipeline.Envelope is { } envelope
                ? IsSupportedGain(envelope.MinGain, simulationResponse) &&
                  IsSupportedGain(envelope.MaxGain, simulationResponse)
                : IsSupportedGain(pipeline.DayGain, simulationResponse) &&
                  IsSupportedGain(pipeline.NightGain, simulationResponse);
            if (!gainsAreSupported)
            {
                throw new NotSupportedException(
                    "The pipeline gain range must be contained by the configured sensor response.");
            }
        }

        var resolved = rig.Readout is null ? null : SensorReadoutResolver.Resolve(rig.Sensor, rig.Readout);
        var nativeSampleDepth = rig.Sensor.SimulationResponse?.AdcBitDepth ?? options switch
        {
            { Asi174Sensor.Enabled: true } => 12,
            { Asi676Enabled: true } => 12,
            { Asi178Sensor.Enabled: true } => 14,
            _ => 16
        };
        // Cloud rendering already operates on the native scene. An explicit full-frame identity readout only
        // declares its linear levels; it needs no crop/bin coordinate adaptation or sample conversion.
        var identityCloudReadout = resolved is not null &&
            resolved.Geometry.RoiX == 0 && resolved.Geometry.RoiY == 0 &&
            resolved.Geometry.RoiWidth == rig.Sensor.WidthPixels && resolved.Geometry.RoiHeight == rig.Sensor.HeightPixels &&
            resolved.Geometry.BinX == 1 && resolved.Geometry.BinY == 1 &&
            resolved.Profile.BinningAlgorithm == FrameBinningAlgorithm.IdentityV1 &&
            resolved.Layout.PixelFormat == CameraPixelFormat.Mono16 &&
            resolved.Layout.SampleDepthBits == nativeSampleDepth &&
            resolved.Layout.StoredCodeTransform == FrameStoredCodeTransform.RightAlignedV1 &&
            resolved.Layout.ByteOrder == FrameByteOrder.LittleEndian;
        var requiresNativeReadout = RequiresNativeReadout(rig, resolved);
        if (requiresNativeReadout &&
            (rig.Sensor.PixelFormat != CameraPixelFormat.Mono16 ||
             resolved!.Layout.PixelFormat is not (CameraPixelFormat.Mono8 or CameraPixelFormat.Mono16) ||
             resolved.Profile.BinningAlgorithm == FrameBinningAlgorithm.ChargeSumV1 ||
             resolved.Profile.Packing != FrameSamplePacking.ByteAligned ||
             options.SyntheticCalibration is not null || options.CloudScenario is not null && !identityCloudReadout ||
             options.TransientScenario is { SensorTracks.Count: > 0 }))
        {
            throw new NotSupportedException(
                "VirtualSky native readout requires byte-aligned monochrome modes without sensor-plane transient tracks or synthetic calibration; clouds require full-frame native-depth identity readout.");
        }
        if (resolved is not null && resolved.Layout.SampleDepthBits > nativeSampleDepth)
        {
            throw new NotSupportedException("The output sample depth exceeds the configured native sensor response.");
        }
        if (resolved is not null && rig.Sensor.PixelFormat == CameraPixelFormat.BayerRggb16 &&
            resolved.Layout.SampleDepthBits != nativeSampleDepth)
        {
            throw new NotSupportedException("VirtualSky Bayer output currently requires the native sensor sample depth.");
        }
        if (rig.Sensor.SimulationResponse is { } configuredResponse)
        {
            if (rig.Sensor.PixelFormat == CameraPixelFormat.BayerRggb16 &&
                (requiresNativeReadout || resolved!.Layout.PixelFormat != CameraPixelFormat.BayerRggb16 ||
                 resolved.Layout.SampleDepthBits != configuredResponse.AdcBitDepth ||
                 resolved.Profile.BinningAlgorithm != FrameBinningAlgorithm.IdentityV1 ||
                 resolved.Profile.Packing != FrameSamplePacking.ByteAligned ||
                 resolved.Profile.StoredCodeTransform is not
                     (FrameStoredCodeTransform.RightAlignedV1 or FrameStoredCodeTransform.FullRangeScaledV1)))
            {
                throw new NotSupportedException(
                    "Configured Bayer response currently requires a full-frame, unbinned, little-endian Bayer readout at native sample depth.");
            }
            ValidateConfiguredReadoutLevels(configuredResponse, resolved!);
        }

        var model = RigProjectionContextFactory.ParseModel(rig.Optics.ProjectionModel);
        var fisheye = model != ProjectionModel.Perspective;
        if (fisheye && rig.Optics.LensKind is not (LensKind.Unspecified or LensKind.Fisheye) ||
            !fisheye && rig.Optics.LensKind is not (LensKind.Unspecified or LensKind.Rectilinear or LensKind.Telescope))
        {
            throw new NotSupportedException("Projection model and optical lens kind are incompatible.");
        }

        if (!double.IsFinite(rig.Optics.FieldOfViewDegrees) || rig.Optics.FieldOfViewDegrees <= 0 ||
            rig.Optics.FieldOfViewDegrees >= (fisheye ? 360 : 180) ||
            model == ProjectionModel.OrthographicFisheye && rig.Optics.FieldOfViewDegrees > 180 ||
            !double.IsFinite(rig.Optics.RollDegrees) || Math.Abs(rig.Optics.RollDegrees) > 1e-9 ||
            rig.Optics.Crop is not null)
        {
            throw new NotSupportedException("The optical field, crop, or legacy roll is unsupported.");
        }

        if (rig.Sensor.WidthPixels <= 0 || rig.Sensor.HeightPixels <= 0 || !double.IsFinite(rig.Sensor.PixelSizeMicrons) || rig.Sensor.PixelSizeMicrons <= 0 ||
            rig.Sensor.ByteOrder != SampleByteOrder.LittleEndian)
        {
            throw new ArgumentOutOfRangeException(nameof(rig), "Sensor geometry and little-endian layout must be valid.");
        }


        if (rig.Sensor.PixelFormat == CameraPixelFormat.Mono16 &&
            (rig.Sensor.ColorMode != SensorColorMode.Mono || rig.Sensor.ResponseMode != SensorResponseMode.Monochrome) ||
            rig.Sensor.PixelFormat == CameraPixelFormat.Rgb24 &&
            (rig.Sensor.ColorMode != SensorColorMode.Color || rig.Sensor.ResponseMode != SensorResponseMode.RenderedRgb) ||
            rig.Sensor.PixelFormat == CameraPixelFormat.BayerRggb16 &&
            (rig.Sensor.ColorMode != SensorColorMode.Color || rig.Sensor.ResponseMode != SensorResponseMode.BayerRaw))
        {
            throw new ArgumentException("Sensor color and response modes must agree with the selected pixel format.", nameof(rig));
        }

        _ = RigProjectionContextFactory.Create(rig);
    }

    private static bool IsSupportedGain(double gain, ConfiguredSensorResponseProfile response)
        => double.IsFinite(gain) && gain >= response.MinimumGainControl && gain <= response.MaximumGainControl;

    private static void ValidateConfiguredReadoutLevels(
        ConfiguredSensorResponseProfile response,
        ResolvedSensorReadout readout)
    {
        var profile = readout.Profile;
        var nativeBlack = checked((int)Math.Round(response.BlackLevelAdu, MidpointRounding.AwayFromZero));
        var shift = response.AdcBitDepth - profile.SampleDepthBits;
        var meaningfulBlack = shift == 0
            ? nativeBlack
            : (nativeBlack + (1 << (shift - 1))) >> shift;
        var meaningfulMaximum = (1 << profile.SampleDepthBits) - 1;
        if (profile.BinningAlgorithm == FrameBinningAlgorithm.DigitalSumV1)
        {
            meaningfulBlack = Math.Min(
                checked(meaningfulBlack * profile.BinX * profile.BinY),
                meaningfulMaximum);
        }
        var expectedBlack = profile.LevelCodeSpace == FrameLevelCodeSpace.NativeSample
            ? meaningfulBlack
            : MapStoredCode(meaningfulBlack, profile);
        var expectedWhite = profile.LevelCodeSpace == FrameLevelCodeSpace.NativeSample
            ? meaningfulMaximum
            : MapStoredCode(meaningfulMaximum, profile);
        if (profile.BlackLevel != expectedBlack || profile.WhiteLevel != expectedWhite)
        {
            throw new NotSupportedException(
                "Configured readout levels must match the sensor response, binning, and stored-code transform.");
        }
    }

    private static int MapStoredCode(int meaningfulCode, SensorReadoutProfile readout)
        => readout.StoredCodeTransform switch
        {
            FrameStoredCodeTransform.IdentityV1 or FrameStoredCodeTransform.RightAlignedV1 => meaningfulCode,
            FrameStoredCodeTransform.LeftShiftedV1 => meaningfulCode <<
                (readout.ContainerDepthBits - readout.SampleDepthBits),
            FrameStoredCodeTransform.FullRangeScaledV1 => checked((int)Math.Round(
                meaningfulCode * ((1 << readout.ContainerDepthBits) - 1d) /
                ((1 << readout.SampleDepthBits) - 1d),
                MidpointRounding.AwayFromZero)),
            _ => throw new ArgumentOutOfRangeException(nameof(readout))
        };

    private static string CreateSceneId(
        VisibleSceneRequest request,
        CaptureSetpoint setpoint,
        VirtualSkyCameraModuleOptions options,
        SensorProfile sensor,
        string? ephemerisModelVersion,
        ConstellationTopologyMetadata? constellationTopologyMetadata)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SerializeSceneIdentity(
            request, setpoint, options, sensor, ephemerisModelVersion, constellationTopologyMetadata))));

    private static string SerializeSceneIdentity(
        VisibleSceneRequest request,
        CaptureSetpoint setpoint,
        VirtualSkyCameraModuleOptions options,
        SensorProfile sensor,
        string? ephemerisModelVersion,
        ConstellationTopologyMetadata? constellationTopologyMetadata)
    {
        return JsonSerializer.Serialize(new
        {
            request.Utc,
            request.Observer,
            request.Projection,
            request.CatalogQuery,
            request.CatalogMetadata,
            request.Refraction,
            request.HorizonPolicy,
            request.ProjectionVersion,
            request.AlgorithmVersion,
            request.ConstellationIds,
            request.SolarSystemBodies,
            StellarMotionModel = StellarExposureGeometry.AlgorithmVersion,
            StellarRasterModel = TemporalPointSpreadRaster.AlgorithmVersion,
            StellarVisibilityModel = HVO.SkyMonitor.Imaging.StellarVisibilityModel.AlgorithmVersion,
            StellarRenderModel = StellarExposureRenderPlan.AlgorithmVersion,
            StellarSkyModel = options.IlluminationMode == VirtualSkyIlluminationMode.SolarDriven &&
                !options.BackgroundElectronsPerSecond.HasValue
                ? SolarSkyIllumination.AlgorithmVersion + (options.RenderSolarSystemDisks
                    ? "+" + SolarDiskEphemeris.AlgorithmVersion + "+" + SolarDiskRenderPlan.AlgorithmVersion : "")
                : StellarSkyBackgroundModel.AlgorithmVersion + (options.RenderSolarSystemDisks
                    ? "+" + SolarDiskEphemeris.AlgorithmVersion + "+" + SolarDiskRenderPlan.AlgorithmVersion : ""),
            SolarBackgroundEphemerisModel = SolarBackgroundEphemeris.ModelVersion,
            Setpoint = setpoint,
            Options = options,
            Sensor = sensor,
            EphemerisModelVersion = ephemerisModelVersion,
            ConstellationTopology = constellationTopologyMetadata
        }, SceneIdentitySerializerOptions);
    }

    /// <summary>
    /// Module <c>curatedAnnotations</c> stays authoritative when present, including an explicit disable.
    /// When the module omits it, the first enabled <c>ProjectedScene</c> step supplies the same object so an
    /// installed profile can opt in without rewriting the named rig's module options.
    /// </summary>
    private OpenNgcDeepSkyOptions? ResolveDeepSkyAnnotations(CapturePipelineConfig? pipeline = null)
    {
        foreach (var step in (pipeline ?? _config?.Pipeline)?.Steps ?? [])
            if (step.Enabled != false && IsProjectedSceneStep(step) && step.Options is { ValueKind: JsonValueKind.Object } options)
                return JsonSerializer.Deserialize<HVO.SkyMonitor.CameraAgent.Common.Capture.Processing.ProjectedSceneCaptureProcessingStepOptions>(
                    options.GetRawText(), ProjectedSceneSerializerOptions)?.DeepSkySelection();
        return null;
    }

    private CuratedDeepSkyOptions? ResolveCuratedAnnotations(CapturePipelineConfig? pipeline = null)
    {
        if (_options.CuratedAnnotations is { } module)
        {
            return module;
        }
        foreach (var step in (pipeline ?? _config?.Pipeline)?.Steps ?? [])
        {
            if (step.Enabled == false || !IsProjectedSceneStep(step) ||
                step.Options is not { ValueKind: JsonValueKind.Object } options)
            {
                continue;
            }
            if (!options.TryGetProperty("curatedAnnotations", out var curated) &&
                !options.TryGetProperty("CuratedAnnotations", out curated))
            {
                return null;
            }
            if (curated.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return null;
            }
            return JsonSerializer.Deserialize<CuratedDeepSkyOptions>(curated.GetRawText(), SerializerOptions)
                ?? throw new InvalidOperationException("ProjectedScene curatedAnnotations are invalid.");
        }
        return null;
    }

    private bool IsProjectedSceneStep(CaptureProcessingStepConfig step)
        => string.Equals(step.Type, "ProjectedScene", StringComparison.OrdinalIgnoreCase) ||
           _config?.Pipeline.SchemaVersion == CapturePipelineSchemaVersions.LegacyV1 &&
           step.Type.Contains("ProjectedSceneCaptureProcessingStep", StringComparison.Ordinal);

    private static JsonSerializerOptions CreateSceneIdentitySerializerOptions()
    {
        // Raw noise identity keeps the original default typed order and scalar writers. Only immutable
        // metadata is cached; annotation settings are bound separately after the raw identity is computed.
        // The candidate selection mode is not scene content: the request's catalog query binds the effective
        // star limit, and for one limit exhaustive selection either equals ranked selection exactly or refuses.
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(static typeInfo =>
        {
            if (typeInfo.Type != typeof(VirtualSkyCameraModuleOptions)) return;
            foreach (var name in new[]
            {
                nameof(VirtualSkyCameraModuleOptions.CuratedAnnotations),
                nameof(VirtualSkyCameraModuleOptions.DeepSky),
                nameof(VirtualSkyCameraModuleOptions.RenderDeepSkySources),
                nameof(VirtualSkyCameraModuleOptions.StellarCandidateSelection),
                // Bind package content to the named capture identity without using the file path to seed sensor noise.
                nameof(VirtualSkyCameraModuleOptions.NamedOrbitalPass)
            })
            {
                typeInfo.Properties.Remove(typeInfo.Properties.Single(property => property.Name == name));
            }
        });
        var options = new JsonSerializerOptions { TypeInfoResolver = resolver };
        options.MakeReadOnly();
        return options;
    }

    private static long CreateDeterministicCaptureSequence(string sceneId)
        => Convert.ToInt64(sceneId[..15], 16);

    private static CloudScenarioProvenance? CreateCloudProvenance(
        VirtualCloudScenarioDefinition? definition,
        DateTimeOffset integrationStartUtc,
        TimeSpan exposure)
    {
        if (definition is null)
        {
            return null;
        }

        var parameters = CaptureContractJson.Canonicalize(CaptureContractJson.SerializeToElement(definition));
        return new CloudScenarioProvenance(
            definition.SchemaVersion,
            definition.ScenarioId,
            definition.ScenarioVersion,
            VirtualCloudScenarioDefinition.CurrentAlgorithmVersion,
            CaptureContractJson.ComputeCanonicalJsonSha256(parameters),
            definition.Seed,
            definition.EpochUtc,
            integrationStartUtc,
            integrationStartUtc + exposure,
            definition.TemporalSampleCount,
            parameters);
    }

    private static TransientScenarioProvenance? CreateTransientProvenance(
        VirtualTransientScenarioDefinition? definition,
        DateTimeOffset integrationStartUtc,
        TimeSpan exposure,
        VirtualSkyNamedPass? namedPass)
    {
        if (definition is null)
        {
            return null;
        }

        var parameters = namedPass?.Parameters ?? CaptureContractJson.Canonicalize(CaptureContractJson.SerializeToElement(definition));
        return new TransientScenarioProvenance(
            definition.SchemaVersion,
            definition.ScenarioId,
            definition.ScenarioVersion,
            definition.Recurrence is null
                ? VirtualTransientScenarioDefinition.CurrentAlgorithmVersion
                : $"{VirtualTransientScenarioDefinition.CurrentAlgorithmVersion}+{VirtualTransientRecurrenceDefinition.CurrentAlgorithmVersion}",
            namedPass?.ParametersSha256 ?? CaptureContractJson.ComputeCanonicalJsonSha256(parameters),
            definition.Seed,
            definition.EpochUtc,
            integrationStartUtc,
            integrationStartUtc + exposure,
            definition.TemporalSampleCount,
            definition.SkyTracks.Count,
            definition.SensorTracks.Count,
            parameters);
    }

    internal const int MaximumDeepSkyCatalogQueryResults = 16_384;

    private static CatalogSnapshotIdentity? ResolveRenderDeepSkyCatalogIdentity(
        IDeepSkyCatalog? catalog,
        PerCaptureOutlineCachingDeepSkyCatalog? outlineCache,
        DeepSkyObject[]? selectedCandidates,
        int queryMatchCount,
        bool preferCatalogOutlines,
        DeepSkySyntheticScenario? syntheticScenario)
    {
        if (catalog is null)
        {
            return null;
        }
        if (catalog.Semantics.SnapshotIdentity is { } snapshot &&
            !string.IsNullOrWhiteSpace(snapshot.DatabaseSha256))
        {
            return snapshot;
        }

        var semantics = catalog.Semantics;
        // For immutable in-memory DeepSkyCatalog instances, use its lazily-cached full content hash (covering
        // semantics, objects, aliases including cross-references, tombstones, and outlines) in O(1) per capture.
        if (catalog is DeepSkyCatalog concreteCatalog)
        {
            return new CatalogSnapshotIdentity(
                CatalogId: $"{semantics.SourceName}:content",
                PackageVersion: semantics.SourceVersion,
                SchemaVersion: "in-memory-content-v1",
                PreprocessingVersion: "canonical-v2",
                DatabaseSha256: concreteCatalog.ContentSha256);
        }

        // For custom snapshotless IDeepSkyCatalog implementations, bind semantics, summary counts, and ONLY the
        // unified final effective selected candidates and their cached outlines so per-frame work stays strictly
        // bounded by MaximumCandidates without enumerating or querying outlines for displaced or unselected rows.
        var selectionSha256 = ComputeBoundedSelectionContentSha256(
            catalog, outlineCache, selectedCandidates, queryMatchCount, preferCatalogOutlines, syntheticScenario);
        return new CatalogSnapshotIdentity(
            CatalogId: $"{semantics.SourceName}:selection",
            PackageVersion: semantics.SourceVersion,
            SchemaVersion: "selection-content-v1",
            PreprocessingVersion: "canonical-json-v1",
            DatabaseSha256: selectionSha256);
    }

    private static string ComputeBoundedSelectionContentSha256(
        IDeepSkyCatalog catalog,
        PerCaptureOutlineCachingDeepSkyCatalog? outlineCache,
        DeepSkyObject[]? selectedCandidates,
        int queryMatchCount,
        bool preferCatalogOutlines,
        DeepSkySyntheticScenario? syntheticScenario)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("deep-sky-selection-content-v1\n"u8);
        var canonicalSemantics = CaptureContractJson.Canonicalize(CaptureContractJson.SerializeToElement(catalog.Semantics));
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(canonicalSemantics));
        hash.AppendData("\n"u8);
        hash.AppendData(Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"counts:{catalog.Objects.Count}:{catalog.AliasCount}:{catalog.Tombstones.Count}:{queryMatchCount}\n")));

        if (selectedCandidates is { Length: > 0 })
        {
            HashSet<string>? syntheticOutlineIds = null;
            if (preferCatalogOutlines && syntheticScenario?.AdditionalOutlines is { Count: > 0 } syntheticOutlines)
            {
                syntheticOutlineIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var outline in syntheticOutlines)
                {
                    syntheticOutlineIds.Add(outline.ObjectId);
                }
            }

            var sorted = new DeepSkyObject[selectedCandidates.Length];
            Array.Copy(selectedCandidates, sorted, selectedCandidates.Length);
            Array.Sort(sorted, static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));
            foreach (var item in sorted)
            {
                var canonicalObj = CaptureContractJson.Canonicalize(CaptureContractJson.SerializeToElement(item));
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(canonicalObj));
                hash.AppendData("\n"u8);
                if (preferCatalogOutlines && (syntheticOutlineIds is null || !syntheticOutlineIds.Contains(item.Id)))
                {
                    var outlines = outlineCache is not null
                        ? outlineCache.GetOutlines(item.Id)
                        : catalog.GetOutlines(item.Id);
                    if (outlines.Count > 0)
                    {
                        foreach (var outline in outlines.OrderBy(static o => o.Level))
                        {
                            var canonicalOutline = CaptureContractJson.Canonicalize(CaptureContractJson.SerializeToElement(outline));
                            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(canonicalOutline));
                            hash.AppendData("\n"u8);
                        }
                    }
                }
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static (DeepSkyObject[] Candidates, int QueryMatchCount)? SelectDeepSkyRenderCandidates(
        IDeepSkyCatalog? catalog,
        VirtualSkyDeepSkyRenderOptions options,
        VisibleSceneRequest sceneRequest)
    {
        if (catalog is null)
        {
            return options.SyntheticScenario?.AdditionalObjects is { Count: > 0 }
                ? (DeepSkyRenderPlan.SelectCandidates(null, options.SyntheticScenario, options.MaximumCandidates), 0)
                : null;
        }
        var projection = sceneRequest.Projection;
        var boresightHorizontal = new AltAzPoint(projection.BoresightAltitudeDegrees, projection.BoresightAzimuthDegrees);
        var boresightJ2000 = EquatorialPrecession.PrecessToJ2000(
            CoordinateTransforms.HorizontalToEquatorial(
                boresightHorizontal,
                sceneRequest.Utc,
                sceneRequest.Observer.LatitudeDegrees,
                sceneRequest.Observer.LongitudeDegrees),
            sceneRequest.Utc);
        var searchRadiusDegrees = Math.Min(180d, ProjectionSamplingBounds.OpticalRadiusDegrees(projection) + 15d);
        var cap = new J2000SphericalCap(
            boresightJ2000.RightAscensionHours,
            boresightJ2000.DeclinationDegrees,
            searchRadiusDegrees);

        var queryLimit = Math.Max(options.MaximumCandidates, MaximumDeepSkyCatalogQueryResults);
        var baseQuery = options.Query is { } query
            ? query.ToQuery(queryLimit) with { Region = cap }
            : new DeepSkyQuery(queryLimit, Region: cap);
        var queryResult = catalog.Query(baseQuery);
        var effectiveCandidates = DeepSkyRenderPlan.SelectCandidates(
            queryResult.Objects,
            options.SyntheticScenario,
            options.MaximumCandidates);
        return (effectiveCandidates, queryResult.MatchCount);
    }

    /// <summary>
    /// Scoped to a single capture for snapshotless custom <see cref="IDeepSkyCatalog"/> instances so
    /// <see cref="DeepSkyRenderPlan.Prepare"/> and capture identity hashing share the exact bounded outline lookups.
    /// </summary>
    private sealed class PerCaptureOutlineCachingDeepSkyCatalog(IDeepSkyCatalog inner) : IDeepSkyCatalog
    {
        private readonly Dictionary<string, IReadOnlyList<DeepSkyOutline>> _outlineCache = new(StringComparer.Ordinal);

        public DeepSkySemantics Semantics => inner.Semantics;
        public IReadOnlyList<DeepSkyObject> Objects => inner.Objects;
        public int AliasCount => inner.AliasCount;
        public IReadOnlyList<DeepSkyTombstone> Tombstones => inner.Tombstones;
        public bool TryGetObject(string objectId, out DeepSkyObject value) => inner.TryGetObject(objectId, out value);
        public IReadOnlyList<DeepSkyAlias> FindByAlias(string designation) => inner.FindByAlias(designation);
        public bool TryGetTombstone(string id, out DeepSkyTombstone tombstone) => inner.TryGetTombstone(id, out tombstone);
        public DeepSkyQueryResult Query(DeepSkyQuery query) => inner.Query(query);

        public IReadOnlyList<DeepSkyOutline> GetOutlines(string objectId)
        {
            if (!_outlineCache.TryGetValue(objectId, out var outlines))
            {
                outlines = inner.GetOutlines(objectId);
                _outlineCache[objectId] = outlines;
            }
            return outlines;
        }
    }

    private static SolarSystemBody[] ParseSolarSystemBodies(IEnumerable<string> names)
        => names.Select(name => Enum.Parse<SolarSystemBody>(name, true)).Distinct().ToArray();
}

/// <summary>Illumination affects incident sky only; celestial and acquisition clocks remain independent.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VirtualSkyIlluminationMode>))]
public enum VirtualSkyIlluminationMode
{
    LegacyScalarSolar,
    SolarDriven,
    ControlledNight
}

/// <summary>How a VirtualSky capture bounds the catalog stars it projects and renders.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VirtualSkyStellarCandidateSelection>))]
public enum VirtualSkyStellarCandidateSelection
{
    /// <summary>
    /// The brightest stars whose support crosses the frame during the exposure, up to the configured host or profile
    /// limit, defaulting to <see cref="VirtualSkyCameraModuleOptions.DefaultRendererCandidateCap"/>,
    /// plus constellation endpoint stars. Solar-system bodies are never counted.
    /// </summary>
    OperatorSceneObjectLimit,

    /// <summary>
    /// The complete <see cref="VirtualSkyCameraModuleOptions.MaximumResults"/> query, ignoring the operator limit; an
    /// exposure whose query exceeds it is refused. For qualification profiles that need full catalog depth.
    /// </summary>
    Exhaustive
}

/// <summary>Validated deterministic scene and simulated sensor parameters.</summary>
public sealed class VirtualSkyCameraModuleOptions
{
    public const int DefaultRendererCandidateCap = 2000;
    private readonly int? _maximumResults;

    /// <summary>Omitted default preserves existing serialized scene identities and scalar rendering.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VirtualSkyIlluminationMode IlluminationMode { get; init; }
    /// <summary>Opt-in resolved Sun/Moon disks with topocentric size/position and lunar phase.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RenderSolarSystemDisks { get; init; }
    public int Seed { get; init; } = 2025;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FixedSceneUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FixedSequenceStartUtc { get; init; }
    public double MaximumMagnitude { get; init; } = 6.5;
    public int MaximumResults
    {
        get => _maximumResults ?? 32768;
        init => _maximumResults = value;
    }

    internal int BrightestCandidateCap => _maximumResults ?? DefaultRendererCandidateCap;
    /// <summary>
    /// The omitted default honours the operator's scene object limit; <c>Exhaustive</c> opts a profile out. The scene
    /// identity excludes the mode and binds the effective limit through the catalog query instead.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VirtualSkyStellarCandidateSelection StellarCandidateSelection { get; init; }
    public double MinimumStellarSignalToNoise { get; init; } = 5;
    public int MaximumStellarSamples { get; init; } = 64;
    public double MaximumStellarStepPixels { get; init; } = .15;
    public long MaximumStellarKernelCellVisits { get; init; } = 100000000;
    public int MaximumStellarSparsePixels { get; init; } = 65536;
    public double MagnitudeZeroElectronsPerSecond { get; init; } = 1000;
    public double? BackgroundElectronsPerSecond { get; init; }
    public int BortleClass { get; init; } = 3;
    public double BortleThreeBackgroundElectronsPerSecond { get; init; } = 2;
    public double PsfSigmaPixels { get; init; } = 1;
    public double PsfRadiusPixels { get; init; } = 4;
    public double VignettingStrength { get; init; } = 0.25;
    public double Bias { get; init; } = 64;
    public double ReadNoiseStandardDeviation { get; init; } = 1.5;
    public bool ShotNoiseEnabled { get; init; }
    public double DarkCurrentElectronsPerSecond { get; init; }
    public Asi174MmSensorOptions Asi174Sensor { get; init; } = new();
    public Asi178McSensorOptions Asi178Sensor { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Asi676SensorOptions? Asi676Sensor { get; init; }
    internal bool Asi676Enabled => Asi676Sensor?.Enabled == true;
    public VirtualCloudScenarioDefinition? CloudScenario { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VirtualTransientScenarioDefinition? TransientScenario { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VirtualSkyNamedPassOptions? NamedOrbitalPass { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SyntheticCalibrationModelV1? SyntheticCalibration { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VirtualCalibrationLightOptions? VirtualCalibration { get; init; }
    public string CatalogName { get; init; } = "HYG";
    public string CatalogVersion { get; init; } = "4.4-fixture.1";
    public Uri CatalogSourceUrl { get; init; } = new("https://astronexus.com/projects/hyg");
    public string CatalogLicense { get; init; } = "CC BY-SA 4.0";
    public string CatalogChecksumSha256 { get; init; } = "7912C279A5C6FD3FC26FCEB35987B6CAA72425232E65DB991F28D657BA70B682";
    public string CatalogSchemaVersion { get; init; } = "3";
    public string RigProfileVersion { get; init; } = "virtual-asi174-v1";
    public IReadOnlyList<string> ConstellationIds { get; init; } = Array.Empty<string>();
    public bool IncludeConstellationEndpointStars { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CuratedDeepSkyOptions? CuratedAnnotations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenNgcDeepSkyOptions? DeepSky { get; init; }
    /// <summary>Opt-in parametric extended deep-sky raw pixel rendering; omitted preserves existing identities and pixels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VirtualSkyDeepSkyRenderOptions? RenderDeepSkySources { get; init; }
    public IReadOnlyList<string> SolarSystemBodies { get; init; } = Array.Empty<string>();

    /// <summary>Manual-focus preview model; unset uses the declared defaults and never affects ordinary captures.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VirtualSimulatedFocusOptions? SimulatedFocus { get; init; }

    internal void Validate()
    {
        SimulatedFocus?.Validate(PsfSigmaPixels);
        if (DeepSky is not null) _ = DeepSky.ToSelection();
        if (CuratedAnnotations is { } curated) _ = curated.ToSelection();
        RenderDeepSkySources?.Validate();
        new StellarExposureGeometryOptions(MaximumResults, MaximumStellarSamples, MaximumStellarStepPixels, PsfRadiusPixels).Validate();
        new StellarExposureRenderSettings(MinimumStellarSignalToNoise, MaximumStellarKernelCellVisits, MaximumStellarSparsePixels).Validate();
        if (!Enum.IsDefined(IlluminationMode) || !Enum.IsDefined(StellarCandidateSelection) ||
            !double.IsFinite(MaximumMagnitude) || MaximumResults is < 1 or > 100000 || BortleClass is < 1 or > 9 ||
            PsfSigmaPixels > 64 || PsfRadiusPixels < .75 ||
            BackgroundElectronsPerSecond is { } background && (!double.IsFinite(background) || background is < 0 or > 1e12) ||
            !double.IsFinite(BortleThreeBackgroundElectronsPerSecond) || BortleThreeBackgroundElectronsPerSecond < 0 ||
            CatalogSourceUrl is null || !CatalogSourceUrl.IsAbsoluteUri || CatalogChecksumSha256.Length != 64 ||
            FixedSceneUtc is { Offset: var sceneOffset } && sceneOffset != TimeSpan.Zero ||
            FixedSequenceStartUtc is { Offset: var sequenceOffset } && sequenceOffset != TimeSpan.Zero ||
            Asi174Sensor is null || Asi178Sensor is null ||
            (Asi174Sensor.Enabled ? 1 : 0) + (Asi178Sensor.Enabled ? 1 : 0) +
            (Asi676Enabled ? 1 : 0) > 1 ||
            ConstellationIds is null || ConstellationIds.Any(string.IsNullOrWhiteSpace) ||
            SyntheticCalibration is not null && VirtualCalibration is not null ||
            SolarSystemBodies is null || SolarSystemBodies.Any(name =>
                string.IsNullOrWhiteSpace(name) || !Enum.TryParse<SolarSystemBody>(name, true, out var body) || !Enum.IsDefined(body)))
        {
            throw new ArgumentOutOfRangeException(nameof(VirtualSkyCameraModuleOptions));
        }

        CloudScenario?.Validate();
        TransientScenario?.Validate();

        if (Asi174Sensor.Enabled)
        {
            _ = Asi174MmSensorModel.Resolve(0, Asi174Sensor.BlackLevelAdu);
            _ = Asi174MmSensorModel.Resolve(400, Asi174Sensor.BlackLevelAdu);
        }
        if (Asi178Sensor.Enabled)
        {
            _ = Asi178McSensorModel.Resolve(0, Asi178Sensor.BlackLevelContainerAdu);
            _ = Asi178McSensorModel.Resolve(400, Asi178Sensor.BlackLevelContainerAdu);
        }
        if (Asi676Enabled)
        {
            _ = Asi676SensorModel.Resolve(0, Asi676Sensor!.BlackLevelAdu);
            _ = Asi676SensorModel.Resolve(180, Asi676Sensor.BlackLevelAdu);
        }

        new Mono16SceneRenderOptions
        {
            MagnitudeZeroElectronsPerSecond = MagnitudeZeroElectronsPerSecond,
            BackgroundElectronsPerSecond = ResolveBackgroundElectronsPerSecond(),
            PsfSigmaPixels = PsfSigmaPixels,
            PsfRadiusPixels = PsfRadiusPixels,
            VignettingStrength = VignettingStrength,
            Bias = Bias,
            ReadNoiseStandardDeviation = ReadNoiseStandardDeviation,
            DarkCurrentElectronsPerSecond = DarkCurrentElectronsPerSecond
        }.Validate();
    }

    internal double ResolveBackgroundElectronsPerSecond()
        => BackgroundElectronsPerSecond ?? SkyBrightnessModel.BackgroundElectronsPerSecond(
            BortleClass, BortleThreeBackgroundElectronsPerSecond);

    internal double ResolveBackgroundElectronsPerSecond(ProjectionContext projection)
        => BackgroundElectronsPerSecond ?? (Asi174Sensor.Enabled || Asi178Sensor.Enabled || Asi676Enabled
            ? SkyBrightnessModel.PhotometricBackgroundElectronsPerSecond(
                BortleClass, MagnitudeZeroElectronsPerSecond,
                projection.FocalLengthXPixels, projection.FocalLengthYPixels)
            : ResolveBackgroundElectronsPerSecond());
}

public sealed record VirtualCalibrationLightOptions
{
    public VirtualCalibrationSourceModelV1 SourceModel { get; init; } = new();
    public TimeSpan BiasExposure { get; init; } = TimeSpan.FromMilliseconds(1);
    public TimeSpan DarkExposure { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan FlatExposure { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan DefectExposure { get; init; } = TimeSpan.FromMilliseconds(1);
    public double Offset { get; init; } = 1;
    public double TemperatureC { get; init; } = -10;

    internal void Validate()
    {
        SourceModel?.Validate();
        if (SourceModel is null || BiasExposure <= TimeSpan.Zero || DarkExposure <= TimeSpan.Zero ||
            FlatExposure <= TimeSpan.Zero || DefectExposure <= TimeSpan.Zero ||
            !double.IsFinite(Offset) || !double.IsFinite(TemperatureC))
        {
            throw new ArgumentOutOfRangeException(nameof(VirtualCalibrationLightOptions));
        }
    }

    internal VirtualCalibrationLightParameters CreateParameters(TimeSpan lightExposure, double gain)
        => new(
            BiasExposure,
            DarkExposure,
            FlatExposure,
            DefectExposure,
            lightExposure,
            gain,
            Offset,
            TemperatureC);
}

/// <summary>Configures the documented ASI174MM 12-bit electron-domain response.</summary>
public sealed class Asi174MmSensorOptions
{
    public bool Enabled { get; init; }

    /// <summary>Provisional native-ADU pedestal pending measurement of the installed camera offset.</summary>
    public double BlackLevelAdu { get; init; } = 64;
}

/// <summary>Configures the sourced ASI178MC 14-bit sensor response in its RAW16 container.</summary>
public sealed class Asi178McSensorOptions
{
    public bool Enabled { get; init; }

    /// <summary>Provisional RAW16 pedestal pending controlled bias characterization.</summary>
    public double BlackLevelContainerAdu { get; init; } = 64;
}

/// <summary>Opt-in configuration for deterministic parametric extended deep-sky raw pixel rendering in VirtualSky.</summary>
public sealed record VirtualSkyDeepSkyRenderOptions(
    bool Enabled = false,
    double MinimumSignalToNoise = 3.0,
    int MaximumCandidates = 128,
    int MaximumRenderedSources = 64,
    int SamplesPerProjectedPixel = 2,
    bool PreferCatalogOutlines = true,
    int PreferredOutlineLevel = DeepSkyOutline.WidestLevel,
    bool AllowSurfaceBrightnessB25Fallback = false,
    double CelestialDiffuseBackgroundElectronsPerSecond = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OpenNgcDeepSkyOptions? Query = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeepSkySyntheticScenario? SyntheticScenario = null)
{
    public void Validate()
    {
        new DeepSkyRenderSettings(
            MinimumSignalToNoise: MinimumSignalToNoise,
            MaximumCandidates: MaximumCandidates,
            MaximumRenderedSources: MaximumRenderedSources,
            SamplesPerProjectedPixel: SamplesPerProjectedPixel,
            PreferCatalogOutlines: PreferCatalogOutlines,
            PreferredOutlineLevel: PreferredOutlineLevel,
            AllowSurfaceBrightnessB25Fallback: AllowSurfaceBrightnessB25Fallback,
            CelestialDiffuseBackgroundElectronsPerSecond: CelestialDiffuseBackgroundElectronsPerSecond,
            SyntheticScenario: SyntheticScenario).Validate();
        if (Query is not null)
        {
            _ = Query.ToQuery(MaximumCandidates);
        }
    }
}

/// <summary>Configures the provisional shared ASI676MM/MC 12-bit response in a RAW16 container.</summary>
public sealed class Asi676SensorOptions
{
    public bool Enabled { get; init; }

    /// <summary>Provisional native 12-bit pedestal pending controlled bias characterization.</summary>
    public double BlackLevelAdu { get; init; } = 64;
}
