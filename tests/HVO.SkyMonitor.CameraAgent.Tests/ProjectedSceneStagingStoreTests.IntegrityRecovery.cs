using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class ProjectedSceneStagingStoreTests
{
    // After a failed directory sync, power loss can keep the change or revert it.
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("complete", "kept")]
    [DataRow("complete", "reverted")]
    [DataRow("complete", "retried")]
    [DataRow("delete", "kept")]
    [DataRow("delete", "reverted")]
    [DataRow("delete", "retried")]
    [DataRow("delete-completed", "kept")]
    [DataRow("delete-completed", "reverted")]
    [DataRow("delete-completed", "retried")]
    [DataRow("remove-unowned", "kept")]
    [DataRow("remove-unowned", "reverted")]
    [DataRow("remove-unowned", "retried")]
    [DataRow("reconcile", "kept")]
    [DataRow("reconcile", "reverted")]
    public async Task FailedStageDirectorySyncKeepsItsIntegrityIntentUntilRecovery(string operation, string outcome)
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            var key = new string('C', 64);
            using var stages = CreateStore(root);
            var active = await StageUnownedAsync(stages, root, key).ConfigureAwait(false);
            var marker = Path.ChangeExtension(active, ".completed.json");
            if (operation == "delete-completed") await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
            var changed = operation == "delete-completed" ? marker : active;
            var evidence = await File.ReadAllBytesAsync(changed, token).ConfigureAwait(false);
            DeploymentLocationSnapshot identity;
            using (var locations = OpenLocations(root))
            {
                identity = await locations.InitializeAsync(LocationSeed, token).ConfigureAwait(false);
                Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                Assert.AreEqual(0L, await CountPendingAsync(root).ConfigureAwait(false));

                stages.BeforeDirectorySyncForTest = _ => throw new IOException("Injected staging directory fsync EIO.", 5);
                await Assert.ThrowsExactlyAsync<IOException>(ApplyAsync).ConfigureAwait(false);
                stages.BeforeDirectorySyncForTest = null;

                Assert.IsFalse(File.Exists(changed));
                Assert.AreEqual(operation == "complete" ? 2L : 1L, await CountPendingAsync(root).ConfigureAwait(false),
                    "An unconfirmed change must stay pending.");
                if (outcome == "retried")
                {
                    await ApplyAsync().ConfigureAwait(false);
                    Assert.AreEqual(identity, await locations.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
                    Assert.AreEqual(identity, await locations.VerifyInstallationAsync(LocationSeed, token).ConfigureAwait(false));
                }
            }
            if (outcome == "reverted")
            {
                File.Delete(marker);
                await File.WriteAllBytesAsync(changed, evidence, token).ConfigureAwait(false);
            }

            using var recovered = OpenLocations(root);
            Assert.AreEqual(identity, await recovered.InitializeAsync(LocationSeed, token).ConfigureAwait(false));
            Assert.AreEqual(identity, await recovered.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));
            Assert.AreEqual(identity, await recovered.VerifyInstallationAsync(LocationSeed, token).ConfigureAwait(false));
            Assert.AreEqual(0L, await CountPendingAsync(root).ConfigureAwait(false));
            Assert.AreEqual(outcome == "reverted", File.Exists(changed));
            // Later managed writes still match the recovered expectations.
            await stages.RemoveUnownedAsync(key, token).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(active) || File.Exists(marker));
            Assert.AreEqual(identity, await recovered.FullVerifyAsync(LocationSeed, token).ConfigureAwait(false));

            async Task ApplyAsync()
            {
                if (operation == "complete") await stages.MarkCompletedAsync(key, token).ConfigureAwait(false);
                else if (operation == "delete") await stages.DeleteAsync(key, token).ConfigureAwait(false);
                else if (operation == "delete-completed") await stages.DeleteCompletedAsync(key, token).ConfigureAwait(false);
                else if (operation == "remove-unowned") await stages.RemoveUnownedAsync(key, token).ConfigureAwait(false);
                else await stages.ReconcileAsync(new HashSet<string>(StringComparer.Ordinal), token).ConfigureAwait(false);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<long> CountPendingAsync(string root, bool denied = false)
    {
        using var ledger = new SqliteConnection(
            $"Data Source={Path.Combine(root, ".location", "retained-integrity.v1.db")};Pooling=False;Mode=ReadOnly");
        await ledger.OpenAsync().ConfigureAwait(false);
        using var command = ledger.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pending WHERE denied = $denied;";
        command.Parameters.AddWithValue("$denied", denied);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }
}
