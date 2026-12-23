using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using HVO.SkyMonitor.CameraAgent.Services;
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
    [DataRow(" StackAstrometry ")]
    [DataRow("site-plate")]
    public async Task RegisteredStackCatalogHealthFollowsOperatorSolverId(string solverId)
    {
        ArgumentNullException.ThrowIfNull(solverId);
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-operator-solver");
        try
        {
            var replacement = await InitializeCatalogSwitchAsync(root, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var original = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            var draft = original.PendingRevision!;
            var basis = draft.Profile;
            var solver = basis.ProcessingSteps.Single(step => step.Id == "StackAstrometry");
            var installedPin = CenteredStackPreset.ReadCatalogPin(replacement.Pipeline.Steps);
            Assert.IsNotNull(installedPin);
            Assert.AreNotEqual(installedPin, ReadSolverPin(original.ActiveRevision.Profile.ProcessingSteps
                .Single(step => step.Id == "StackAstrometry")));
            Assert.AreEqual(HealthStatus.Degraded, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);

            var json = CameraAgentScheduleUiService.SerializeProfile(basis)
                .Replace("\"StackAstrometry\"", $"\"{solverId}\"", StringComparison.Ordinal);
            var edited = CameraAgentScheduleOperatorProjection.RestoreOpaqueOptions(
                CameraAgentScheduleUiService.ParseProfile(json), basis);
            if (solverId == "site-plate")
            {
                // Preserve the solver's catalog options explicitly when changing its identity.
                edited = edited with
                {
                    ProcessingSteps = edited.ProcessingSteps.Select(step => step.Id == solverId
                        ? step with { Options = solver.Options } : step).ToArray()
                };
            }
            Assert.AreEqual(installedPin, ReadSolverPin(edited.ProcessingSteps.Single(step => step.Id == solverId)));
            var staged = await runtime.StageFromBasisAsync(edited, draft.RevisionId, "edit-solver", original.Version,
                "owner", null, token).ConfigureAwait(false);
            var pending = staged.PendingRevision!;
            Assert.AreEqual("operator-draft", pending.Source);
            var before = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, before.Status);
            StringAssert.Contains(before.Description!, "choose Review apply for the pending draft", StringComparison.Ordinal);
            Assert.AreEqual(pending.RevisionId, before.Data["CatalogDraftRevisionId"]);

            await runtime.ActivateAsync(pending.RevisionId, "apply-solver", staged.Version, "owner", null, token).ConfigureAwait(false);
            var active = runtime.Snapshot!.Configuration;
            Assert.AreEqual(installedPin, ReadSolverPin(active.Pipeline.Steps.Single(step => step.Id == solverId)));
            var selected = await graphs.SelectLiveRevisionAsync(active, false, token).ConfigureAwait(false);
            var liveSolver = selected.Pipeline.Steps.Single(step => step.Type == ExposureAstrometryCaptureProcessingStep.CenteredAlias);
            Assert.AreEqual(solverId.Trim(), liveSolver.Id);
            Assert.AreEqual(installedPin, ReadSolverPin(liveSolver));
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("removed")]
    [DataRow("disabled")]
    [DataRow("inline")]
    public async Task RegisteredStackCatalogHealthAcceptsNamedGraphWithoutInstalledCatalogPin(string variant)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-named-no-pin");
        try
        {
            var legacy = await LoadAstrometryProfileAsync("Fixtures/installer-controlled-night.json").ConfigureAwait(false);
            var file = await BindRegisteredStackAsync(legacy, "1", token).ConfigureAwait(false);
            using var provider = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(provider, file, token).ConfigureAwait(false);
            var profile = runtime.Snapshot!.Configuration;
            var expanded = graphs.ExpandConfiguredProfile(profile).Pipeline;
            var solver = expanded.Steps.Single(step => step.Type == ExposureAstrometryCaptureProcessingStep.CenteredAlias);
            IReadOnlyList<CaptureProcessingStepConfig> steps;
            if (variant == "removed")
            {
                steps = expanded.Steps.Where(step => step != solver).ToArray();
            }
            else
            {
                var replacement = solver with { Enabled = false };
                if (variant == "inline")
                {
                    var inline = await ReadSolverPin(solver)!.ResolveAsync(CreateReferenceCatalog("1"), token).ConfigureAwait(false);
                    replacement = solver with
                    {
                        Options = JsonSerializer.SerializeToElement(new ExposureAstrometryCaptureOptions
                        {
                            Catalog = inline,
                            CaptureStride = 1
                        })
                    };
                }
                steps = expanded.Steps.Select(step => step == solver ? replacement : step).ToArray();
            }
            var registry = await ActivateNamedAsync(graphs, profile, expanded with { Steps = steps }, token).ConfigureAwait(false);
            var selected = await graphs.SelectLiveRevisionAsync(profile, false, token).ConfigureAwait(false);
            Assert.AreEqual(ProcessingGraphRegistryMode.Named, registry.Mode);
            Assert.AreEqual(registry.ActiveRevisionId, selected.State.RevisionId);
            var enabled = selected.Pipeline.Steps.SingleOrDefault(step =>
                step.Enabled != false && step.Type == ExposureAstrometryCaptureProcessingStep.CenteredAlias);
            if (variant == "inline")
            {
                Assert.IsNotNull(enabled);
                Assert.IsNull(ReadSolverPin(enabled));
            }
            else
            {
                Assert.IsNull(enabled);
            }
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static MeasuredAstrometryCatalogSelection? ReadSolverPin(CaptureProcessingStepConfig solver) =>
        ((ExposureAstrometryCaptureOptions)CaptureProcessingPipelineFactory.CreateOptionsInstance(
            solver.Options, typeof(ExposureAstrometryCaptureOptions))).CatalogSelection;

    [TestMethod]
    [DataRow("visible-apply", 19)]
    [DataRow("visible-rollback", 1)]
    [DataRow("outside-window", 21)]
    public async Task RegisteredStackCatalogHealthUsesOnlyVisibleHistoryAndKeepsRevisionPrivate(string scenario, int edits)
    {
        var token = CancellationToken.None;
        var root = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("registered-catalog-history");
        try
        {
            var replacement = await InitializeCatalogSwitchAsync(root, token).ConfigureAwait(false);
            using var restarted = CreateRegisteredStackHealthProvider(root);
            var (health, runtime, graphs) = await StartRegisteredStackHealthAsync(restarted, replacement, token).ConfigureAwait(false);
            var store = restarted.GetRequiredService<SqliteCaptureScheduleStore>();
            var schedule = await store.GetSnapshotAsync(token).ConfigureAwait(false);
            var matching = schedule.PendingRevision!;
            var basis = schedule.ActiveRevision;
            for (var index = 0; index < edits; index++)
            {
                var edited = basis.Profile with
                {
                    Schedule = basis.Definition with
                    {
                        SetpointProfiles = [basis.Definition.SetpointProfiles.Single() with { Gain = 151 + index }]
                    }
                };
                schedule = await runtime.StageFromBasisAsync(edited, basis.RevisionId, $"stale-edit-{index}",
                    schedule.Version, "owner", null, token).ConfigureAwait(false);
            }
            _ = scenario == "visible-rollback"
                ? await runtime.ActivateAsync(schedule.PendingRevision!.RevisionId, "activate-stale", schedule.Version,
                    "owner", null, token).ConfigureAwait(false)
                : await runtime.StageFromBasisAsync(basis.Profile, basis.RevisionId, "clear-pending", schedule.Version,
                    "owner", null, token).ConfigureAwait(false);
            var state = await runtime.GetOperatorStateAsync(token).ConfigureAwait(false);
            Assert.IsNull(state.PendingRevision);
            var visible = state.History.SingleOrDefault(revision => revision.RevisionId == matching.RevisionId);
            if (scenario == "outside-window")
            {
                Assert.HasCount(20, state.History);
                Assert.IsNull(visible);
                Assert.AreEqual(matching.RevisionId, (await store.GetRevisionAsync(matching.RevisionId, token).ConfigureAwait(false)).RevisionId);
                await AssertCatalogHistoryFallbackIsReadOnlyAsync(root, restarted, health, state, matching,
                    (await graphs.GetRegistryAsync(token).ConfigureAwait(false)).StateVersion, token).ConfigureAwait(false);
                return;
            }

            Assert.IsNotNull(visible);
            if (scenario == "visible-apply")
                Assert.AreEqual(visible.RevisionId, state.History[19].RevisionId, "The oldest visible row still has an action.");
            var rollback = visible.RevisionNumber < state.ActiveRevision.RevisionNumber;
            Assert.AreEqual(scenario == "visible-rollback", rollback);
            var action = rollback ? "Review rollback" : "Review apply";
            await AssertAnonymousCatalogGuidanceAsync(health, $"Revision history, choose {action}", token,
                visible, state.ActiveRevision).ConfigureAwait(false);
            var report = await health.CheckHealthAsync(new(), token).ConfigureAwait(false);
            Assert.AreEqual(visible.RevisionNumber, report.Data["CatalogHistoryRevisionNumber"]);
            if (rollback)
                await runtime.RollbackAsync(visible.RevisionId, "guided-rollback", state.StateVersion, "owner", null, token).ConfigureAwait(false);
            else
                await runtime.ActivateAsync(visible.RevisionId, "guided-apply", state.StateVersion, "owner", null, token).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(new(), token).ConfigureAwait(false)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task AssertCatalogHistoryFallbackIsReadOnlyAsync(string root, IServiceProvider provider,
        RegisteredStackHealthCheck health, CaptureScheduleOperatorState state, CaptureScheduleRevisionSnapshot matching,
        long graphVersion, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        var paths = RawIngressFileStore.GetPaths(root, started, id);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.PayloadAbsolutePath)!);
        var partial = Path.ChangeExtension(paths.PayloadAbsolutePath, ".partial.tmp");
        await RawCaptureIngressTests.WriteRawAdmissionIntentAsync(root, id, started).ConfigureAwait(false);
        await File.WriteAllBytesAsync(partial, [1, 2], token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(paths.PayloadAbsolutePath, [3, 4], token).ConfigureAwait(false);
        provider.GetRequiredService<RawCaptureIngress>().InvalidateEvidence();

        var lifecycle = RawIngressLifecycleLock.ForRoot(root);
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var description = await AssertAnonymousCatalogGuidanceAsync(health, "hvo-sky-install catalog select",
                deadline.Token, matching, state.ActiveRevision).ConfigureAwait(false);
            Assert.IsFalse(description.Contains("Revision history", StringComparison.Ordinal), description);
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
            Assert.AreEqual(state.StateVersion, reader.GetInt64(1));
            Assert.AreEqual(graphVersion, reader.GetInt64(2));
        }
        finally { lifecycle.Release(); }
    }

    private static async Task<string> AssertAnonymousCatalogGuidanceAsync(RegisteredStackHealthCheck health, string expected,
        CancellationToken token, params CaptureScheduleRevisionSnapshot[] revisions)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(health);
        builder.Services.AddSkyMonitorHealthChecks().AddCheck<RegisteredStackHealthCheck>("registered-stack");
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        app.MapSkyMonitorHealthEndpoints();
        await app.StartAsync(token).ConfigureAwait(false);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body);
        var check = json.RootElement.GetProperty("checks").EnumerateArray()
            .Single(entry => entry.GetProperty("name").GetString() == "registered-stack");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        Assert.AreEqual("Degraded", check.GetProperty("status").GetString());
        Assert.AreEqual(JsonValueKind.Null, check.GetProperty("data").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, check.GetProperty("error").ValueKind);
        var description = check.GetProperty("description").GetString()!;
        StringAssert.Contains(description, expected, StringComparison.Ordinal);
        foreach (var revision in revisions)
        {
            Assert.IsFalse(body.Contains(revision.RevisionId, StringComparison.Ordinal), body);
            Assert.IsFalse(description.Contains($"revision {revision.RevisionNumber}", StringComparison.OrdinalIgnoreCase), description);
        }
        return description;
    }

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
            StringAssert.Contains(before.Description!, "Review apply", StringComparison.Ordinal);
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
                StringAssert.Contains(warning.Description!, "choose Review apply for the pending draft", StringComparison.Ordinal);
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
            StringAssert.Contains(original, "Review apply", StringComparison.Ordinal);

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
                StringAssert.Contains(description!, "Review apply", StringComparison.Ordinal);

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
