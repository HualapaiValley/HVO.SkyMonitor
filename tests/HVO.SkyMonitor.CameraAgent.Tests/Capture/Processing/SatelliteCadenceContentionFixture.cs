using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Orbital;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using HVO.SkyMonitor.CameraAgent.Common.SpaceWeather.Fetch;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Orbital;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

internal sealed class SatelliteCadenceContentionFixture(string root, SiloInfrastructureFixture.Bucket bucket, ServiceProvider services)
    : IAsyncDisposable
{
    internal static readonly DateTimeOffset Epoch = new(2026, 10, 20, 13, 3, 40, TimeSpan.Zero);
    internal static readonly TimeSpan Cadence = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan Shutter = TimeSpan.FromMilliseconds(750);
    internal const string TracksNode = "satellite";
    internal const string LayerNode = "satellite-layer";
    internal const string CatalogNumber = "25544";
    internal const int OptionalLaneLimit = 2;

    internal ServiceProvider Services { get; } = services;
    internal SiloTestStore Objects => bucket.Store;
    internal RawCaptureIngress Ingress => Get<RawCaptureIngress>();
    internal TimeProvider Clock => Get<TimeProvider>();
    internal CameraModuleConfig Configuration { get; private set; } = null!;
    internal T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    internal static SatelliteCadenceContentionFixture Open(string root, TimeProvider clock, CaptureSatelliteFixture input,
        HttpMessageHandler? transport = null, Func<OrbitalSnapshotReader, IOrbitalSnapshotReader>? readSnapshot = null,
        SiloInfrastructureFixture.Bucket? bucket = null, ICameraAgentOrbitalPlanningEngineFactory? planning = null,
        bool enableCausal = true, int optionalLaneLimit = OptionalLaneLimit, bool supplyMeasuredPose = false,
        bool exerciseRetention = false, HttpMessageHandler? spaceWeather = null, bool transientRequired = false)
    {
        bucket ??= new();
        var settings = new Dictionary<string, string?>
        {
            ["CameraAgent:RawIngressRoot"] = root,
            ["CameraAgent:RawIngressReserveBytes"] = "0",
            ["CameraAgent:OrbitalElements:Enabled"] = "true",
            ["CameraAgent:SpaceWeather:Enabled"] = spaceWeather is null ? "false" : "true",
            ["CameraAgent:OrbitalElements:RequestTimeoutSeconds"] = "30",
            ["CameraAgent:CaptureDistribution:OptionalMaximumPendingCount"] = optionalLaneLimit.ToString(CultureInfo.InvariantCulture),
            [CameraAgentSatellitePlanningOptions.SectionName + ":Enabled"] = "true",
            ["CameraAgent:CaptureDistribution:PollIntervalMilliseconds"] = "100",
            ["CameraAgent:TransientDetection:Mode"] = "Edge",
            ["CameraAgent:TransientDetection:Required"] = transientRequired ? "true" : "false",
            ["CameraAgent:TransientDetection:StarMaximumMagnitude"] = "-30",
            ["CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled"] = enableCausal ? "true" : "false"
        };
        bucket.Configure(settings);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddAuthorizationBuilder()
            .AddPolicy(CameraAgentAuthorizationPolicyNames.OperationsReadV1, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(CameraAgentAuthorizationPolicyNames.OperationsMutateV1, policy => policy.RequireRole("Owner"));
        services.AddSingleton<AuthenticationStateProvider>(new LocalOperator());
        services.AddSingleton<ICameraAgentOrbitalUiService, CameraAgentOrbitalUiService>();
        services.AddLogging(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(clock);
        services.AddCameraAgentInfrastructure(configuration);
        if (spaceWeather is not null)
            services.AddHttpClient(SwpcSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => spaceWeather);
        services.AddCameraModule<VirtualSkyCameraModule>("VirtualSky");
        services.AddCameraAgentSatellitePlanning(configuration);
        if (exerciseRetention)
        {
            services.AddSingleton(provider =>
            {
                var settings = provider.GetRequiredService<SiloInstalledSettings>();
                var versionedStore = new SiloRetentionTests.TestRemoval(bucket.Store);
                return new SiloInstalledStorage(settings, provider.GetRequiredService<IOptions<CameraAgentHostOptions>>(),
                    clock, faults: null, decorateReadStore: null,
                    new SiloInstalledStore(settings, versionedStore, _ => ValueTask.FromResult(true)), payloadSpool: null,
                    capacity: SiloInfrastructureFixture.InMemoryCapacity);
            });
        }
        else
        {
            bucket.RegisterInstalledStorage(services);
        }
        services.AddSingleton<IStorageCapacityProvider>(SiloInfrastructureFixture.InMemoryCapacity);
        services.AddSingleton<ICameraAgentOrbitalTimeSource>(new PinnedTime(input.Time));
        services.AddSingleton<IDeploymentLocationProtector>(new OrbitalPassThroughLocationProtector());
        services.AddSingleton<ICelestialCatalog>(new FixtureCatalog());
        if (transport is not null)
        {
            services.AddHttpClient(CelesTrakGpSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        }
        else
        {
            services.AddSingleton<IOrbitalElementsProviderClient>(new UnexpectedFetch());
        }
        if (readSnapshot is not null)
            services.AddSingleton(provider => readSnapshot(provider.GetRequiredService<OrbitalSnapshotReader>()));
        if (planning is not null) services.AddSingleton(planning);
        if (supplyMeasuredPose)
            services.AddSingleton<ICameraAgentRetainedAstrometryService>(provider => new SatelliteCadencePose(
                provider.GetRequiredService<SqliteCaptureProcessingStore>(), input.Input.Plan.Observer));
        return new(root, bucket, services.BuildServiceProvider());
    }

    internal static CameraModuleConfig Profile(CaptureSatelliteFixture input, bool fullFrame, bool satellites = true,
        VirtualTransientScenarioDefinition? transient = null, bool presentation = true)
    {
        using var profile = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "virtual-asi174.full.json")));
        var rig = profile.RootElement.GetProperty("rig").Deserialize<CameraRigConfig>(SiloJson.Options)!;
        var camera = JsonNode.Parse(profile.RootElement.GetProperty("module").GetProperty("options").GetRawText())!.AsObject();
        if (!fullFrame)
        {
            rig = rig with
            {
                Sensor = new("cadence-mono-64", 64, 48, 5.86, SensorColorMode.Mono, CameraPixelFormat.Mono16,
                    SensorResponseMode.Monochrome, SensorRecipeVersion: "cadence-mono-v1"),
                Readout = new(new(0, 0, 64, 48), 1, 1, FrameBinningAlgorithm.IdentityV1, CameraPixelFormat.Mono16,
                    16, 16, FrameSamplePacking.ByteAligned, FrameStoredCodeTransform.IdentityV1, FrameLevelCodeSpace.StoredContainer, 0, ushort.MaxValue),
                Optics = rig.Optics with { PrincipalPointX = 32, PrincipalPointY = 24, ImageCircleRadiusPixels = 23 },
            };
        }
        rig = rig with
        {
            Pipeline = new(Cadence, Shutter, Shutter, 1, 1),
            ProfileVersion = fullFrame ? "cadence-contention-w1-v1" : "cadence-contention-w0-v1"
        };
        camera["fixedSceneUtc"] = Epoch;
        camera["maximumResults"] = 16;
        camera["stellarCandidateSelection"] = "OperatorSceneObjectLimit";
        camera["illuminationMode"] = "ControlledNight";
        if (!fullFrame) camera.Remove("asi174Sensor");
        if (transient is not null)
        {
            camera["fixedSequenceStartUtc"] = Epoch;
            camera["transientScenario"] = JsonSerializer.SerializeToNode(transient, SiloJson.Options);
        }
        var durable = new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal);
        var steps = new List<CaptureProcessingStepConfig>();
        if (presentation)
        {
            steps.AddRange([
                new("Calibration", "linear", DependsOn: ["$raw"], Publication: durable,
                    Options: JsonSerializer.SerializeToElement(new { strategy = "None" })),
                new("ProjectedScene", "scene", DependsOn: ["$raw"], Publication: durable),
                new("RollingCombination", "frame-mean", DependsOn: ["$raw"], Publication: durable,
                    Options: JsonSerializer.SerializeToElement(new { windowSize = 1 })),
                new("Preview", "preview", DependsOn: ["frame-mean"], Publication: durable),
                new("SceneStylePresentationLayerV1", "scene-layers", DependsOn: ["scene"], Publication: durable),
                new("FrameFactsPresentationLayerV1", "environment-layer", DependsOn: ["scene", "preview"], Publication: durable,
                    Options: JsonSerializer.SerializeToElement(new FrameFactsPresentationProcessingStepOptions
                    {
                        WidthPixels = rig.Sensor.WidthPixels,
                        HeightPixels = rig.Sensor.HeightPixels,
                        StackPreviewVariant = "default"
                    }))
            ]);
        }
        else
        {
            steps.Add(new("ProjectedScene", "scene", DependsOn: ["$raw"], Publication: durable));
        }
        var dependencies = presentation ? new List<string> { "preview", "scene-layers", "environment-layer" } : [];
        if (satellites)
        {
            steps.Add(new(CaptureSatelliteTracksProcessingStep.Alias, TracksNode, -1100, DependsOn: ["$raw"], Publication: durable,
                Options: JsonSerializer.SerializeToElement(new CaptureSatelliteTracksOptions
                {
                    CatalogNumbers = [CatalogNumber],
                    Bounds = new(1, 10, 4096, 1, 1, 256, 500, .5, .1),
                    OverrideTimeDataAvailableUtc = Epoch.AddDays(-1)
                })));
            steps.Add(new(CaptureSatelliteLayerProcessingStep.Alias, LayerNode, DependsOn: [TracksNode], Publication: durable));
            dependencies.Add(TracksNode);
            dependencies.Add(LayerNode);
        }
        if (presentation)
        {
            steps.Add(new("OverlayManifest", "manifest", DependsOn: dependencies, Publication: durable,
                Options: JsonSerializer.SerializeToElement(new OverlayManifestProcessingStepOptions
                {
                    BasePreviewVariant = "default",
                    UseSceneStyle = true,
                    UseRichFrameFacts = true,
                    EnvironmentFactsVariant = "presentation-metadata-facts-v3",
                    EnvironmentVariant = "environment-layer-v2",
                    SatelliteVariant = satellites ? "capture-satellites-v1-layer" : null,
                    SatelliteStatusVariant = satellites ? "capture-satellites-v1-status" : null
                })));
        }
        var storageInputs = presentation ? new[] { "$raw", "linear", "manifest" } : ["$raw", "scene", .. dependencies];
        steps.Add(new("Storage", "storage", DependsOn: storageInputs,
            Options: JsonSerializer.SerializeToElement(new SiloCaptureProcessingStepOptions { UpdateLatestFrame = false })));
        var schedule = profile.RootElement.GetProperty("schedule").Deserialize<CaptureScheduleDefinition>(SiloJson.Options)!;
        return input.Configuration with
        {
            AgentId = "satellite-cadence-contention",
            Module = new("VirtualSky", JsonSerializer.SerializeToElement(camera, SiloJson.Options)),
            Rig = rig,
            Pipeline = new(steps),
            Schedule = schedule with
            {
                SetpointProfiles = [schedule.SetpointProfiles.Single() with
                {
                    Exposure = Shutter,
                    Gain = 1,
                    CaptureInterval = Cadence
                }]
            }
        };
    }

    internal async Task InitializeAsync(CameraModuleConfig profile, CancellationToken token)
    {
        var site = profile.DeploymentLocation!;
        await Get<SiloInstalledStorage>().VerifyReadinessAsync(token).ConfigureAwait(false);
        await Get<IDeploymentLocationStore>().InitializeAsync(new(site.LocationId, site.Source, site.HorizontalAccuracyMeters,
            site.EffectiveFromUtc, site.EffectiveUntilUtc, profile.Observatory), token).ConfigureAwait(false);
        Configuration = await StoragePolicyRawIngressIntegrationTests.InitializeAsync(Services, profile).ConfigureAwait(false);
    }

    internal async Task<VirtualSkyCameraModule> OpenCameraAsync(TimeProvider deviceClock, CancellationToken token)
    {
        var camera = new VirtualSkyCameraModule(deviceClock, Get<ICelestialCatalog>(), Get<IProjectedSceneStore>(),
            constellationTopology: Get<IConstellationTopology>(), stagingStore: Get<IProjectedSceneStagingStore>());
        try
        {
            await camera.InitializeAsync(Configuration, token).ConfigureAwait(false);
            return camera;
        }
        catch
        {
            await camera.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static CaptureRequest Request(DateTimeOffset scheduled) =>
        new(scheduled, Cadence, CaptureMode.Still, new(Shutter, 1, null, null));

    internal async Task<Captured> CaptureAsync(VirtualSkyCameraModule camera, DateTimeOffset scheduled, CancellationToken token)
    {
        var request = Request(scheduled);
        var result = await camera.CaptureAsync(request, token).ConfigureAwait(false);
        var available = Stopwatch.GetTimestamp();
        var frame = result.Frame!;
        var submission = new CaptureLoopSubmission(request, result, scheduled, Cadence, Cadence);
        var receipt = await Ingress.AcceptAsync(Configuration, submission, token).ConfigureAwait(false);
        Assert.IsNotNull(receipt, "Raw admission must succeed for every completed exposure.");
        var descriptor = receipt.Manifest.Descriptor;
        Assert.AreEqual(ProcessingIdentity.ComputePayloadSha256(frame.PixelData), descriptor.Artifact.ChecksumSha256);
        Assert.AreEqual(frame.PixelData.Length, descriptor.Layout.ByteLength);
        return new(available, Stopwatch.GetTimestamp(), receipt, result.AcquisitionTiming!);
    }

    internal async ValueTask<CaptureLaneLease?> ClaimAsync(string laneName, CancellationToken token)
    {
        var lane = Get<CaptureLanePolicy>().Definitions.Single(lane => lane.Name == laneName);
        return await Ingress.ClaimAsync(lane, "cadence-contention", Configuration, token).ConfigureAwait(false);
    }

    internal async Task ProcessAsync(CaptureLaneLease lease, CancellationToken token)
    {
        var handler = Get<IEnumerable<ICaptureLaneHandler>>().Single(handler => handler.Lane == lease.Lane);
        var result = await handler.HandleAsync(lease.Context, token).ConfigureAwait(false);
        Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, result.Reason);
        await Ingress.CompleteAsync(lease, token).ConfigureAwait(false);
    }

    internal async Task<CaptureSatelliteStatusV1?> ReadViewAsync(Captured frame, CancellationToken token)
    {
        var presentation = await Get<ICameraAgentLayeredPresentationService>().GetAsync(frame.CaptureId, token)
            .ConfigureAwait(false);
        Assert.AreEqual(CameraAgentLayeredPresentationStatus.Found, presentation.Status, presentation.Reason);
        Assert.AreEqual(frame.CaptureId, presentation.Presentation!.CaptureId);
        Assert.IsFalse(presentation.Presentation.Svg.IsEmpty);
        Assert.AreEqual(presentation.Presentation.SvgChecksumSha256, ProcessingIdentity.ComputePayloadSha256(presentation.Presentation.Svg));
        return presentation.Presentation.Layers.SingleOrDefault(layer => layer.Kind == OrbitalTrackPresentation.LayerKind)?.Satellite;
    }

    internal async Task AssertExactRawAsync(Captured frame, CancellationToken token)
    {
        var bytes = await SiloInfrastructureFixture.ReadArtifactBytesAsync(Services, frame.RawId, token).ConfigureAwait(false);
        Assert.HasCount((int)frame.Receipt.Manifest.Descriptor.Layout.ByteLength, bytes);
        Assert.AreEqual(frame.RawSha256, ProcessingIdentity.ComputePayloadSha256(bytes));
        var retained = await Get<SqliteCaptureProcessingStore>().ReadReplaySourceAsync(frame.CaptureId, frame.RawId, token)
            .ConfigureAwait(false);
        Assert.AreEqual(frame.Receipt.CommittedManifestSha256, retained.RawCapture.CommittedManifestSha256);
        Assert.AreEqual(CaptureContractJson.ComputeDescriptorSha256(frame.Receipt.Manifest.Descriptor),
            CaptureContractJson.ComputeDescriptorSha256(retained.RawCapture.Manifest.Descriptor));
    }

    internal async Task<string> SeedSnapshotAsync(CaptureSatelliteFixture input, CancellationToken token)
    {
        var bytes = input.Snapshot.SerializePayload();
        var snapshot = OrbitalSnapshot.Create(input.Snapshot.Records, [input.Snapshot.Manifest.Sources.Single() with
        {
            RawSha256 = ProcessingIdentity.ComputePayloadSha256(bytes),
            RawLengthBytes = bytes.Length,
            TermsReference = "Normalized fixture carrier from the retained #529 orbital records."
        }], input.Snapshot.Manifest.Coverage);
        var store = Get<IOrbitalElementsStore>();
        var attempt = await store.TryBeginAttemptAsync("cadence-seed", OrbitalAttemptTrigger.Scheduled, token).ConfigureAwait(false);
        Assert.AreEqual(OrbitalAdmissionStatus.Admitted, attempt.Status);
        await store.PublishAndActivateAsync(attempt.AttemptId!, snapshot, bytes, token).ConfigureAwait(false);
        var prepared = await Get<OrbitalSnapshotReader>().ReadCurrentAsync(token).ConfigureAwait(false);
        Assert.AreEqual(snapshot.Manifest.ManifestSha256, prepared.Snapshot?.Manifest.ManifestSha256);
        return snapshot.Manifest.ManifestSha256;
    }

    internal async Task<OrbitalDataStatusView> ReadOrbitalStatusAsync(CancellationToken token)
    {
        var result = await Get<ICameraAgentOrbitalUiService>().GetAsync(token).ConfigureAwait(false);
        Assert.AreEqual(OperatorUiResultKind.Success, result.Kind, result.Message);
        Assert.IsNotNull(result.Value);
        return result.Value;
    }

    internal async Task<CameraAgentSatellitePassSearchRequest> SearchRequestAsync(int offset, CancellationToken token, string filter = CatalogNumber)
    {
        var start = Epoch.AddMinutes(2).AddSeconds(offset);
        var map = await Get<HVO.SkyMonitor.CameraAgent.Common.SkyMap.ICameraAgentSkyMapProjection>()
            .ProjectAsync(start, token).ConfigureAwait(false);
        return new(start, start.AddHours(6), filter, 0, map.Observer.CanonicalSha256, map.Geometry.RigProfileHashSha256);
    }

    internal async Task<LaneDisposition> ReadTransientDispositionAsync(Guid captureId, CancellationToken token)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.state, w.failure_reason
            FROM capture_lane_work w JOIN raw_captures c ON c.raw_capture_row_id = w.raw_capture_row_id
            WHERE c.capture_id = $capture AND w.lane_name = 'transient'
            """;
        command.Parameters.AddWithValue("$capture", captureId.ToString("N"));
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false), $"Transient disposition for {captureId}.");
        var value = new LaneDisposition(reader.GetString(0), await reader.IsDBNullAsync(1, token).ConfigureAwait(false) ? null : reader.GetString(1));
        Assert.IsFalse(await reader.ReadAsync(token).ConfigureAwait(false));
        return value;
    }

    internal async Task<(long Count, long Bytes, DateTimeOffset? OldestUtc)> ReadOptionalDispatchBacklogAsync(CancellationToken token)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(r.payload_length), 0), MIN(w.created_unix_ms)
            FROM capture_lane_work w JOIN raw_captures r ON r.raw_capture_row_id = w.raw_capture_row_id
            WHERE w.lane_name = 'transient' AND w.state IN ('pending', 'leased', 'retry_wait')
            """;
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        var oldest = await reader.IsDBNullAsync(2, token).ConfigureAwait(false)
            ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2));
        return (reader.GetInt64(0), reader.GetInt64(1), oldest);
    }

    internal async Task<(long Count, long Bytes, DateTimeOffset? OldestUtc)> ReadCausalBacklogAsync(CancellationToken token)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "journal", "causal-satellite-v1.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(length(payload) + COALESCE(length(waiting_pin), 0)), 0), MIN(expires_ticks)
            FROM work WHERE state = 0
            """;
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
        var oldest = await reader.IsDBNullAsync(2, token).ConfigureAwait(false)
            ? (DateTimeOffset?)null : new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero) - CausalSatelliteCoordinator.WorkLifetime;
        return (reader.GetInt64(0), reader.GetInt64(1), oldest);
    }

    public ValueTask DisposeAsync() => Services.DisposeAsync();

    internal sealed record Captured(long Available, long Admitted, RawCaptureReceipt Receipt, CaptureAcquisitionTiming Timing)
    {
        internal Guid CaptureId => Receipt.Manifest.Descriptor.Capture.CaptureId;
        internal Guid RawId => Receipt.Manifest.Descriptor.Artifact.ArtifactId;
        internal string RawSha256 => Receipt.Manifest.Descriptor.Artifact.ChecksumSha256;
    }

    internal sealed record LaneDisposition(string State, string? Reason);

    internal sealed class Gate
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task WaitAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            return _release.Task.WaitAsync(token);
        }
        internal void Release() => _release.TrySetResult();
    }

    internal sealed class HeldTransport(HttpStatusCode status, byte[]? csv = null) : HttpMessageHandler
    {
        internal Gate Gate { get; } = new();
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var response = new HttpResponseMessage(status);
            if (csv is not null)
            {
                response.Content = new ByteArrayContent(csv);
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            }
            return response;
        }
    }

    internal sealed class CadenceClock(DateTimeOffset utc, bool wallTime = false) : TimeProvider
    {
        private readonly long _created = Stopwatch.GetTimestamp();
        private long _offsetTicks;
        private readonly AsyncLocal<TimeSpan> _replayOffset = new();
        public override DateTimeOffset GetUtcNow() => utc.AddTicks(Interlocked.Read(ref _offsetTicks)) + _replayOffset.Value +
            (wallTime ? Stopwatch.GetElapsedTime(_created) : TimeSpan.Zero);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _offsetTicks, duration.Ticks);

        internal async Task<string> AtFixtureTimeAsync(DateTimeOffset instant, Func<Task<string>> action)
        {
            var prior = _replayOffset.Value;
            _replayOffset.Value += instant - GetUtcNow();
            try { return await action().ConfigureAwait(false); }
            finally { _replayOffset.Value = prior; }
        }
    }

    private sealed class FixtureCatalog : ICelestialCatalog, ICelestialCatalogMetadataSource
    {
        private readonly InMemoryCelestialCatalog _catalog = new(SatelliteCadenceFit.Catalog.Stars);
        public CatalogMetadata Metadata => SatelliteCadenceFit.Catalog.Metadata;
        public string PreprocessingVersion => "synthetic-v1";
        public IReadOnlyList<CelestialCatalogObject> Query(CatalogQuery query) => _catalog.Query(query);
        public ValueTask<IReadOnlyList<CelestialCatalogObject>> QueryCandidatesAsync(CatalogCandidateQuery query,
            CancellationToken cancellationToken = default) => _catalog.QueryCandidatesAsync(query, cancellationToken);
    }

    private sealed class LocalOperator : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(
            new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([
                new(ClaimTypes.NameIdentifier, "cadence-operator"), new(ClaimTypes.Role, "Owner")
            ], "cadence-fixture"))));
    }

    private sealed class UnexpectedFetch : IOrbitalElementsProviderClient
    {
        public ValueTask<OrbitalFetchResult> FetchAsync(CancellationToken cancellationToken) =>
            throw new AssertFailedException("This runtime has no scheduled provider occurrence.");
    }

    internal sealed class PinnedTime(OrbitalTimeData time) : ICameraAgentOrbitalTimeSource
    {
        public ValueTask<CameraAgentOrbitalTimeResolution> ResolveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new CameraAgentOrbitalTimeResolution(CameraAgentOrbitalTimeDataSource.Override,
                CameraAgentOrbitalTimeDataProblem.None, time));
        }

        public ValueTask<CameraAgentOrbitalTimeResolution> ResolveAsync(OrbitalUtcInterval window, CancellationToken cancellationToken) =>
            ResolveAsync(cancellationToken);
    }
}
