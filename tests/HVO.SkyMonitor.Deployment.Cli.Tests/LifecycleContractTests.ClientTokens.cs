using System.Globalization;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

/// <summary>
/// Proves snapshot recovery cannot reissue a token another client already received, using the baseline store schemas.
/// </summary>
public sealed partial class LifecycleContractTests
{
    private const string AutomationStore = "raw/.automation/local-automations.db";

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("capture_schedule_state", "version",
        ScheduleRevision + "INSERT INTO capture_schedule_state(state_key, active_revision_id, version, updated_unix_ms) VALUES(1, 'profile-00000001-abcdefabcdef', 4, 0);",
        DisplayName = "schedule")]
    [DataRow("named_rig_selection", "version", "UPDATE named_rig_selection SET version = 4;", DisplayName = "rig selection")]
    [DataRow("calibration_library_state", "version", "UPDATE calibration_library_state SET version = 4;", DisplayName = "calibration library")]
    [DataRow("processing_graph_registry_state", "state_version",
        "INSERT INTO processing_graph_revisions(revision_id, graph_name, revision_name, lifecycle, definition_identity_sha256, " +
        "shared_plan_identity_sha256, local_plan_identity_sha256, pipeline_json, definition_json, frozen_plan_json, nodes_json, created_unix_ms) " +
        "VALUES('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'basic', 'configured', 'Active', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', CAST('{}' AS BLOB), CAST('{}' AS BLOB), CAST('{}' AS BLOB), CAST('[]' AS BLOB), 0);" +
        "INSERT INTO processing_graph_registry_state(state_key, selection_mode, active_revision_id, configured_basic_revision_id, state_version, updated_unix_ms) " +
        "VALUES(1, 'ConfiguredBasic', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 4, 0);",
        DisplayName = "processing graph registry")]
    public async Task PendingUpgradeRecovery_AVersionAClientWasGivenAfterTheSnapshot_NeverMatchesTheRestoredState(string table, string column, string seed)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        SeedStores(fixture.Paths);
        ExecuteSql(RawIngressPath(fixture.Paths), seed);
        // Before verification, the candidate takes three edits, handing out versions 5, 6 and 7 for states the snapshot never had.
        await RecoverFromCandidateWriteAsync(fixture, () =>
            ExecuteSql(RawIngressPath(fixture.Paths), $"UPDATE {table} SET {column} = 7;"));

        // A client still holding 7 (or 5, or 6) is stale against the restored state, and the next edit issues 9.
        Assert.AreEqual(8, ReadCounter(fixture.Paths, "raw/journal/raw-ingress.db", $"SELECT {column} FROM {table} WHERE state_key = 1;"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task PendingUpgradeRecovery_AutomationDefinitionVersionsHandedOutAfterTheSnapshot_AreNeverIssuedAgain()
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        SeedStores(fixture.Paths);
        var automation = CameraAgentStateSnapshot.StorePath(fixture.Paths.StateRoot, AutomationStore);
        ExecuteSql(automation, BaselineStateFixture.AutomationCountersSql);
        SaveDefinition(automation, "kept", 1, 2, 3);
        SaveDefinition(automation, "removed-later", 1, 2);
        // Fault injection exercises the counter carry with writes made by the uncommitted candidate.
        await RecoverFromCandidateWriteAsync(fixture, () =>
        {
            SaveDefinition(automation, "kept", 4, 5, 6);
            SaveDefinition(automation, "created", 1, 2);
            RemoveDefinition(automation, "removed-later", 3);
        });

        Assert.AreEqual(7, ReadCounter(fixture.Paths, AutomationStore, "SELECT version FROM automation_definitions WHERE definition_id = 'kept';"));
        Assert.AreEqual(4, ReadCounter(fixture.Paths, AutomationStore, "SELECT version FROM automation_definitions WHERE definition_id = 'removed-later';"));
        // The definition the snapshot never had stays gone, recorded as removed above version 2, so recreating it
        // (the store continues a removed definition's line) issues 4, not 1.
        Assert.AreEqual(0, ReadCounter(fixture.Paths, AutomationStore, "SELECT COUNT(*) FROM automation_definitions WHERE definition_id = 'created';"));
        Assert.AreEqual(3, ReadCounter(fixture.Paths, AutomationStore, "SELECT MAX(version) FROM automation_definition_revisions WHERE definition_id = 'created';"));
        Assert.AreEqual(1, ReadCounter(fixture.Paths, AutomationStore,
            "SELECT removed FROM automation_definition_revisions WHERE definition_id = 'created' AND version = 3;"));
        Assert.AreEqual(1, ReadCounter(fixture.Paths, AutomationStore,
            $"SELECT COUNT(*) FROM automation_definition_revisions WHERE definition_id = 'created' AND version = 3 AND definition_json = '{DefinitionJson("created", 2)}';"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task PendingUpgradeRecovery_AnEnvironmentalJournalRowIdIsNeverReissued()
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        SeedStores(fixture.Paths);
        var path = CameraAgentStateSnapshot.StorePath(fixture.Paths.StateRoot, EnvironmentStore);
        ExecuteSql(path, EnvironmentalFixtureSchema + "INSERT INTO environmental_observation_journal VALUES(10);");
        await RecoverFromCandidateWriteAsync(fixture, () =>
            ExecuteSql(path, "INSERT INTO environmental_observation_journal VALUES(25);"));

        Assert.AreEqual(25, ReadCounter(fixture.Paths, EnvironmentStore, EnvironmentalSequence));
        ExecuteSql(path, "INSERT INTO environmental_observation_journal DEFAULT VALUES;");
        Assert.AreEqual(26, ReadCounter(fixture.Paths, EnvironmentStore, "SELECT MAX(record_id) FROM environmental_observation_journal;"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task PendingUpgradeRecovery_CenteredViewChangeOrdersRemainAboveTheSiloCursor()
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        SeedStores(fixture.Paths);
        var raw = RawIngressPath(fixture.Paths);
        ExecuteSql(raw, """
            INSERT INTO processing_centered_view_bases
                (base_id, stream_id, camera_id, reference_id, reference_order, kind, definition, registered_utc)
            VALUES ('base', 'stream', 'camera', 'capture', 1, 0, '{}', 0);
            """);
        ExecuteSql(raw, RegisterChange);

        // The candidate advances the view stream after the checkpoint. Silo's publication cursor
        // continues to refer to that order after the raw-ingress checkpoint is restored.
        await RecoverFromCandidateWriteAsync(fixture, () => ExecuteSql(raw, RegisterChange));
        Assert.AreEqual(1, ReadCounter(fixture.Paths, "raw/journal/raw-ingress.db",
            "SELECT COUNT(*) FROM processing_centered_view_changes;"));

        ExecuteSql(raw, RegisterChange);
        Assert.AreEqual(3, ReadCounter(fixture.Paths, "raw/journal/raw-ingress.db",
            "SELECT MAX(change_order) FROM processing_centered_view_changes;"));
    }

    private const string RegisterChange = """
        INSERT INTO processing_centered_view_changes
            (stream_id, base_id, revision_id, committed_utc, selected_live)
        VALUES ('stream', 'base', 'revision', 0, 1);
        """;

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(1, true, DisplayName = "created at version 1, as the baseline recreates it")]
    [DataRow(3, false, DisplayName = "advanced to version 3")]
    public async Task PendingUpgradeRecovery_ScheduleStateTheSnapshotLacks_IsCarriedOnlyWhenTheLazyRowWouldMatch(int liveVersion, bool matches)
    {
        using var fixture = await BaselineUpgradeFixtureAsync();
        SeedStores(fixture.Paths);
        ExecuteSql(RawIngressPath(fixture.Paths), ScheduleRevision);
        using var error = new StringWriter();
        await RecoverFromCandidateWriteAsync(fixture, () => ExecuteSql(RawIngressPath(fixture.Paths), string.Create(CultureInfo.InvariantCulture,
            $"INSERT INTO capture_schedule_state(state_key, active_revision_id, version, updated_unix_ms) VALUES(1, 'profile-00000001-abcdefabcdef', {liveVersion}, 0);")),
            error);

        // The restore recreates the original store. A higher version without a matching row is reported.
        Assert.AreEqual(0, ReadCounter(fixture.Paths, "raw/journal/raw-ingress.db", "SELECT COUNT(*) FROM capture_schedule_state;"));
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        if (matches)
            Assert.IsFalse(error.ToString().Contains("could not carry", StringComparison.Ordinal), error.ToString());
        else
            StringAssert.Contains(error.ToString(),
                "could not carry the capture-schedule-version counter of 'raw/journal/raw-ingress.db' with key \"1\" (the snapshot has no row to carry it into)",
                StringComparison.Ordinal);
    }

    private const string ScheduleRevision =
        "INSERT INTO capture_schedule_revisions(revision_id, revision_number, profile_json, profile_sha256, schedule_sha256, source, actor, created_unix_ms) " +
        "VALUES('profile-00000001-abcdefabcdef', 1, CAST('{}' AS BLOB), 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'file-bootstrap', 'system', 0);";

    private static async Task UpgradeAndCommitAsync(LifecycleFixture fixture)
        => Assert.AreEqual("completed", (await CameraAgentLifecycleManager.ExecuteAsync(
            UpgradeRequest(fixture), fixture.Runner, _ => new FakeLifecycleClient(),
            _ => new FakeOwnerClient(fixture.ApplicationIdentity), fixture.Uid, fixture.Gid, CancellationToken.None)).Outcome);

    private static async Task RecoverFromCandidateWriteAsync(
        LifecycleFixture fixture, Action candidateWrite, TextWriter? error = null, ICameraAgentLifecycleClient? lifecycle = null)
    {
        fixture.Runner.OnComposeUp = image =>
        {
            if (image == CandidateImageId) candidateWrite();
        };
        await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentLifecycleManager.ExecuteAsync(
            UpgradeRequest(fixture), fixture.Runner, _ => lifecycle ?? new FakeLifecycleClient(),
            _ => new FakeOwnerClient(fixture.ApplicationIdentity) { RejectNextVerification = true },
            fixture.Uid, fixture.Gid, CancellationToken.None, error: error ?? TextWriter.Null));
        Assert.AreEqual(fixture.Manifest.Image.ImageId, fixture.Runner.ActiveImageId);
        var journal = await CameraAgentLifecycleManager.ReadOperationAsync(fixture.Paths.LifecycleStatePath, CancellationToken.None);
        Assert.IsNotNull(journal!.StateSnapshotRestoredUtc);
    }

    /// <summary>Saves an automation definition at each of <paramref name="versions"/> in turn, as the store does.</summary>
    private static void SaveDefinition(string automation, string id, params int[] versions)
    {
        foreach (var version in versions)
        {
            ExecuteSql(automation, string.Create(CultureInfo.InvariantCulture, $"""
                INSERT INTO automation_definitions(definition_id, name, enabled, task_kind, task_target, trigger_kind,
                    trigger_interval, trigger_epoch_unix_ms, version, revision_sha256, updated_unix_ms, actor)
                VALUES('{id}', '{id}', 1, 'time-lapse', 'night', 'interval', 60, 0, {version}, '{Sha(id, version)}', 0, 'owner')
                ON CONFLICT(definition_id) DO UPDATE SET version = excluded.version, revision_sha256 = excluded.revision_sha256;
                INSERT INTO automation_definition_revisions(definition_id, version, revision_sha256, definition_json, removed, recorded_unix_ms, actor)
                VALUES('{id}', {version}, '{Sha(id, version)}', '{DefinitionJson(id, version)}', 0, 0, 'owner');
                """));
        }
    }

    private static void RemoveDefinition(string automation, string id, int version)
        => ExecuteSql(automation, string.Create(CultureInfo.InvariantCulture, $"""
            DELETE FROM automation_definitions WHERE definition_id = '{id}';
            INSERT INTO automation_definition_revisions(definition_id, version, revision_sha256, definition_json, removed, recorded_unix_ms, actor)
            VALUES('{id}', {version}, '{Sha(id, version - 1)}', '{DefinitionJson(id, version - 1)}', 1, 0, 'owner');
            """));

    private static string DefinitionJson(string id, int version)
        => string.Create(CultureInfo.InvariantCulture, $"{{\"definitionId\":\"{id}\",\"edit\":{version}}}");

    private static string Sha(string id, int version)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(DefinitionJson(id, version))));
}
