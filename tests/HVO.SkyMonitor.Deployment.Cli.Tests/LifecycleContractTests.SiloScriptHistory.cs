using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloReplacementKeepsCutoffScriptHistoryAndAdvancesIssuedVersionsOnce()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, withScripts: true, history: new ScriptHistory());

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloReplacementRecoversVerifiedScriptStoreFirstCreatedAfterCutoff()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, withScripts: true, history: new ScriptHistory(firstStore: true));

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloReplacementRefusesChangedScriptSurvivorBeforeOpeningWriter()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, withScripts: true,
            history: new ScriptHistory(firstStore: true, damagedTransfer: true));

    [TestMethod]
    [DoNotParallelize]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public Task SiloRetirementLeavesSourceFencedOnMalformedLatestScriptRevision()
        => VerifySiloReplacementAsync("owner-ready", beta1Result: false, withScripts: true,
            history: new ScriptHistory(invalidRevision: true));

    // The cutoff has both attachment models. Retirement sees the fixture's independent live configuration.
    // Only SQLite control and history fields cross this boundary. No task is registered or executed.
    private sealed class ScriptHistory(bool firstStore = false, bool damagedTransfer = false, bool invalidRevision = false)
    {
        public bool DamagedTransfer { get; } = damagedTransfer;
        public bool InvalidRevision { get; } = invalidRevision;
        private readonly Dictionary<string, string> _preserved = new(StringComparer.Ordinal);
        private string _issuedDigest = string.Empty;
        private string _recoveredDigest = string.Empty;

        private static readonly ScriptEdit Cutoff = new("sky", 1, "dusk." + new string('A', 64), "before", "Succeeded");
        private static readonly ScriptEdit Edited = new("sky", 2, "dawn." + new string('B', 64), "after", "Skipped");
        private static readonly ScriptEdit Added = new("late", 1, "night." + new string('D', 64), "added", "Skipped");

        public void PrepareCutoff(InstallationPaths paths)
        {
            var store = Store(paths.StateRoot);
            Assert.IsFalse(File.Exists(store));
            if (firstStore) return;
            CreateStore(store);
            Cutoff.Save(store, recorded: 0);
        }

        public async Task IssueAfterCutoffAsync(LifecycleFixture fixture, OwnerBackupVault vault, BackupRecord backup)
        {
            var archive = Path.Combine(vault.Root, backup.Name);
            _preserved.Add(archive, backup.ArchiveSha256);
            _preserved.Add(archive + BackupVaultFiles.RecordSuffix, backup.ReceiptSha256());
            var store = Store(fixture.Paths.StateRoot);
            var later = backup.Silo!.CutoffUtc.ToUnixTimeMilliseconds() + 1;
            if (firstStore)
                CreateStore(store);
            else
                Edited.Save(store, later);
            Added.Save(store, later);
            if (InvalidRevision)
            {
                // Single damaged digit in the newest sky revision. Its length still satisfies the STRICT schema.
                ExecuteSql(store, """
                    UPDATE automation_definition_revisions SET revision_sha256 = 'X' || substr(revision_sha256, 2)
                    WHERE definition_id = 'sky' AND version = 2;
                    """);
            }
            _issuedDigest = await DigestAsync(store);
        }

        public async Task CheckStoppedRetirementAsync(InstallationPaths paths, BackupRecord backup)
        {
            var root = Path.Combine(paths.OperationsRoot, "silo-retirements", backup.OperationId.ToString("D"));
            Assert.IsTrue(File.Exists(Path.Combine(root, "intent.json")));
            Assert.IsFalse(File.Exists(Path.Combine(root, "revoked.json")));
            Assert.IsFalse(File.Exists(Path.Combine(root, "retirement.json")));
            await CheckSourcesAsync(paths.StateRoot);
        }

        public async Task<string> TransferAsync(string retirement, string stage)
        {
            var staged = Store(Path.Combine(stage, "instance", "state"));
            if (firstStore)
                Assert.IsFalse(File.Exists(staged));
            else
                Cutoff.CheckCurrent(staged, 1);

            var proof = Path.Combine(retirement, "retirement.json");
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(proof));
            var floors = document.RootElement.GetProperty("floors").EnumerateArray()
                .Where(row => row.GetProperty("store").GetString() == AutomationStore &&
                    row.GetProperty("counter").GetString() == "automation-definition-version")
                .ToDictionary(row => row.GetProperty("key").GetString()!, row => row.GetProperty("value").GetInt64(), StringComparer.Ordinal);
            Assert.HasCount(firstStore ? 1 : 2, floors);
            Assert.AreEqual(1L, floors[Added.Id]);
            if (!firstStore) Assert.AreEqual(2L, floors[Edited.Id]);

            var saved = document.RootElement.GetProperty("survivingStores").EnumerateArray()
                .Single(row => row.GetProperty("relativePath").GetString() == AutomationStore);
            var name = saved.GetProperty("snapshotFile").GetString()!;
            var survivor = Directory.EnumerateFiles(retirement).Single(file => Path.GetFileName(file) == name);
            var digest = saved.GetProperty("sha256").GetString()!;
            Assert.AreEqual(digest, await DigestAsync(survivor));
            Added.CheckCurrent(survivor, 1);
            if (!firstStore) Edited.CheckCurrent(survivor, 2);
            _preserved.Add(proof, await DigestAsync(proof));
            _preserved.Add(survivor, digest);

            var copy = retirement + "-transfer";
            SafeFileSystem.CreateOwnerDirectory(copy);
            foreach (var file in Directory.EnumerateFiles(retirement))
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            var transferred = Path.Combine(copy, Path.GetFileName(survivor));
            Assert.AreEqual(digest, await DigestAsync(transferred));
            if (DamagedTransfer)
                await File.AppendAllTextAsync(transferred, "damaged");
            return copy;
        }

        public async Task CheckStoppedActivationAsync(LifecycleFixture fixture, string stage)
        {
            Assert.IsTrue(File.Exists(Path.Combine(stage, "activation.json")));
            Assert.IsFalse(File.Exists(Path.Combine(stage, "inventory-verified.json")));
            Assert.IsFalse(File.Exists(Path.Combine(stage, "writer.json")));
            Assert.IsFalse(File.Exists(Path.Combine(stage, "activation-result.json")));
            var store = Store(fixture.Paths.StateRoot);
            Assert.IsFalse(File.Exists(store));
            var directory = Path.GetDirectoryName(store)!;
            if (Directory.Exists(directory))
                Assert.IsEmpty(Directory.GetFiles(directory, "*.recovery-store-*"));
            await CheckSourcesAsync(FormerState(fixture));
        }

        public async Task CheckInterruptedCarryAsync(InstallationPaths paths, string stage)
        {
            Assert.IsTrue(File.Exists(Path.Combine(stage, "inventory-verified.json")));
            Assert.IsFalse(File.Exists(Path.Combine(stage, "activation-result.json")));
            var store = Store(paths.StateRoot);
            Assert.AreEqual(1L, Scalar(store, "SELECT COUNT(*) FROM automation_definitions"));
            Assert.AreEqual(1L, Scalar(store, "SELECT COUNT(*) FROM automation_runs"));
            Assert.AreEqual(firstStore ? 1L : 2L, Scalar(store, "SELECT COUNT(*) FROM automation_definition_revisions"));
            if (firstStore)
            {
                // No cutoff database. The verified survivor supplies the complete line and its history.
                Added.CheckCurrent(store, 1);
            }
            else
            {
                // Control version advances past the issued edit, but content and history stay at the cutoff.
                Cutoff.CheckCurrent(store, 3);
                Assert.AreEqual(0L, Scalar(store, "SELECT COUNT(*) FROM automation_definitions WHERE definition_id = 'late'"));
                Assert.AreEqual(1L, Scalar(store, $"""
                    SELECT COUNT(*) FROM automation_definition_revisions WHERE definition_id = 'late' AND version = 2
                        AND removed = 1 AND actor = 'hvo-sky-install' AND revision_sha256 = '{Added.Hash}' AND definition_json = '{Added.Json}'
                    """));
            }
            _recoveredDigest = await DigestAsync(store);
        }

        public async Task CheckRetryAsync(LifecycleFixture fixture)
        {
            Assert.AreEqual(_recoveredDigest, await DigestAsync(Store(fixture.Paths.StateRoot)));
            await CheckSourcesAsync(FormerState(fixture));
        }

        private async Task CheckSourcesAsync(string source)
        {
            Assert.AreEqual(_issuedDigest, await DigestAsync(Store(source)));
            foreach (var (path, digest) in _preserved)
                Assert.AreEqual(digest, await DigestAsync(path));
        }

        private static string FormerState(LifecycleFixture fixture) => Path.Combine(fixture.Root, "former-instance", "state");
        private static string Store(string root) => CameraAgentStateSnapshot.StorePath(root, AutomationStore);
        private static Task<string> DigestAsync(string path) => SafeFileSystem.ComputeSha256Async(path, CancellationToken.None);

        private static void CreateStore(string store)
            => ExecuteSql(store, BaselineStateFixture.AutomationCountersSql + """
                CREATE TABLE automation_runs (sequence INTEGER PRIMARY KEY AUTOINCREMENT, definition_id TEXT NOT NULL,
                    run_key TEXT UNIQUE NOT NULL, revision_sha256 TEXT NOT NULL, outcome TEXT NOT NULL) STRICT;
                """);
    }

    private sealed record ScriptEdit(string Id, int Version, string Target, string Run, string Outcome)
    {
        public string Json { get; } = JsonSerializer.Serialize(new
        {
            DefinitionId = Id,
            Name = Id,
            Enabled = true,
            TaskKind = "CustomScript",
            TaskTarget = Target,
            TriggerKind = "Periodic",
            TriggerInterval = 60,
            TriggerEpochUtc = DateTimeOffset.UnixEpoch,
            SourceWindow = (string?)null
        }, JsonSerializerOptions.Web);

        public string Hash
        {
            get
            {
                var revision = JsonNode.Parse(Json)!;
                revision["schema"] = "hvo-cameraagent-local-automation-v2";
                return CaptureContractJson.ComputeCanonicalJsonSha256(revision);
            }
        }

        public void Save(string store, long recorded)
            => ExecuteSql(store, string.Create(CultureInfo.InvariantCulture, $"""
                INSERT INTO automation_definitions(definition_id, name, enabled, task_kind, task_target, trigger_kind,
                    trigger_interval, trigger_epoch_unix_ms, version, revision_sha256, updated_unix_ms, actor)
                VALUES ('{Id}', '{Id}', 1, 'CustomScript', '{Target}', 'Periodic', 60, 0, {Version}, '{Hash}', {recorded}, 'owner')
                ON CONFLICT(definition_id) DO UPDATE SET version = excluded.version, task_target = excluded.task_target,
                    updated_unix_ms = excluded.updated_unix_ms, revision_sha256 = excluded.revision_sha256;
                INSERT INTO automation_definition_revisions(definition_id, version, revision_sha256, definition_json, removed, recorded_unix_ms, actor)
                VALUES ('{Id}', {Version}, '{Hash}', '{Json}', 0, {recorded}, 'owner');
                INSERT INTO automation_runs(definition_id, run_key, revision_sha256, outcome) VALUES ('{Id}', '{Run}', '{Hash}', '{Outcome}');
                """));

        public void CheckCurrent(string store, int controlVersion)
        {
            Assert.AreEqual(1L, Scalar(store, string.Create(CultureInfo.InvariantCulture, $"""
                SELECT COUNT(*) FROM automation_definitions WHERE definition_id = '{Id}' AND task_kind = 'CustomScript'
                    AND task_target = '{Target}' AND version = {controlVersion} AND enabled = 1 AND revision_sha256 = '{Hash}'
                """)));
            Assert.AreEqual(1L, Scalar(store, string.Create(CultureInfo.InvariantCulture, $"""
                SELECT COUNT(*) FROM automation_definition_revisions WHERE definition_id = '{Id}' AND version = {Version}
                    AND removed = 0 AND revision_sha256 = '{Hash}' AND definition_json = '{Json}'
                """)));
            Assert.AreEqual(1L, Scalar(store, $"""
                SELECT COUNT(*) FROM automation_runs WHERE definition_id = '{Id}' AND run_key = '{Run}'
                    AND revision_sha256 = '{Hash}' AND outcome = '{Outcome}'
                """));
        }
    }
}
