using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static HVO.SkyMonitor.CameraAgent.Tests.Silo.SiloDatabaseOwnershipTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloArchiveWorkTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RemoteOutageKeepsThePreviousBindingDecision(bool verified)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        if (verified)
            await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.AreEqual(verified, installed.BindingVerified);

        store.Unreachable = true;
        await Assert.ThrowsExactlyAsync<SiloStoreUnavailableException>(() => installed.VerifyReadinessAsync(token).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual(verified, installed.BindingVerified);

        store.Unreachable = false;
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(installed.BindingVerified);
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, true)]
    [DataRow(false, true, true)]
    public async Task ReadinessChecksBothStoresBeforeJournalOrSiblingWrites(bool catalog, bool cached, bool outage)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        if (cached)
        {
            await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
            Assert.IsTrue(installed.BindingVerified);
        }
        var path = catalog ? installed.Index.Path : installed.State.Path;
        var clean = cached ? await File.ReadAllBytesAsync(path, token).ConfigureAwait(false) : null;
        await ExecuteAsync(path, Foreign, token).ConfigureAwait(false);
        store.Unreachable = outage;
        var before = SiloDatabaseOwnershipTests.Capture(installed.PhysicalState.Path);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refusal = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => installed.VerifyReadinessAsync(token).AsTask())
                .ConfigureAwait(false);
            Assert.AreEqual(cached ? "a drifted schema" : "unversioned schema objects", refusal.Found);
            Assert.IsFalse(installed.BindingVerified);
            AssertUnchanged(installed.PhysicalState.Path, before);
        }
        if (!cached)
            Assert.IsNull(store.Current(SiloObjectNamespace.SegmentKey(new(1, 1))));
        else
        {
            await File.WriteAllBytesAsync(path, clean!, token).ConfigureAwait(false);
            store.Unreachable = false;
            await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
            Assert.IsTrue(installed.BindingVerified);
        }
    }

    [TestMethod]
    public async Task CachedReadinessRefusesAMissingWriterHead()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(installed.BindingVerified);
        await ExecuteAsync(installed.State.Path, """
            DROP TRIGGER journal_head_no_delete;
            DELETE FROM journal_head;
            CREATE TRIGGER journal_head_no_delete BEFORE DELETE ON journal_head
            BEGIN SELECT RAISE(ABORT, 'the journal head is permanent'); END;
            """, token).ConfigureAwait(false);
        var before = SiloDatabaseOwnershipTests.Capture(installed.PhysicalState.Path);

        var refusal = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installed.VerifyReadinessAsync(token).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual("The Silo journal head is missing.", refusal.Message);
        Assert.IsFalse(installed.BindingVerified);
        AssertUnchanged(installed.PhysicalState.Path, before);
    }

    [TestMethod]
    [DataRow("local-binding", "silo.binding-mismatch")]
    [DataRow("writer-generation", "silo.writer-generation-mismatch")]
    [DataRow("remote-binding", "silo.installed-binding-refused")]
    public async Task CachedReadinessInvalidatesConflictingAuthority(string changed, string code)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(installed.BindingVerified);
        var cleanWriter = await File.ReadAllBytesAsync(installed.State.Path, token).ConfigureAwait(false);
        switch (changed)
        {
            case "local-binding":
                File.Delete(installed.State.Path);
                var foreign = new SiloPublicationState(installed.State.Path, LocalStore().Settings.Binding, silo.Clock);
                await foreign.InitializeAsync(token).ConfigureAwait(false);
                break;
            case "writer-generation":
                await ExecuteAsync(installed.State.Path, "UPDATE journal_head SET writer_generation = 2;", token).ConfigureAwait(false);
                break;
            case "remote-binding":
                store.Plant(CameraAgentSiloBinding.MarkerKey, "{}"u8.ToArray());
                break;
        }
        store.Unreachable = changed != "remote-binding";
        var before = SiloDatabaseOwnershipTests.Capture(installed.PhysicalState.Path);
        var refusal = await Assert.ThrowsExactlyAsync<SiloConflictException>(() => installed.VerifyReadinessAsync(token).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual(code, refusal.Code);
        Assert.IsFalse(installed.BindingVerified);
        AssertUnchanged(installed.PhysicalState.Path, before);

        await File.WriteAllBytesAsync(installed.State.Path, cleanWriter, token).ConfigureAwait(false);
        InstallBinding(settings, store);
        store.Unreachable = false;
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(installed.BindingVerified);
    }

    [TestMethod]
    public async Task CachedReadinessInvalidatesBindingOnALocalFileRefusal()
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(installed.BindingVerified);
        File.CreateSymbolicLink(installed.Index.Path + "-wal", installed.State.Path);

        var refusal = await Assert.ThrowsExactlyAsync<IOException>(() => installed.VerifyReadinessAsync(token).AsTask())
            .ConfigureAwait(false);
        StringAssert.Contains(refusal.Message, "regular physical files", StringComparison.Ordinal);
        Assert.IsFalse(installed.BindingVerified);
    }

    [TestMethod]
    public async Task CachedReadinessInvalidatesBindingOnASqliteCorruptionError()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        Assert.IsTrue(installed.BindingVerified);
        var path = installed.Index.Path;
        var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        bytes[100] = 0; // Keep the file header valid but corrupt the first B-tree page.
        await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);

        var refusal = await Assert.ThrowsExactlyAsync<SqliteException>(() => installed.VerifyReadinessAsync(token).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual(SQLitePCL.raw.SQLITE_CORRUPT, refusal.SqliteErrorCode);
        Assert.IsFalse(installed.BindingVerified);
    }

    [TestMethod]
    public async Task RefusingADriftedWriterPreservesTheDetachedCatalogWalThroughRestart()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        var root = Path.Combine(silo.RootPath, "installed");
        Dictionary<string, byte[]> before;
        string catalog;
        const string readValue = "SELECT evaluated_unix_ms FROM catalog_authority;";
        using (var installed = OpenLocal(settings, store, root, silo.Clock, silo.Payloads))
        {
            await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
            Assert.IsTrue(installed.BindingVerified);
            catalog = installed.Index.Path;
            Dictionary<string, byte[]> image;
            using (var observer = new SiloLiveFileObserver(installed.PhysicalState.Path))
            using (var writer = await SiloSqlite.OpenAsync(catalog, token).ConfigureAwait(false))
            {
                await SiloSqlite.ExecuteAsync(writer, null, "PRAGMA wal_checkpoint(TRUNCATE);", token).ConfigureAwait(false);
                var main = observer.Capture()[catalog];
                await SiloSqlite.ExecuteAsync(writer, null, "UPDATE catalog_authority SET evaluated_unix_ms = 42;", token).ConfigureAwait(false);
                image = observer.Capture();
                CollectionAssert.AreEqual(main, image[catalog]);
            }
            await File.WriteAllBytesAsync(catalog, image[catalog], token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(catalog + "-wal", image[catalog + "-wal"], token).ConfigureAwait(false);
            await ExecuteAsync(installed.State.Path, Foreign, token).ConfigureAwait(false);
            before = SiloDatabaseOwnershipTests.Capture(installed.PhysicalState.Path);
            await AssertRefusalAsync(installed).ConfigureAwait(false);
        }
        using (var restarted = OpenLocal(settings, store, root, silo.Clock, silo.Payloads))
        {
            await AssertRefusalAsync(restarted).ConfigureAwait(false);
        }

        var copy = Path.Combine(silo.RootPath, "catalog-copy.db");
        File.Copy(catalog, copy);
        using (var mainOnly = await SiloSqlite.OpenImmutableAsync(copy, token).ConfigureAwait(false))
            Assert.AreNotEqual(42L, await SiloSqlite.ScalarLongAsync(mainOnly, null, readValue, token).ConfigureAwait(false));
        File.Copy(catalog + "-wal", copy + "-wal");
        using var recovered = await SiloSqlite.OpenAsync(copy, token).ConfigureAwait(false);
        Assert.AreEqual(42L, await SiloSqlite.ScalarLongAsync(recovered, null, readValue, token).ConfigureAwait(false));

        async Task AssertRefusalAsync(SiloInstalledStorage installed)
        {
            var refusal = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => installed.VerifyReadinessAsync(token).AsTask())
                .ConfigureAwait(false);
            Assert.AreEqual("a drifted schema", refusal.Found);
            StringAssert.Contains(refusal.Message, SiloPublicationState.Format.Subject, StringComparison.Ordinal);
            Assert.IsFalse(installed.BindingVerified);
            AssertUnchanged(installed.PhysicalState.Path, before);
        }
    }

    [TestMethod]
    [DataRow("pending", false)]
    [DataRow("pending", true)]
    [DataRow("retired", false)]
    [DataRow("retired", true)]
    [DataRow("installed", false)]
    [DataRow("installed", true)]
    public async Task ReadinessAndCatalogStartupPreserveForeignDataAtEverySwapBoundary(string boundary, bool versioned)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        foreach (var ordinary in new[] { false, true })
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var (settings, store) = LocalStore();
                InstallBinding(settings, store);
                var root = Path.Combine(silo.RootPath, Guid.NewGuid().ToString("N"));
                using (var installed = OpenLocal(settings, store, root, silo.Clock, silo.Payloads))
                {
                    var target = installed.Index.Path;
                    var replacement = SiloCatalogFiles.Replacement(target);
                    await installed.Index.InitializeAsync(token).ConfigureAwait(false);
                    await installed.Index.SealForReplacementAsync(token).ConfigureAwait(false);
                    File.Move(target, replacement);
                    if (versioned) File.Copy(replacement, target);
                    await WriteForeignCatalogAsync(target, ordinary, suffix, token).ConfigureAwait(false);

                    // Stage the two other crash images explicitly. The protected product must never
                    // reach retirement itself with this input. After installation only cleanup remains.
                    if (boundary != "pending")
                    {
                        var retired = SiloCatalogFiles.Retired(target);
                        File.Move(target, retired);
                        if (suffix.Length != 0) File.Move(target + suffix, retired + suffix);
                        if (boundary == "installed") File.Move(replacement, target);
                    }
                }

                Dictionary<string, byte[]>? before = null;
                for (var restart = 0; restart < 2; restart++)
                {
                    using var installed = OpenLocal(settings, store, root, silo.Clock, silo.Payloads);
                    var target = installed.Index.Path;
                    var directory = installed.PhysicalState.Path;
                    var original = boundary == "pending" ? target : SiloCatalogFiles.Retired(target);
                    before ??= SiloDatabaseOwnershipTests.Capture(directory);
                    Assert.AreEqual(boundary != "retired", File.Exists(target));
                    Assert.AreEqual(boundary != "installed", File.Exists(SiloCatalogFiles.Replacement(target)));
                    Assert.IsTrue(File.Exists(original + suffix));
                    Assert.IsFalse(File.Exists(installed.State.Path));
                    await RefuseAsync(() => installed.VerifyReadinessAsync(token).AsTask()).ConfigureAwait(false);
                    Assert.IsFalse(installed.BindingVerified);
                    Assert.IsNull(store.Current(SiloObjectNamespace.SegmentKey(new(1, 1))));
                    await RefuseAsync(() => installed.Index.InitializeAsync(token).AsTask()).ConfigureAwait(false);

                    async Task RefuseAsync(Func<Task> action)
                    {
                        var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(action).ConfigureAwait(false);
                        var found = versioned ? "a drifted schema" : "unversioned schema objects";
                        Assert.AreEqual(found, error.Found);
                        Assert.AreEqual($"Silo catalog index has format '{found}', which this CameraAgent does not support " +
                            "(supported: 'hvo.cameraagent.silo.catalog-index/1'); fresh install required. It was refused read-only and left unchanged.",
                            error.Message);
                        AssertUnchanged(directory, before);
                        await AssertRowsAsync(original, ordinary, suffix == "-wal", token).ConfigureAwait(false);
                    }
                }
            }
    }

    private static async Task WriteForeignCatalogAsync(string target, bool ordinary, string suffix, CancellationToken token)
    {
        await ExecuteAsync(target, ordinary ? Ordinary : Foreign, token).ConfigureAwait(false);
        if (suffix == "-shm")
            await File.WriteAllBytesAsync(target + suffix, "stray"u8.ToArray(), token).ConfigureAwait(false);
        if (suffix != "-wal") return;
        Dictionary<string, byte[]> image;
        using (var observer = new SiloLiveFileObserver(Path.GetDirectoryName(target)!))
        using (var writer = await SiloSqlite.OpenAsync(target, token).ConfigureAwait(false))
        {
            await SiloSqlite.ExecuteAsync(writer, null, "PRAGMA journal_mode=WAL; PRAGMA wal_checkpoint(TRUNCATE);", token)
                .ConfigureAwait(false);
            var main = observer.Capture()[target];
            await SiloSqlite.ExecuteAsync(writer, null, ordinary ? "INSERT INTO application_data VALUES('wal');" :
                "INSERT INTO sqliteXforeign VALUES('wal');", token).ConfigureAwait(false);
            image = observer.Capture();
            CollectionAssert.AreEqual(main, image[target]);
        }
        await File.WriteAllBytesAsync(target, image[target], token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(target + "-wal", image[target + "-wal"], token).ConfigureAwait(false);
        await AssertRowsAsync(target, ordinary, true, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task CachedReadinessChecksTheRetiredCatalogBeforeConfirmingTheLiveOne()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        InstallBinding(settings, store);
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock, silo.Payloads);
        await installed.VerifyReadinessAsync(token).ConfigureAwait(false);
        var retired = SiloCatalogFiles.Retired(installed.Index.Path);
        await WriteForeignCatalogAsync(retired, false, "-wal", token).ConfigureAwait(false);
        var before = SiloDatabaseOwnershipTests.Capture(installed.PhysicalState.Path);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var refusal = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(
                () => installed.VerifyReadinessAsync(token).AsTask()).ConfigureAwait(false);
            Assert.AreEqual("unversioned schema objects", refusal.Found);
            Assert.IsFalse(installed.BindingVerified);
            AssertUnchanged(installed.PhysicalState.Path, before);
        }
    }

    [TestMethod]
    public async Task DisabledArchiveWorkerRefusesAChangedCachedIndexAndReportsTheSameFailureAfterRestart()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var (settings, store) = LocalStore();
        using var installed = OpenLocal(settings, store, Path.Combine(silo.RootPath, "installed"), silo.Clock);
        var marker = Marker(installed.Binding);
        var path = installed.PhysicalState.Resolve(marker.StoreId + ".db");
        await new SiloArchiveIndex(path, marker).InitializeAsync(token).ConfigureAwait(false);
        using var services = new ServiceCollection().AddSingleton(installed).BuildServiceProvider();
        var config = new ConfigurationManager();
        var section = config.GetSection(SiloArchiveFixture.SettingsPath);
        section["ReplicationEnabled"] = "false";
        section["StoreId"] = marker.StoreId;
        section["Bucket"] = marker.Bucket;
        section["SourceBindingId"] = marker.SourceBindingId;
        using var worker = new SiloArchiveWorker(config, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        Assert.AreEqual("disabled", (await worker.RunCycleAsync(token).ConfigureAwait(false)).State);
        await ExecuteAsync(path, Foreign, token).ConfigureAwait(false);
        var before = SiloDatabaseOwnershipTests.Capture(installed.PhysicalState.Path);
        using var restarted = new SiloArchiveWorker(config, services, silo.Clock, NullLogger<SiloArchiveWorker>.Instance);
        foreach (var owner in new[] { worker, restarted })
        {
            var failed = await owner.RunCycleAsync(token).ConfigureAwait(false);
            Assert.AreEqual("failed", failed.State);
            Assert.AreEqual("archive-configuration-or-evidence-invalid", failed.Reason);
            AssertUnchanged(installed.PhysicalState.Path, before);
        }
    }
}
