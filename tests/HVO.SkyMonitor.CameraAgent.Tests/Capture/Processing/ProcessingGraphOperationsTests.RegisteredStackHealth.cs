using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using HVO.SkyMonitor.CameraAgent.Tests.RawIngress;
using HVO.SkyMonitor.Common.Observability;
using HVO.SkyMonitor.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

public sealed partial class ProcessingGraphOperationsTests
{
    [TestMethod]
    public async Task RegisteredStackHealthDoesNotRepairInvalidatedIngressOrWaitForItsLifecycle()
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-health-read-only");
        try
        {
            var replacement = await InitializeCatalogSwitchAsync(root, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var registry = await graphs.GetRegistryAsync(token).ConfigureAwait(false);
            var schedules = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var schedule = await schedules.GetSnapshotAsync(token).ConfigureAwait(false);
            var ingress = restarted.GetRequiredService<RawCaptureIngress>();
            var id = Guid.NewGuid();
            var started = DateTimeOffset.UtcNow;
            var paths = RawIngressFileStore.GetPaths(root, started, id);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.PayloadAbsolutePath)!);
            var partial = Path.ChangeExtension(paths.PayloadAbsolutePath, ".partial.tmp");
            await RawCaptureIngressTests.WriteRawAdmissionIntentAsync(root, id, started).ConfigureAwait(false);
            await File.WriteAllBytesAsync(partial, [1, 2], token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(paths.PayloadAbsolutePath, [3, 4], token).ConfigureAwait(false);
            ingress.InvalidateEvidence();

            var first = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, first.Status);
            Assert.IsTrue(File.Exists(partial), "The health probe deleted staged raw evidence.");

            var lifecycle = RawIngressLifecycleLock.ForRoot(root);
            await lifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var whileHeld = await health.CheckHealthAsync(new(), deadline.Token).ConfigureAwait(false);
                Assert.AreEqual(HealthStatus.Degraded, whileHeld.Status);
                Assert.AreEqual(first.Description, whileHeld.Description);
                using var canceled = new CancellationTokenSource();
                await canceled.CancelAsync().ConfigureAwait(false);
                var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    health.CheckHealthAsync(new(), canceled.Token)).ConfigureAwait(false);
                Assert.AreEqual(canceled.Token, error.CancellationToken);
            }
            finally
            {
                lifecycle.Release();
            }

            Assert.IsTrue(File.Exists(partial));
            Assert.IsTrue(File.Exists(paths.PayloadAbsolutePath));
            using var journal = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Mode=ReadOnly;Pooling=False");
            await journal.OpenAsync(token).ConfigureAwait(false);
            using var command = journal.CreateCommand();
            command.CommandText = """
                SELECT (SELECT COUNT(*) FROM raw_ingress_reconciliation),
                       (SELECT version FROM capture_schedule_state),
                       (SELECT state_version FROM processing_graph_registry_state);
                """;
            using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            Assert.IsTrue(await reader.ReadAsync(token).ConfigureAwait(false));
            Assert.AreEqual(0L, reader.GetInt64(0));
            Assert.AreEqual(schedule.Version, reader.GetInt64(1));
            Assert.AreEqual(registry.StateVersion, reader.GetInt64(2));
            Assert.AreEqual(schedule.ActiveRevision.RevisionId, runtime.Snapshot!.Revision.RevisionId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RegisteredStackCatalogHealthTracksFrozenNamedGraphAfterScheduleActivation(bool compatibleNamedGraph)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-graph-catalog");
        try
        {
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            var initial = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
            var replacement = await BindRegisteredStackAsync(legacy, "replacement", token).ConfigureAwait(false);
            var initialPin = CenteredStackPreset.ReadCatalogPin(initial.Pipeline.Steps);
            string previousGraph;
            if (!compatibleNamedGraph)
            {
                using var original = CreateRegisteredStackHealthProvider(root);
                await original.GetRequiredService<SqliteCaptureScheduleStore>().InitializeAsync(legacy, token).ConfigureAwait(false);
                await ActivateNamedAsync(original.GetRequiredService<ProcessingGraphOperationsCoordinator>(), legacy, legacy.Pipeline, token)
                    .ConfigureAwait(false);
            }

            using (var installed = CreateRegisteredStackHealthProvider(root))
            {
                var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(installed, initial, token).ConfigureAwait(false);
                var profile = runtime.Snapshot!.Configuration;
                var registry = await graphs.GetRegistryAsync(token).ConfigureAwait(false);
                if (compatibleNamedGraph)
                {
                    var expanded = graphs.ExpandConfiguredProfile(profile).Pipeline;
                    var custom = expanded with
                    {
                        Steps = expanded.Steps.Select(step => step.Id == "StackAstrometry"
                            ? step with { Id = "site-plate" } : step).ToArray()
                    };
                    previousGraph = (await ActivateNamedAsync(graphs, profile, custom, token).ConfigureAwait(false)).ActiveRevisionId;
                }
                else
                {
                    var conflict = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
                    Assert.AreEqual(registry.ActiveRevisionId, conflict.Data["IncompatibleGraphRevisionId"]);
                    var recovered = await graphs.RollbackRevisionAsync(registry.ConfiguredBasicRevisionId, registry.StateVersion,
                        "use-configured-a", "owner", null, token).ConfigureAwait(false);
                    Assert.AreEqual(ProcessingGraphRegistryMode.Named, recovered.Mode);
                    previousGraph = recovered.ActiveRevisionId;
                }
                Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
            }

            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (healthAfterSwitch, runtimeAfterSwitch, graphsAfterSwitch) =
                await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var schedule = await restarted.GetRequiredService<SqliteCaptureScheduleStore>().GetSnapshotAsync(token).ConfigureAwait(false);
            var before = await healthAfterSwitch.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, before.Status);
            StringAssert.Contains(before.Description!, "review and apply", StringComparison.Ordinal);
            await runtimeAfterSwitch.ActivateAsync(schedule.PendingRevision!.RevisionId, "apply-b", schedule.Version, "owner", null, token)
                .ConfigureAwait(false);

            var effective = runtimeAfterSwitch.Snapshot!.Configuration;
            var selected = await graphsAfterSwitch.SelectLiveRevisionAsync(effective, false, token).ConfigureAwait(false);
            var solver = selected.Pipeline.Steps.Single(step => step.Type == ExposureAstrometryCaptureProcessingStep.CenteredAlias);
            Assert.AreEqual(previousGraph, selected.State.RevisionId);
            Assert.AreEqual(initialPin, ((ExposureAstrometryCaptureOptions)CaptureProcessingPipelineFactory.CreateOptionsInstance(
                solver.Options, typeof(ExposureAstrometryCaptureOptions))).CatalogSelection);
            var warning = await healthAfterSwitch.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, warning.Status);
            Assert.AreEqual(previousGraph, warning.Data["CatalogGraphRevisionId"]);
            Assert.IsFalse(warning.Data.ContainsKey("CatalogDraftRevisionId"));
            StringAssert.Contains(warning.Description!, "refreshed configured-basic", StringComparison.Ordinal);

            var refreshed = await graphsAfterSwitch.GetRegistryAsync(token).ConfigureAwait(false);
            Assert.AreNotEqual(previousGraph, refreshed.ConfiguredBasicRevisionId);
            await graphsAfterSwitch.RollbackRevisionAsync(refreshed.ConfiguredBasicRevisionId, refreshed.StateVersion,
                "use-configured-b", "owner", null, token).ConfigureAwait(false);
            var final = await graphsAfterSwitch.SelectLiveRevisionAsync(effective, false, token).ConfigureAwait(false);
            Assert.AreEqual(refreshed.ConfiguredBasicRevisionId, final.State.RevisionId);
            Assert.AreEqual(CenteredStackPreset.ReadCatalogPin(replacement.Pipeline.Steps),
                CenteredStackPreset.ReadCatalogPin(final.Pipeline.Steps));
            Assert.AreEqual(HealthStatus.Healthy, (await healthAfterSwitch.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RegisteredStackCatalogHealthGuidesMatchingOperatorDraftOrRevisionHistory(bool saveMatchingDraft)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-schedule-guidance");
        try
        {
            var replacement = await InitializeCatalogSwitchAsync(root, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, _) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var original = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            var draft = original.PendingRevision!;
            var profile = draft.Profile;
            var revised = saveMatchingDraft
                ? profile with
                {
                    Schedule = profile.Schedule with
                    {
                        SetpointProfiles = [profile.Schedule.SetpointProfiles.Single() with { Gain = 141 }]
                    }
                }
                : original.ActiveRevision.Profile;
            var saved = await store.StageAsync(revised, "save-draft", original.Version, "owner", null, token).ConfigureAwait(false);

            var warning = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, warning.Status);
            if (saveMatchingDraft)
            {
                Assert.AreEqual("operator-draft", saved.PendingRevision!.Source);
                StringAssert.Contains(warning.Description!, "review and apply the pending draft", StringComparison.Ordinal);
                Assert.AreEqual(saved.PendingRevision.RevisionId, warning.Data["CatalogDraftRevisionId"]);
            }
            else
            {
                Assert.IsNull(saved.PendingRevision);
                Assert.AreEqual(draft.RevisionId, (await store.GetRevisionAsync(draft.RevisionId, token).ConfigureAwait(false)).RevisionId);
                StringAssert.Contains(warning.Description!, "Revision history, choose Review apply", StringComparison.Ordinal);
            }

            var target = saved.PendingRevision ?? draft;
            await runtime.ActivateAsync(target.RevisionId, "apply-guided", saved.Version, "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RegisteredStackAnonymousHealthResponseHidesPersistenceFailureText(bool missingTable)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-health-endpoint");
        try
        {
            var replacement = await InitializeCatalogSwitchAsync(root, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, _, _) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(health);
            builder.Services.AddSkyMonitorHealthChecks().AddCheck<RegisteredStackHealthCheck>("registered-stack");
            var app = builder.Build();
            await using var appLifetime = app.ConfigureAwait(false);
            app.MapSkyMonitorHealthEndpoints();
            await app.StartAsync(token).ConfigureAwait(false);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            using var before = await client.GetAsync(new Uri("/health", UriKind.Relative), token).ConfigureAwait(false);
            var original = await before.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            StringAssert.Contains(original, "review and apply", StringComparison.Ordinal);

            if (missingTable)
            {
                using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")};Pooling=False");
                await connection.OpenAsync(token).ConfigureAwait(false);
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE processing_graph_registry_state RENAME TO unavailable_registry;";
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else
            {
                var ingress = restarted.GetRequiredService<RawCaptureIngress>();
                ingress.InvalidateEvidence();
                ingress.Dispose();
            }

            using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            var check = json.RootElement.GetProperty("checks").EnumerateArray()
                .Single(entry => entry.GetProperty("name").GetString() == "registered-stack");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
            Assert.AreEqual("Degraded", check.GetProperty("status").GetString());
            Assert.AreEqual(JsonValueKind.Null, check.GetProperty("data").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, check.GetProperty("error").ValueKind);
            var description = check.GetProperty("description").GetString();
            if (missingTable)
                Assert.AreEqual("Registered stack status is unavailable.", description);
            else
                StringAssert.Contains(description!, "review and apply", StringComparison.Ordinal);

            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync().ConfigureAwait(false);
            var service = app.Services.GetRequiredService<HealthCheckService>();
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                service.CheckHealthAsync(canceled.Token)).ConfigureAwait(false);
            Assert.AreEqual(canceled.Token, error.CancellationToken);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<CameraModuleConfig> InitializeCatalogSwitchAsync(string root, CancellationToken token)
    {
        var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
        var initial = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
        var replacement = await BindRegisteredStackAsync(legacy, "replacement", token).ConfigureAwait(false);
        using var original = CreateRegisteredStackHealthProvider(root);
        var (_, _, graphs) = await StartRegisteredStackHealthAsync(original, initial, token).ConfigureAwait(false);
        await graphs.GetRegistryAsync(token).ConfigureAwait(false);
        return replacement;
    }

    private static async Task<ProcessingGraphRegistryState> ActivateNamedAsync(ProcessingGraphOperationsCoordinator graphs,
        CameraModuleConfig profile, CapturePipelineConfig pipeline, CancellationToken token)
    {
        var registry = await graphs.EnsureConfiguredBasicAsync(profile, token).ConfigureAwait(false);
        var custom = await graphs.CreateRevisionAsync("site-custom", "first", pipeline, "create-site-custom",
            "owner", null, token).ConfigureAwait(false);
        await graphs.ValidateRevisionAsync(custom.RevisionId, "validate-site-custom", "owner", null, token).ConfigureAwait(false);
        return await graphs.ActivateRevisionAsync(custom.RevisionId, registry.StateVersion,
            "activate-site-custom", "owner", null, token).ConfigureAwait(false);
    }
}
