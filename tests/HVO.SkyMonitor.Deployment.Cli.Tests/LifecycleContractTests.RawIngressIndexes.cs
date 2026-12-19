using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [DataRow("indexed")]
    [DataRow("baseline")]
    [DataRow("absent")]
    [DataRow("non-regular-sidecar")]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task ImageRollbackReversesOnlyTheLiveIndexedJournalAfterSnapshot(string journal)
    {
        using var fixture = await LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Installed);
        var path = CameraAgentStateLayout.RawIngressDatabasePath(fixture.Paths.StateRoot);
        var indexed = journal is "indexed" or "non-regular-sidecar";
        if (journal != "absent") CreateJournal(path, indexed);

        const string reference = "ghcr.io/example/cameraagent@sha256:4444444444444444444444444444444444444444444444444444444444444444";
        var imageId = $"sha256:{new string('5', 64)}";
        var retained = fixture.Manifest.Image;
        fixture.Runner.ConfigureRuntime(fixture.Paths, retained.ImmutableReference, retained.ImageId,
            reference, imageId, fixture.Uid, fixture.Gid);
        fixture.Runner.OnComposeUp = _ => Assert.AreEqual(indexed ? 7 : 0, CountReadIndexes(path));
        var owner = new FakeOwnerClient(fixture.ApplicationIdentity);
        var lifecycle = new FakeLifecycleClient();
        var upgrade = await Execute(fixture.Request(LifecycleOperationKind.Upgrade) with
        {
            ImageReference = reference,
            NoDownload = true
        });
        Assert.AreEqual("completed", upgrade.Outcome);
        Assert.AreEqual(indexed ? 7 : 0, CountReadIndexes(path));

        // The same daemon now holds beta.7 as the active image and beta.6 as the rollback candidate.
        fixture.Runner.ConfigureRuntime(fixture.Paths, reference, imageId, retained.ImmutableReference, retained.ImageId,
            fixture.Uid, fixture.Gid);
        var stopCount = fixture.Runner.ComposeStopCount;
        var sawRawSnapshot = false;
        var prior = CameraAgentStateSnapshot.StepCompleted;
        CameraAgentStateSnapshot.StepCompleted = step =>
        {
            if (step != $"snapshot:{Path.GetRelativePath(fixture.Paths.StateRoot, path)}") return;
            Assert.IsGreaterThan(stopCount, fixture.Runner.ComposeStopCount);
            Assert.IsFalse(fixture.Runner.Running);
            Assert.AreEqual(indexed ? 7 : 0, CountReadIndexes(path));
            sawRawSnapshot = true;
            if (journal == "non-regular-sidecar") Directory.CreateDirectory(path + "-journal");
        };
        var retainedStarts = 0;
        fixture.Runner.OnComposeUp = image =>
        {
            if (image != retained.ImageId && image != retained.ImmutableReference) return;
            retainedStarts++;
            Assert.AreEqual(journal != "absent", sawRawSnapshot);
            Assert.IsGreaterThan(stopCount, fixture.Runner.ComposeStopCount);
            Assert.AreEqual(0, CountReadIndexes(path));
            Assert.AreEqual(journal != "absent", File.Exists(path));
        };
        try
        {
            if (journal == "non-regular-sidecar")
            {
                var error = await Assert.ThrowsExactlyAsync<InstallerException>(() => Execute(fixture.Request(LifecycleOperationKind.Rollback)));
                StringAssert.Contains(error.ToString(), path + "-journal", StringComparison.Ordinal);
                Assert.IsTrue(sawRawSnapshot);
                Assert.AreEqual(0, retainedStarts);
                Directory.Delete(path + "-journal");
                Assert.AreEqual(7, CountReadIndexes(path));
                return;
            }

            var rollback = await Execute(fixture.Request(LifecycleOperationKind.Rollback));
            Assert.AreEqual("completed", rollback.Outcome);
            Assert.AreEqual(retained.ImageId, rollback.Image!.ImageId);
            Assert.AreEqual(1, retainedStarts);
        }
        finally
        {
            CameraAgentStateSnapshot.StepCompleted = prior;
        }

        Task<LifecycleResult> Execute(LifecycleRequest request) => CameraAgentLifecycleManager.ExecuteAsync(
            request, fixture.Runner, _ => lifecycle, _ => owner, fixture.Uid, fixture.Gid, CancellationToken.None);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task ReinstallStartsWithAllSevenJournalReadIndexes()
    {
        using var fixture = await LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Uninstalled);
        var path = CameraAgentStateLayout.RawIngressDatabasePath(fixture.Paths.StateRoot);
        CreateJournal(path, indexed: true);
        fixture.Runner.ConfigureRuntime(fixture.Paths, fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId,
            fixture.Manifest.Image.ImmutableReference, fixture.Manifest.Image.ImageId, fixture.Uid, fixture.Gid, exists: false);
        fixture.Runner.OnComposeUp = _ => Assert.AreEqual(7, CountReadIndexes(path));

        var result = await CameraAgentLifecycleManager.ExecuteAsync(fixture.Request(LifecycleOperationKind.Reinstall),
            fixture.Runner, _ => new FakeLifecycleClient(), _ => new FakeOwnerClient(fixture.ApplicationIdentity),
            fixture.Uid, fixture.Gid, CancellationToken.None);

        Assert.AreEqual("completed", result.Outcome);
        Assert.AreEqual(1, fixture.Runner.ComposeUpCount);
        Assert.AreEqual(7, CountReadIndexes(path));
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The indexes are fixed product DDL applied to a disposable fixture.")]
    private static void CreateJournal(string path, bool indexed)
    {
        BaselineStateFixture.CreateRawIngress(path);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = BaselineCaptureProcessingSchema.Sql;
        command.ExecuteNonQuery();
        Assert.IsTrue(RawIngressBaselineSchema.HasBeta6ProcessingSchema(connection));
        if (!indexed) return;
        foreach (var index in ProcessingReadIndexSchema.Indexes)
        {
            command.CommandText = index.Create;
            command.ExecuteNonQuery();
        }
    }

    private static int CountReadIndexes(string path)
    {
        if (!File.Exists(path)) return 0;
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'index';";
        using var rows = command.ExecuteReader();
        var count = 0;
        while (rows.Read())
        {
            if (ProcessingReadIndexSchema.Indexes.Any(index => index.Name == rows.GetString(0))) count++;
        }
        return count;
    }
}
