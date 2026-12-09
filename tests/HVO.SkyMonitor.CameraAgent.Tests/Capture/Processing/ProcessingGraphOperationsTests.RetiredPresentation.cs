using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.Modules;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.TestSupport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    private static readonly string[] RetiredGraphSurvivors = ["preview", "telemetry"];
    private static readonly string[] SurvivingTelemetryInputs = ["preview"];
    private static readonly string[] InstallerStorageInputs = ["$raw", "ProjectedScene", "Calibration", "RollingCombination", "CombinedPreview"];
    private static readonly string[] InstallerTelemetryInputs = ["ProjectedScene", "Calibration", "RollingCombination", "CombinedPreview", "LocalStorage", "ArchiveStorage"];
    private static readonly JsonSerializerOptions InstallerPipelineJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [TestMethod]
    [DataRow("ScenePresentationLayer")]
    [DataRow("EnvironmentPresentationLayer")]
    [DataRow("Annotation")]
    [DataRow("projected-annotation-v5")]
    public void CreateGraphRejectsRetiredPresentationInNewProposals(string kind)
    {
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-proposal");
        try
        {
            using var provider = CreateProvider(root);
            var config = CreateConfiguration() with
            {
                Pipeline = new([new("Preview", "preview", DependsOn: ["$raw"]), new(kind, "retired", DependsOn: ["$raw"], Enabled: false)])
            };
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateGraph(config));
            StringAssert.Contains(error.Message, $"'{kind}' is retired", StringComparison.Ordinal);
            error = Assert.ThrowsExactly<InvalidOperationException>(() => factory.PreviewPlan(config));
            StringAssert.Contains(error.Message, $"'{kind}' is retired", StringComparison.Ordinal);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Beta1InstallerSchedulePipelineStatePreviewAndToggleOmitRetiredNodes(int generation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-schedule-operator");
        try
        {
            var current = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(generation, current, token).ConfigureAwait(false);
            Assert.AreEqual(CapturePipelineDependencyPolicy.Beta1RejectEnabledDependent, historical.Pipeline.DependencyPolicy);
            var logger = new RetiredGraphLogger();
            CaptureScheduleRevisionSnapshot[] beta1Revisions;
            using (var installed = CreateBeta1InstallerProvider(root, logger))
            {
                var installedStore = installed.GetRequiredService<SqliteCaptureScheduleStore>();
                var initial = await installedStore.InitializeAsync(historical, token).ConfigureAwait(false);
                var original = initial.ActiveRevision.Profile;
                var draft = original with
                {
                    Rig = original.Rig with { Optics = original.Rig.Optics with { CalibrationVersion = "updated-optics" } }
                };
                var staged = await installedStore.StageWithCurrentFromBasisAsync(draft, initial.ActiveRevision.RevisionId,
                    "saved-beta1-draft", initial.Version, "owner", null, token).ConfigureAwait(false);
                Assert.IsNotNull(staged.Current.PendingRevision);
                beta1Revisions = [initial.ActiveRevision, staged.Current.PendingRevision];
            }
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False"))
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                foreach (var revision in beta1Revisions)
                {
                    var persisted = revision.Profile with { DependencyPolicy = historical.Pipeline.DependencyPolicy };
                    using var update = connection.CreateCommand();
                    update.CommandText = """
                        UPDATE capture_schedule_revisions SET profile_json = $json, profile_sha256 = $sha
                        WHERE revision_id = $id;
                        """;
                    update.Parameters.AddWithValue("$json", Encoding.UTF8.GetBytes(CaptureContractJson.SerializeToElement(persisted).GetRawText()));
                    update.Parameters.AddWithValue("$sha", LocalCaptureProfileContract.ComputePersistedRevisionSha256(persisted));
                    update.Parameters.AddWithValue("$id", revision.RevisionId);
                    Assert.AreEqual(1, await update.ExecuteNonQueryAsync(token).ConfigureAwait(false));
                }
            }

            using var provider = CreateBeta1InstallerProvider(root, logger);
            var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();
            var configuration = (await runtime.InitializeAsync(historical, token).ConfigureAwait(false)).Configuration;
            var state = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(state.PendingRevision);
            var factory = provider.GetRequiredService<ICaptureProcessingPipelineFactory>();
            var graphs = provider.GetRequiredService<IProcessingGraphOperations>();

            logger.Notices.Clear();
            var projection = CameraAgentPipelineOperatorProjection.CreateState(state, configuration, factory, graphs);
            Assert.AreEqual(state.ActiveRevision.RevisionId, projection.Active.RevisionId);
            Assert.AreEqual(state.PendingRevision.RevisionId, projection.Pending?.RevisionId);
            AssertInstallerPlanProjection(projection.Active.Plan, generation);
            AssertInstallerPlanProjection(projection.Pending!.Plan, generation);
            Assert.AreEqual(4, logger.Notices.Count(entry => entry.Id == 2015));

            using var telemetry = new CameraAgentOperatorTelemetry();
            var ui = CreateScheduleUi(provider, telemetry);
            logger.Notices.Clear();
            var loaded = await ui.GetPipelineAsync(token).ConfigureAwait(false);
            Assert.IsTrue(loaded.IsSuccess, loaded.Message);
            Assert.AreEqual(projection.Active.Plan.EffectiveSha256, loaded.Value!.Active.Plan.EffectiveSha256);
            Assert.AreEqual(projection.Pending.Plan.EffectiveSha256, loaded.Value.Pending?.Plan.EffectiveSha256);
            AssertInstallerGraphNotices(logger);

            foreach (var revision in new[] { state.ActiveRevision, state.PendingRevision })
            {
                var previousProfile = revision.Profile with { DependencyPolicy = historical.Pipeline.DependencyPolicy };
                var previousSha = LocalCaptureProfileContract.ComputePersistedRevisionSha256(previousProfile);
                Assert.AreEqual(previousSha, revision.PersistedProfileSha256);
                Assert.AreNotEqual(previousSha, revision.ProfileSha256);
                Assert.IsTrue(revision.MatchesProfileSha256(previousSha));
                Assert.IsTrue(revision.MatchesProfileSha256(LocalCaptureProfileContract.ComputeEffectiveSha256(revision.Profile)));
                Assert.IsFalse(revision.MatchesProfileSha256(new string('0', 64)));
                Assert.IsTrue(CaptureProcessingPipelineFactory.HasRetiredPresentationKinds(revision.Profile.ApplyTo(configuration).Pipeline));

                var json = CameraAgentScheduleUiService.SerializeProfile(revision.Profile);
                var schedule = await ui.PreviewAsync(json, revision.RevisionId, 1, token).ConfigureAwait(false);
                Assert.IsTrue(schedule.IsSuccess, schedule.Message);
                logger.Notices.Clear();
                var preview = await ui.PreviewPipelineAsync(json, revision.RevisionId, token).ConfigureAwait(false);
                Assert.IsTrue(preview.IsSuccess, preview.Message);
                AssertInstallerPlanProjection(preview.Value!.Plan, generation);
                AssertInstallerGraphNotices(logger);
            }

            var basis = state.PendingRevision;
            logger.Notices.Clear();
            var toggle = await ui.TogglePipelineAsync(CameraAgentScheduleUiService.SerializeProfile(basis.Profile),
                basis.RevisionId, "Telemetry", enabled: false, token).ConfigureAwait(false);
            Assert.IsTrue(toggle.IsSuccess, toggle.Message);
            Assert.IsFalse(toggle.Value!.Plan.DesiredNodes.Single(node => node.Id == "Telemetry").Enabled);
            Assert.IsFalse(toggle.Value.Plan.EffectiveNodes.Any(node => node.Id == "Telemetry"));
            AssertInstallerGraphNotices(logger);

            var blocked = await ui.TogglePipelineAsync(CameraAgentScheduleUiService.SerializeProfile(basis.Profile),
                basis.RevisionId, "RollingCombination", enabled: false, token).ConfigureAwait(false);
            Assert.IsFalse(blocked.IsSuccess);
            StringAssert.Contains(blocked.Message, "Disabled node 'RollingCombination' is required by:", StringComparison.Ordinal);
            StringAssert.Contains(blocked.Message, "CombinedPreview", StringComparison.Ordinal);

            if (generation == 2)
            {
                // Re-enable the cloud producer in a draft that would otherwise strand its enabled layer.
                const string nodeId = "CloudAssessment";
                var draft = CameraAgentPipelineOperatorProjection.Toggle(basis.Profile, nodeId, enabled: false);
                var toggleCloud = await ui.TogglePipelineAsync(CameraAgentScheduleUiService.SerializeProfile(draft),
                    basis.RevisionId, nodeId, enabled: true, token).ConfigureAwait(false);
                Assert.IsTrue(toggleCloud.IsSuccess, toggleCloud.Message);
                AssertInstallerPlanProjection(toggleCloud.Value!.Plan, generation);
            }

            var unchanged = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
            Assert.AreEqual(state.StateVersion, unchanged.StateVersion);
            Assert.AreEqual(basis.ProfileSha256, unchanged.PendingRevision?.ProfileSha256);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    public async Task ScheduleDraftsAndNewGraphRevisionsRejectAddedRetiredNodes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-schedule-edits");
        try
        {
            var current = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(2, current, token).ConfigureAwait(false);
            var logger = new RetiredGraphLogger();
            using var provider = CreateBeta1InstallerProvider(root, logger);
            var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();
            var original = (await runtime.InitializeAsync(historical, token).ConfigureAwait(false)).Revision;
            var state = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
            var retired = original.Profile.ProcessingSteps.Single(step => step.Type == "ScenePresentationLayer");
            using var telemetry = new CameraAgentOperatorTelemetry();
            var ui = CreateScheduleUi(provider, telemetry);

            foreach (var added in new[] { retired, retired with { Id = "new-retired-id", Enabled = false } })
            {
                var draft = original.Profile with { ProcessingSteps = [.. original.Profile.ProcessingSteps, added] };
                var json = CameraAgentScheduleUiService.SerializeProfile(draft);
                var pipeline = await ui.PreviewPipelineAsync(json, original.RevisionId, token).ConfigureAwait(false);
                Assert.AreEqual(OperatorUiResultKind.Invalid, pipeline.Kind);
                var toggle = await ui.TogglePipelineAsync(json, original.RevisionId, "Telemetry", enabled: false, token)
                    .ConfigureAwait(false);
                Assert.AreEqual(OperatorUiResultKind.Invalid, toggle.Kind);
                var schedule = await ui.PreviewAsync(json, original.RevisionId, 1, token).ConfigureAwait(false);
                Assert.AreEqual(OperatorUiResultKind.Invalid, schedule.Kind);
                await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime.StageFromBasisAsync(draft,
                    original.RevisionId, "reject-retired-basis", state.StateVersion, "owner", null, token)).ConfigureAwait(false);
                await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime.StageAsync(draft,
                    "reject-retired-edit", state.StateVersion, "owner", null, token)).ConfigureAwait(false);
            }

            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var proposal = historical.Pipeline with
            {
                DependencyPolicy = CapturePipelineDependencyPolicy.RejectEnabledHardDependent
            };
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
                await operations.CreateRevisionAsync(historical, "new-retired-graph", "1", proposal,
                    "reject-retired-proposal", "owner", null, token).ConfigureAwait(false)).ConfigureAwait(false);
            StringAssert.Contains(error.Message, "is retired and cannot be used in a new graph", StringComparison.Ordinal);

            var unchanged = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
            Assert.AreEqual(state.StateVersion, unchanged.StateVersion);
            Assert.IsNull(unchanged.PendingRevision);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Beta1InstallerGraphsPruneConsumersThatStillHaveInputs(int generation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-installer-graph");
        try
        {
            var config = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(generation, config, token).ConfigureAwait(false);
            var logger = new RetiredGraphLogger();
            using var provider = CreateBeta1InstallerProvider(root, logger);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var runtime = await provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>()
                .InitializeAsync(historical, token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var configured = await operations.EnsureConfiguredBasicAsync(runtime.Configuration, token).ConfigureAwait(false);
            var basic = await operations.ReadRevisionSnapshotAsync(configured.ConfiguredBasicRevisionId, token).ConfigureAwait(false);
            AssertInstallerGraphProjection(basic.Pipeline);
            AssertInstallerGraphNotices(logger);

            var (revisionId, pipelineJson, definitionJson) = await StoreBeta1RevisionAsync(
                root, operations, configured, config, historical.Pipeline, active: false, token).ConfigureAwait(false);
            logger.Notices.Clear();
            var source = await operations.ReadRevisionSourceAsync(revisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(source);
            AssertInstallerGraphProjection(source.Pipeline);
            AssertInstallerGraphNotices(logger);

            var stored = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(pipelineJson, stored.PipelineJson);
            CollectionAssert.AreEqual(definitionJson, stored.DefinitionJson);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Beta1InstallerScheduleCanBePreviewedStagedActivatedAndRolledBack(int generation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-installer-schedule");
        try
        {
            var current = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(generation, current, token).ConfigureAwait(false);
            var logger = new RetiredGraphLogger();
            using var provider = CreateBeta1InstallerProvider(root, logger);
            var store = provider.GetRequiredService<SqliteCaptureScheduleStore>();
            var initial = await store.InitializeAsync(historical, token).ConfigureAwait(false);
            var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();
            await runtime.InitializeAsync(historical, token).ConfigureAwait(false);
            var original = initial.ActiveRevision;
            var schedule = original.Profile.Schedule;
            var edited = original.Profile with
            {
                Schedule = schedule with
                {
                    SetpointProfiles = schedule.SetpointProfiles.Select(setpoint => setpoint with
                    {
                        CaptureInterval = setpoint.CaptureInterval + TimeSpan.FromSeconds(1)
                    }).ToArray()
                }
            };

            logger.Notices.Clear();
            var preview = runtime.Preview(edited, 1);
            Assert.AreEqual(CaptureScheduleContract.ComputeSha256(edited.Schedule), preview.ScheduleRevisionSha256);
            AssertInstallerGraphNotices(logger);
            var staged = await runtime.StageAsync(edited, "stage-beta1-schedule", initial.Version, "owner", null, token)
                .ConfigureAwait(false);
            Assert.IsNotNull(staged.PendingRevision);
            Assert.AreEqual(LocalCaptureProfileContract.ComputeSha256(edited), staged.PendingRevision.ProfileSha256);
            var activated = await runtime.ActivateAsync(staged.PendingRevision.RevisionId, "apply-beta1-schedule",
                staged.Version, "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(staged.PendingRevision.RevisionId, activated.ActiveRevision.RevisionId);
            Assert.AreEqual(activated.ActiveRevision.RevisionId, runtime.Snapshot!.Revision.RevisionId);

            var latest = await runtime.StageAsync(LocalCaptureProfileDefinition.CreateEffectiveForConfiguration(current),
                "stage-beta2-schedule", activated.Version, "owner", null, token).ConfigureAwait(false);
            Assert.IsNotNull(latest.PendingRevision);
            Assert.ThrowsExactly<ArgumentException>(() => runtime.Preview(edited, 1, latest.PendingRevision.Profile));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime.StageFromBasisAsync(edited,
                latest.PendingRevision.RevisionId, "reject-old-steps-on-new-basis", latest.Version, "owner", null, token))
                .ConfigureAwait(false);
            var upgraded = await runtime.ActivateAsync(latest.PendingRevision.RevisionId, "apply-beta2-schedule",
                latest.Version, "owner", null, token).ConfigureAwait(false);
            logger.Notices.Clear();
            var rolledBack = await runtime.RollbackAsync(original.RevisionId, "rollback-to-beta1-schedule",
                upgraded.Version, "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(original.RevisionId, rolledBack.ActiveRevision.RevisionId);
            Assert.AreEqual(original.ProfileSha256,
                LocalCaptureProfileContract.ComputeEffectiveSha256(runtime.Snapshot!.Configuration));
            AssertInstallerGraphNotices(logger);

            var reloaded = await store.GetRevisionAsync(original.RevisionId, token).ConfigureAwait(false);
            Assert.AreEqual(original.ProfileSha256, reloaded.ProfileSha256);
            CollectionAssert.AreEqual(historical.Pipeline.Steps.Select(step => step.Type).ToArray(),
                reloaded.Profile.ProcessingSteps.Select(step => step.Type).ToArray());
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Beta1InstallerScheduleAllowsNamedRigStagingAndStartupPreparation(int generation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-installer-named-rig");
        try
        {
            var current = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(generation, current, token).ConfigureAwait(false);
            var logger = new RetiredGraphLogger();
            using var provider = CreateBeta1InstallerProvider(root, logger);
            var store = provider.GetRequiredService<SqliteCaptureScheduleStore>();
            var initial = await store.InitializeAsync(historical, token).ConfigureAwait(false);
            var runtime = provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>();
            await runtime.InitializeAsync(historical, token).ConfigureAwait(false);
            var rigs = provider.GetRequiredService<SqliteNamedRigProfileStore>();
            var catalog = await rigs.ImportActiveAsync(initial.ActiveRevision, token).ConfigureAwait(false);
            var installed = catalog.Revisions.Single();
            var replacement = await rigs.RetainCalibratedOpticsAsync(installed.RevisionId, catalog.Selection.Version,
                "Replacement optics", installed.Rig.Optics with { CalibrationVersion = "replacement-v2" }, token)
                .ConfigureAwait(false);

            logger.Notices.Clear();
            var preview = await rigs.PreviewAsync(replacement.RevisionId, token).ConfigureAwait(false);
            Assert.IsTrue(preview.Valid, preview.Failure);
            AssertInstallerGraphNotices(logger);
            logger.Notices.Clear();
            var staged = await rigs.StageAsync(replacement.RevisionId, catalog.Selection.Version, "stage-named-rig",
                "owner", true, preview.ScheduleRevisionId, preview.ScheduleProfileSha256, token).ConfigureAwait(false);
            Assert.AreEqual("restart_required", staged.Disposition);
            AssertInstallerGraphNotices(logger);

            var snapshot = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(snapshot.PendingRevision);
            Assert.AreEqual(staged.ScheduleRevisionId, snapshot.PendingRevision.RevisionId);
            logger.Notices.Clear();
            var prepared = await runtime.PrepareStartupAsync(snapshot.PendingRevision,
                snapshot.PendingRevision.Profile.ApplyTo(historical), token).ConfigureAwait(false);
            Assert.AreEqual(snapshot.PendingRevision.ProfileSha256,
                LocalCaptureProfileContract.ComputeEffectiveSha256(prepared.Configuration));
            Assert.AreEqual(replacement.Rig.Optics, prepared.Configuration.Rig.Optics);
            Assert.AreEqual(snapshot.Version, prepared.PreparedStateVersion);
            Assert.AreEqual(initial.ActiveRevision.RevisionId, runtime.Snapshot!.Revision.RevisionId);
            AssertInstallerGraphNotices(logger);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    public async Task ValidatedBeta1InstallerRevisionCanBeActivated()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-activation");
        try
        {
            using var provider = CreateProvider(root);
            await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var config = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(2, config, token).ConfigureAwait(false);
            var configured = await operations.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
            var (revisionId, pipelineJson, definitionJson) = await StoreBeta1RevisionAsync(
                root, operations, configured, config, historical.Pipeline, active: false, token).ConfigureAwait(false);

            var active = await operations.ActivateRevisionAsync(
                revisionId, configured.StateVersion, "activate-beta1", "owner-test", null, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphRegistryMode.Named, active.Mode);
            Assert.AreEqual(revisionId, active.ActiveRevisionId);
            var stored = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(pipelineJson, stored.PipelineJson);
            CollectionAssert.AreEqual(definitionJson, stored.DefinitionJson);
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    [TestMethod]
    public async Task ActiveBeta1InstallerRevisionDoesNotReportSupersessionAfterRestart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-supersession");
        try
        {
            var config = await ReadInstallerGraphAsync(3, token).ConfigureAwait(false);
            var historical = await ReadBeta1SiloGraphAsync(2, config, token).ConfigureAwait(false);
            string revisionId;
            using (var provider = CreateProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
                var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var configured = await operations.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
                (revisionId, _, _) = await StoreBeta1RevisionAsync(
                    root, operations, configured, config, historical.Pipeline, active: true, token).ConfigureAwait(false);
            }

            using var restarted = CreateProvider(root);
            await restarted.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
            var current = restarted.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            var registry = await current.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphRegistryMode.Named, registry.Mode);
            Assert.AreEqual(revisionId, registry.ActiveRevisionId);
            Assert.IsNull(await current.FindSupersededActiveRevisionAsync(token).ConfigureAwait(false));
        }
        finally
        {
            DeletePhysicalQueryRoot(root);
        }
    }

    // Exercise a restart with a stored active graph. Keep a consumer with a surviving
    // input, and drop both a retired node and a consumer that relied on it entirely.
    [TestMethod]
    [DataRow("ScenePresentationLayer")]
    [DataRow("EnvironmentPresentationLayer")]
    [DataRow("Annotation")]
    [DataRow("projected-annotation-v5")]
    public async Task StoredRetiredPresentationIsLoggedAndRemainingGraphRunsAfterRestart(string retiredKind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("hvo-retired-presentation");
        try
        {
            var preview = new CaptureProcessingStepConfig("Preview", "preview", DependsOn: ["$raw"]);
            var config = CreateConfiguration() with { Pipeline = new([preview]) };
            string revisionId;
            byte[] frozenPipeline;
            using (var provider = CreateProvider(root))
            {
                await provider.GetRequiredService<IRawCaptureIngress>().InitializeAsync(token).ConfigureAwait(false);
                var operations = provider.GetRequiredService<ProcessingGraphOperationsCoordinator>();
                var registry = await operations.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);
                var historical = new CapturePipelineConfig(
                [
                    preview,
                    preview with { Id = "retired", Options = JsonSerializer.SerializeToElement(new { outputVariant = "old-preview" }) },
                    new("JpegEncoding", "dependent", DependsOn: ["retired"],
                        Options: JsonSerializer.SerializeToElement(new { sourceRole = "Preview" })),
                    new("Telemetry", "telemetry", DependsOn: ["preview", "retired", "dependent"])
                ]);
                var revision = await operations.CreateRevisionAsync("historical", "1", historical, "create", "owner-test", null, token)
                    .ConfigureAwait(false);
                await operations.ValidateRevisionAsync(revision.RevisionId, "validate", "owner-test", null, token).ConfigureAwait(false);
                await operations.ActivateRevisionAsync(revision.RevisionId, registry.StateVersion, "activate", "owner-test", null, token)
                    .ConfigureAwait(false);
                revisionId = revision.RevisionId;
                var snapshot = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);

                // Model the retired registration as it was spelled on disk.
                var pipeline = JsonNode.Parse(snapshot.PipelineJson)!;
                pipeline["steps"]!.AsArray().Single(node => node!["id"]!.GetValue<string>() == "retired")!["type"] = retiredKind;
                var definition = JsonNode.Parse(snapshot.DefinitionJson)!;
                definition["nodes"]!.AsArray().Single(node => node!["id"]!.GetValue<string>() == "retired")!["stepAlias"] = retiredKind;
                frozenPipeline = JsonSerializer.SerializeToUtf8Bytes(pipeline);
                await WriteHistoricalGraphAsync(root, revisionId, frozenPipeline,
                    JsonSerializer.SerializeToUtf8Bytes(definition), token).ConfigureAwait(false);
            }

            var logger = new RetiredGraphLogger();
            using var restarted = CreateProvider(root,
                configureServices: services => services.AddSingleton<ILogger<CaptureProcessingPipelineFactory>>(logger));
            var ingress = restarted.GetRequiredService<IRawCaptureIngress>();
            await ingress.InitializeAsync(token).ConfigureAwait(false);
            var current = restarted.GetRequiredService<ProcessingGraphOperationsCoordinator>();
            await current.EnsureConfiguredBasicAsync(config, token).ConfigureAwait(false);

            var source = await current.ReadRevisionSourceAsync(revisionId, token).ConfigureAwait(false);
            Assert.IsNotNull(source);
            CollectionAssert.AreEqual(RetiredGraphSurvivors, source.Pipeline.Steps.Select(step => step.Id).ToArray());
            CollectionAssert.AreEqual(SurvivingTelemetryInputs, source.Pipeline.Steps.Single(step => step.Id == "telemetry").DependsOn!.ToArray());
            Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2015 &&
                entry.Message.Contains("retired", StringComparison.Ordinal) && entry.Message.Contains(retiredKind, StringComparison.Ordinal)));
            Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2017 && entry.Message.Contains("dependent", StringComparison.Ordinal)));

            var receipt = await ingress.AcceptAsync(config, CreateSubmission(), token).ConfigureAwait(false);
            Assert.IsNotNull(receipt);
            await CompleteLiveAsync(restarted, config).ConfigureAwait(false);
            var executionId = await current.ReadLiveExecutionIdAsync(receipt.Manifest.Descriptor.Capture.CaptureId, token).ConfigureAwait(false);
            Assert.IsNotNull(executionId);
            var execution = await current.ReadExecutionDetailAsync(executionId.Value, token).ConfigureAwait(false);
            Assert.IsNotNull(execution);
            CollectionAssert.AreEquivalent(RetiredGraphSurvivors, execution.Nodes.Select(node => node.NodeId).ToArray());
            Assert.IsTrue(execution.Nodes.All(node => node.Status == nameof(DurableProcessingNodeStatus.Completed)));
            Assert.ContainsSingle(execution.Nodes.Single(node => node.NodeId == "preview").Outputs);
            var original = await current.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(frozenPipeline, original.PipelineJson);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Task<CameraModuleConfig> ReadInstallerGraphAsync(int generation, CancellationToken token)
        => new FileCameraAgentConfigurationLoader(
            Options.Create(new CameraAgentHostOptions
            {
                ConfigFilePath = InstallerCameraModuleFixture.GetPath(generation),
                Observatory = new ObservatoryLocation(0, 0, 0, "UTC")
            }), NullLogger<FileCameraAgentConfigurationLoader>.Instance).LoadAsync(token);

    private static ServiceProvider CreateBeta1InstallerProvider(string root, RetiredGraphLogger logger, bool bindAtAcquisition = false)
        => CreateProvider(root, configureServices: services =>
        {
            services.AddSingleton<ILogger<CaptureProcessingPipelineFactory>>(logger);
            services.AddSingleton<ICelestialCatalog>(new QueryFixtureCatalog());
            services.AddCameraModule<VirtualSkyCameraModule>("VirtualSky");
            if (bindAtAcquisition)
                services.AddSingleton<IVirtualSkyGraphSelection>(provider => new VirtualSkyGraphSelectionProvider(
                    provider.GetRequiredService<ProcessingGraphOperationsCoordinator>(), enabled: true));
        });

    private static CameraAgentScheduleUiService CreateScheduleUi(IServiceProvider provider, CameraAgentOperatorTelemetry telemetry)
    {
        var authentication = new Mock<AuthenticationStateProvider>();
        authentication.Setup(service => service.GetAuthenticationStateAsync()).ReturnsAsync(
            new AuthenticationState(new System.Security.Claims.ClaimsPrincipal()));
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(service => service.AuthorizeAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>(),
            It.IsAny<object?>(), It.IsAny<string>())).ReturnsAsync(AuthorizationResult.Success());
        return new CameraAgentScheduleUiService(authentication.Object, authorization.Object,
            provider.GetRequiredService<CaptureScheduleRuntimeCoordinator>(),
            provider.GetRequiredService<SqliteCaptureScheduleStore>(), new CameraAgentConfigurationAccessor(),
            provider.GetRequiredService<ICaptureProcessingPipelineFactory>(), telemetry, TimeProvider.System,
            NullLogger<CameraAgentScheduleUiService>.Instance, provider.GetRequiredService<IProcessingGraphOperations>());
    }

    private static async Task<CameraModuleConfig> ReadBeta1SiloGraphAsync(int generation, CameraModuleConfig current, CancellationToken token)
    {
        // The frozen beta.1 fixtures record filesystem options. Silo installs used the same edges and current storage options.
        using var fixture = JsonDocument.Parse(await File.ReadAllBytesAsync(InstallerCameraModuleFixture.GetPath(generation), token).ConfigureAwait(false));
        var pipeline = fixture.RootElement.GetProperty("pipeline").Deserialize<CapturePipelineConfig>(InstallerPipelineJson)!;
        var storage = current.Pipeline.Steps.Where(step => step.Type == "Storage").ToDictionary(step => step.Id!);
        return current with
        {
            Pipeline = pipeline with
            {
                Steps = pipeline.Steps.Select(step => storage.TryGetValue(step.Id!, out var matching)
                    ? step with { Options = matching.Options } : step).ToArray()
            }
        };
    }

    private static async Task<(string RevisionId, byte[] PipelineJson, byte[] DefinitionJson)> StoreBeta1RevisionAsync(
        string root, ProcessingGraphOperationsCoordinator operations, ProcessingGraphRegistryState registry,
        CameraModuleConfig current, CapturePipelineConfig historical, bool active, CancellationToken token)
    {
        var historicalSteps = historical.Steps.ToDictionary(step => step.Id!);
        var shape = current.Pipeline with
        {
            Steps = current.Pipeline.Steps.Where(step => historicalSteps.ContainsKey(step.Id!))
                .Select(step => step with { DependsOn = historicalSteps[step.Id!].DependsOn }).ToArray()
        };
        var revision = await operations.CreateRevisionAsync("beta1", "1", shape, "create-beta1", "owner-test", null, token).ConfigureAwait(false);
        var revisionId = revision.RevisionId;
        await operations.ValidateRevisionAsync(revisionId, "validate-beta1", "owner-test", null, token).ConfigureAwait(false);
        if (active)
            await operations.ActivateRevisionAsync(revisionId, registry.StateVersion, "activate-beta1", "owner-test", null, token).ConfigureAwait(false);

        // Seed a pre-upgrade row through the real registry, then restore the historical pipeline and aliases.
        // The stored plans still describe the original dependency set, including the presentation inputs.
        var snapshot = await operations.ReadRevisionSnapshotAsync(revisionId, token).ConfigureAwait(false);
        var definition = JsonNode.Parse(snapshot.DefinitionJson)!;
        foreach (var node in definition["nodes"]!.AsArray())
            node!["stepAlias"] = historicalSteps[node["id"]!.GetValue<string>()].Type;
        var pipelineJson = JsonSerializer.SerializeToUtf8Bytes(CaptureContractJson.SerializeToElement(historical));
        var definitionJson = JsonSerializer.SerializeToUtf8Bytes(definition);
        await WriteHistoricalGraphAsync(root, revisionId, pipelineJson, definitionJson, token).ConfigureAwait(false);
        return (revisionId, pipelineJson, definitionJson);
    }

    private static async Task WriteHistoricalGraphAsync(
        string root, string revisionId, byte[] pipelineJson, byte[] definitionJson, CancellationToken token)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE processing_graph_revisions SET pipeline_json = $pipeline, definition_json = $definition
            WHERE revision_id = $id;
            """;
        command.Parameters.AddWithValue("$pipeline", pipelineJson);
        command.Parameters.AddWithValue("$definition", definitionJson);
        command.Parameters.AddWithValue("$id", revisionId);
        Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token).ConfigureAwait(false));
    }

    private static void AssertInstallerGraphProjection(CapturePipelineConfig pipeline)
    {
        foreach (var id in new[] { "ScenePresentation", "EnvironmentPresentation", "OverlayManifest", "PresentationMaterializer" })
            Assert.IsFalse(pipeline.Steps.Any(step => step.Id == id), id);
        CollectionAssert.AreEqual(InstallerStorageInputs,
            pipeline.Steps.Single(step => step.Id == "LocalStorage").DependsOn!.ToArray());
        CollectionAssert.AreEqual(InstallerTelemetryInputs,
            pipeline.Steps.Single(step => step.Id == "Telemetry").DependsOn!.ToArray());
    }

    private static void AssertInstallerPlanProjection(CaptureProcessingPlanPreview plan, int generation)
    {
        Assert.AreEqual(CapturePipelineDependencyPolicy.RejectEnabledHardDependent, plan.DependencyPolicy);
        foreach (var id in new[] { "ScenePresentation", "EnvironmentPresentation", "OverlayManifest", "PresentationMaterializer" })
        {
            Assert.IsFalse(plan.DesiredNodes.Any(node => node.Id == id), id);
            Assert.IsFalse(plan.EffectiveNodes.Any(node => node.Id == id), id);
            Assert.IsFalse(plan.NodeCatalog.Any(node => node.Id == id), id);
        }
        Assert.IsTrue(plan.NodeCatalog.Single(node => node.Id == "CombinedPreview").Dependencies
            .Single(dependency => dependency.ProducerId == "RollingCombination").Required);
        CollectionAssert.AreEqual(InstallerStorageInputs,
            plan.EffectiveNodes.Single(node => node.Id == "LocalStorage").Dependencies!.ToArray());
        CollectionAssert.AreEqual(InstallerTelemetryInputs,
            plan.EffectiveNodes.Single(node => node.Id == "Telemetry").Dependencies!.ToArray());
        Assert.AreEqual(generation == 2, plan.EffectiveNodes.Any(node => node.Id == "CloudAssessment"));
    }

    private static void AssertInstallerGraphNotices(RetiredGraphLogger logger)
    {
        Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2015 && entry.Message.Contains("ScenePresentationLayer", StringComparison.Ordinal)));
        Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2015 && entry.Message.Contains("EnvironmentPresentationLayer", StringComparison.Ordinal)));
        foreach (var consumer in new[] { "OverlayManifest", "PresentationMaterializer" })
            Assert.IsTrue(logger.Notices.Any(entry => entry.Id == 2017 && entry.Message.Contains(consumer, StringComparison.Ordinal)), consumer);
    }

    private sealed class RetiredGraphLogger : ILogger<CaptureProcessingPipelineFactory>
    {
        public List<(int Id, string Message)> Notices { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) Notices.Add((eventId.Id, formatter(state, exception)));
        }
    }
}
