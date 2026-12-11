extern alias InstallerRuntime;

using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using HVO.SkyMonitor.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Installer = InstallerRuntime::HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [SupportedOSPlatform("linux")]
    public async Task Beta1PresentationUpgradeRestoresLiveArtifactsAndClearsDegradedHealth()
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-presentation-upgrade");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        try
        {
            var path = Path.Combine(root, "camera-module.json");
            var historical = Installer.CameraConfiguration.Generate(new Installer.InstallRequest { FriendlyName = "Test camera" },
                Guid.NewGuid(), 2);
            // The in-memory sky fixture has no constellation topology or solar-system ephemeris.
            var fixtureJson = JsonNode.Parse(historical.Json)!;
            var moduleOptions = fixtureJson["module"]!["options"]!;
            var sceneOptions = fixtureJson["pipeline"]!["steps"]!.AsArray()
                .Single(step => step!["id"]!.GetValue<string>() == "ProjectedScene")!["options"]!;
            foreach (var options in new[] { moduleOptions, sceneOptions })
            {
                options["constellationIds"] = new JsonArray();
                options["solarSystemBodies"] = new JsonArray();
            }
            historical = historical with { Json = fixtureJson.ToJsonString() };
            await File.WriteAllTextAsync(path, historical.Json, token).ConfigureAwait(false);
            var logger = new RetiredGraphLogger();

            string originalRevision;
            string? pendingRevision;
            using (var installed = CreateBeta1InstallerProvider(root, logger))
            {
                var (runtime, config) = await StartFromFileAsync(installed, path, token).ConfigureAwait(false);
                var health = await new CaptureProcessingHealthCheck(installed.GetRequiredService<CaptureProcessingState>())
                    .CheckHealthAsync(new HealthCheckContext(), token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Degraded, health.Status);
                Assert.IsNotNull(health.Description);
                string[] omitted = ["ScenePresentation", "EnvironmentPresentation", "OverlayManifest", "PresentationMaterializer"];
                foreach (var node in omitted)
                    StringAssert.Contains(health.Description, node, StringComparison.Ordinal);
                CollectionAssert.AreEquivalent(omitted, ((System.Collections.Immutable.ImmutableArray<string>)health.Data["PresentationOmissions"]).ToArray());
                Assert.AreEqual("retired-presentation-omissions", health.Data["Reason"]);
                StringAssert.Contains(health.Description, "AnnotatedPreview", StringComparison.Ordinal);
                StringAssert.Contains(health.Description, "cameraagent upgrade", StringComparison.Ordinal);
                StringAssert.Contains(health.Description, "camera-module.json", StringComparison.Ordinal);
                AssertInstallerGraphNotices(logger);

                var snapshot = await runtime.InitializeAsync(config, token).ConfigureAwait(false);
                originalRevision = snapshot.Revision.RevisionId;
                var draft = snapshot.Revision.Profile with
                {
                    Rig = snapshot.Revision.Profile.Rig with
                    {
                        Optics = snapshot.Revision.Profile.Rig.Optics with { CalibrationVersion = "pending-optics-edit" }
                    }
                };
                var state = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
                pendingRevision = (await runtime.StageFromBasisAsync(draft, originalRevision, "preserve-draft",
                    state.StateVersion, "owner", null, token).ConfigureAwait(false)).PendingRevision?.RevisionId;
                Assert.IsNotNull(pendingRevision);
            }

            logger.Notices.Clear();
            var migrated = Installer.CameraAgentLifecycleManager.RecognizeMigratedPresentation(historical);
            Assert.AreNotEqual(historical.Sha256, migrated.Sha256);
            await File.WriteAllTextAsync(path, migrated.Json, token).ConfigureAwait(false);
            using var upgraded = CreateBeta1InstallerProvider(root, logger, bindAtAcquisition: true);
            var (upgradedRuntime, active) = await StartFromFileAsync(upgraded, path, token).ConfigureAwait(false);
            var upgradedState = await upgradedRuntime.GetOperatorStateAsync(token).ConfigureAwait(false);
            Assert.AreEqual(originalRevision, upgradedState.ActiveRevision.RevisionId);
            Assert.AreEqual(pendingRevision, upgradedState.PendingRevision?.RevisionId);

            var receipt = await CaptureWithSceneCompatibilityAsync(upgraded, active, DateTimeOffset.UtcNow.AddMinutes(-1))
                .ConfigureAwait(false);
            var operations = upgraded.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var captureId = receipt.Manifest.Descriptor.Capture.CaptureId;
            var executionId = await operations.ReadLiveExecutionIdAsync(captureId, token).ConfigureAwait(false);
            Assert.IsNotNull(executionId);
            var execution = await operations.ReadExecutionDetailAsync(executionId.Value, token).ConfigureAwait(false);
            Assert.IsNotNull(execution);
            var overlay = execution.Nodes.Single(node => node.NodeId == "OverlayManifest").Outputs
                .Single(output => output.Variant == "overlay-manifest-v1" && output.Published);
            var annotated = execution.Nodes.Single(node => node.NodeId == "PresentationMaterializer").Outputs
                .Single(output => output.Role == FrameArtifactRole.AnnotatedPreview && output.Published);
            foreach (var output in new[] { overlay, annotated })
                Assert.AreEqual(output.PayloadSha256, await ReadArtifactShaAsync(upgraded, output.ArtifactId).ConfigureAwait(false));
            Assert.IsFalse(logger.Notices.Any(entry => entry.Id == 2017));
            var recoveredHealth = await new CaptureProcessingHealthCheck(upgraded.GetRequiredService<CaptureProcessingState>())
                .CheckHealthAsync(new HealthCheckContext(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Healthy, recoveredHealth.Status);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    private static async Task<(CaptureScheduleRuntimeCoordinator Runtime, CameraModuleConfig Config)> StartFromFileAsync(
        ServiceProvider provider, string path, CancellationToken token)
    {
        var loader = new FileCameraAgentConfigurationLoader(Options.Create(new CameraAgentHostOptions
        {
            ConfigFilePath = path,
            Observatory = new ObservatoryLocation(0, 0, 0, "UTC")
        }), NullLogger<FileCameraAgentConfigurationLoader>.Instance);
        var accessor = provider.GetRequiredService<ICameraAgentConfigurationAccessor>();
        var initializer = new CameraAgentConfigurationInitializer(loader, accessor,
            provider.GetRequiredService<ICaptureProcessingPipelineFactory>(),
            NullLogger<CameraAgentConfigurationInitializer>.Instance,
            provider.GetRequiredService<SqliteCaptureScheduleStore>());
        await initializer.StartAsync(token).ConfigureAwait(false);
        var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();
        var active = await accessor.WaitForConfigurationAsync(token).ConfigureAwait(false);
        return (runtime, (await runtime.InitializeAsync(active, token).ConfigureAwait(false)).Configuration);
    }
}
