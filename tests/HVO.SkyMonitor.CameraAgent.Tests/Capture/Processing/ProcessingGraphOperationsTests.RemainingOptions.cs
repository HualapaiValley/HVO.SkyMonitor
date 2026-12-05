using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    [DataRow(33, true)]
    [DataRow(64, true)]
    [DataRow(65, false)]
    public void CaptureSatelliteTrackOptionsUseTheSharedTrackBound(int count, bool accepted)
    {
        var defaults = new CaptureSatelliteTracksOptions();
        Assert.AreEqual(64, defaults.Bounds.MaximumTracks);
        Assert.AreEqual(64, defaults.Bounds.MaximumObjects);
        var options = new CaptureSatelliteTracksOptions
        {
            CatalogNumbers = Enumerable.Range(1, count).Select(n => n.ToString(CultureInfo.InvariantCulture)).ToArray(),
            Bounds = defaults.Bounds with { MaximumTracks = count, MaximumObjects = count }
        };
        Assert.AreEqual(accepted, Validator.TryValidateObject(options, new(options), [], validateAllProperties: true));
    }

    [TestMethod]
    [DataRow("AstrometryPrediction")]
    [DataRow("MeasuredStellarAssociations")]
    [DataRow("MeasuredAstrometry")]
    [DataRow(ExposureAssociationProducts.StepAlias)]
    [DataRow(ExposureAstrometryCaptureProcessingStep.CenteredAlias)]
    [DataRow("CaptureSatelliteTracks")]
    [DataRow("CaptureSatelliteLayer")]
    [DataRow("Storage")]
    public void RemainingNodeDefaultsMatchRuntimeBinding(string alias)
    {
        object runtime = alias switch
        {
            "AstrometryPrediction" => new AstrometryPredictionCaptureProcessingStepOptions(),
            "MeasuredStellarAssociations" or ExposureAssociationProducts.StepAlias => new MeasuredStellarAssociationProcessingStepOptions(),
            "MeasuredAstrometry" or ExposureAstrometryCaptureProcessingStep.CenteredAlias => new MeasuredAstrometryCaptureOptions(),
            "CaptureSatelliteTracks" => new CaptureSatelliteTracksOptions(),
            "CaptureSatelliteLayer" => new CaptureSatelliteLayerOptions(),
            _ => new SiloCaptureProcessingStepOptions()
        };
        var descriptor = ProcessingNodeOptionsForm.DescriptorFor(alias);
        Assert.IsNotNull(descriptor);
        var defaults = ProcessingNodeOptionsCodec.Decode(descriptor, JsonSerializer.SerializeToElement(new { }));
        var bound = ProcessingNodeOptionsCodec.Decode(descriptor, JsonSerializer.SerializeToElement(runtime));
        Assert.IsTrue(defaults.IsValid);
        Assert.IsTrue(bound.IsValid);
        foreach (var option in defaults.Options)
            Assert.AreEqual(option.Value, bound.Get(option.Descriptor.Key).Value, option.Descriptor.Key);
        Assert.IsNull(ProcessingNodeOptionsCatalog.BuiltIn.Resolve(alias, descriptor.StepVersion + "-future").Descriptor);
    }

    [TestMethod]
    public void RegisteredNodesHaveOptionsPanelsOrAreSystemManaged()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-node-inventory");
        try
        {
            using var provider = CreateRemainingOptionsProvider(root);
            var managedAliases = new List<string>();
            foreach (var registration in provider.GetServices<CaptureProcessingStepRegistration>())
            {
                var descriptor = ProcessingNodeOptionsForm.DescriptorFor(registration.Alias);
                if (ExposureMeasurementProducts.IsSystemManagedStepAlias(registration.Alias))
                {
                    Assert.IsNull(descriptor, registration.Alias);
                    managedAliases.Add(registration.Alias);
                }
                else
                {
                    Assert.IsNotNull(descriptor, registration.Alias);
                }
            }
            CollectionAssert.AreEquivalent(new[] { ExposureMeasurementProducts.StepAlias, ExposureCatalogPredictionProducts.StepAlias }, managedAliases);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("AstrometryPrediction", "maximumMagnitude", "4.5")]
    [DataRow("MeasuredStellarAssociations", "outputVariant", "measured-custom")]
    [DataRow("MeasuredAstrometry", "captureStride", "120")]
    [DataRow("CaptureSatelliteTracks", "allowStaleDiagnostics", "True")]
    [DataRow("CaptureSatelliteLayer", "inputVariant", "tracks-custom")]
    public async Task RemainingNodeOptionsPersistAcrossRestartWithExplicitActivationAndRollback(string alias, string key, string value)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-remaining-options");
        try
        {
            var pipeline = RemainingOptionsPipeline(root);
            if (alias == AstrometryPredictionCaptureProcessingStep.Alias)
            {
                pipeline = pipeline with
                {
                    Steps = [.. pipeline.Steps, new(alias, alias, DependsOn: ["$raw"], Required: false,
                        Publication: new(CaptureProcessingPersistenceMode.DurableLocal))]
                };
            }
            var configuration = CreateConfiguration() with { Pipeline = pipeline };
            string sourceRevision;
            string editedRevision;
            string storedSource;
            using (var provider = CreateRemainingOptionsProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var initial = await operations.EnsureConfiguredBasicAsync(configuration, CancellationToken.None).ConfigureAwait(false);
                sourceRevision = initial.ActiveRevisionId;
                storedSource = JsonSerializer.Serialize(await operations.ReadRevisionPipelineAsync(sourceRevision, CancellationToken.None).ConfigureAwait(false));
                var model = ProcessingGraphDraftModel.FromPipeline(pipeline, sourceRevision, "remaining-options", "2");
                var row = model.Nodes.Single(node => node.Type == alias);
                Assert.IsNotNull(row.OptionsForm, alias);
                row.OptionsForm.Set(key, value);
                if (alias == "CaptureSatelliteLayer")
                    model.Nodes.Single(node => node.Type == "CaptureSatelliteTracks").OptionsForm!.Set("outputVariant", value);
                Assert.IsTrue(model.TryBuild(out var edited, out var errors), string.Join(' ', errors));
                var draft = await operations.CreateRevisionAsync("remaining-options", "2", edited, "create", "test", null, CancellationToken.None).ConfigureAwait(false);
                editedRevision = draft.RevisionId;
                Assert.AreEqual(ProcessingGraphRevisionLifecycle.Draft, draft.Lifecycle);
                await Assert.ThrowsExactlyAsync<ProcessingGraphStoreConflictException>(async () =>
                    await operations.ActivateRevisionAsync(editedRevision, initial.StateVersion, "early", "test", null, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                await operations.ValidateRevisionAsync(editedRevision, "validate", "test", null, CancellationToken.None).ConfigureAwait(false);
                var activated = await operations.ActivateRevisionAsync(editedRevision, initial.StateVersion, "activate", "test", null, CancellationToken.None).ConfigureAwait(false);
                var rolledBack = await operations.RollbackRevisionAsync(sourceRevision, activated.StateVersion, "rollback", "test", null, CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(sourceRevision, rolledBack.ActiveRevisionId);
            }
            using var restarted = CreateRemainingOptionsProvider(root);
            await restarted.GetRequiredService<IRawCaptureIngress>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var reopened = restarted.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            Assert.AreEqual(sourceRevision, (await reopened.GetRegistryAsync(CancellationToken.None).ConfigureAwait(false)).ActiveRevisionId);
            var retained = await reopened.ReadRevisionPipelineAsync(sourceRevision, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(storedSource, JsonSerializer.Serialize(retained));
            var saved = await reopened.ReadRevisionPipelineAsync(editedRevision, CancellationToken.None).ConfigureAwait(false);
            var restored = ProcessingGraphDraftModel.FromPipeline(saved!, editedRevision, "remaining-options", "3");
            Assert.AreEqual(value, restored.Nodes.Single(node => node.Type == alias).OptionsForm!.Get(key));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    internal static CapturePipelineConfig RemainingOptionsPipeline(string root)
    {
        var durable = new CaptureProcessingPublicationPolicy(CaptureProcessingPersistenceMode.DurableLocal);
        var catalog = new AstrometryCatalogSnapshotV1(new CatalogMetadata("fixture", "1",
            new Uri("https://example.test/catalog"), new string('A', 64), "test", "1"), [],
            new("fixture", "1", "fixture", "unspecified"), true, 7);
        var pipeline = new CapturePipelineConfig([
            new("ProjectedScene", "scene", DependsOn: ["$raw"], Publication: durable),
        new("MeasuredStellarAssociations", "measured", DependsOn: ["scene"], Publication: durable),
        new("MeasuredAstrometry", "astrometry", DependsOn: ["scene", "measured"], Required: false,
            Options: JsonSerializer.SerializeToElement(new MeasuredAstrometryCaptureOptions { Catalog = catalog }), Publication: durable),
        new("CaptureSatelliteTracks", "satellites", DependsOn: ["$raw"], Required: false,
            Options: JsonSerializer.SerializeToElement(new CaptureSatelliteTracksOptions { CatalogNumbers = ["25544"] }), Publication: durable),
        new("CaptureSatelliteLayer", "satellite-layer", DependsOn: ["satellites"], Required: false, Publication: durable),
        new("Storage", "storage", DependsOn: ["$raw"],
            Options: JsonSerializer.SerializeToElement(new SiloCaptureProcessingStepOptions {  }))
        ]);
        return pipeline;
    }

    internal static ServiceProvider CreateRemainingOptionsProvider(string root, SiloInstalledStorage? sharedStorage = null) => CreateProvider(root,
        configureServices: services =>
        {
            services.AddSingleton(Moq.Mock.Of<ICameraAgentOrbitalTimeSource>());
            services.AddSingleton(Moq.Mock.Of<IDeploymentLocationStore>());
            if (sharedStorage is not null) services.AddSingleton(sharedStorage);
        });
}
