using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloCatalogClientTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    [DataRow(true, true, true)]
    public async Task ARefusalNeverUnlocksTheClientOnTheNextAttempt(bool writer, bool recovery, bool wal)
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, 1)).ConfigureAwait(false);
        var target = silo.Index.Path;
        var replacement = SiloCatalogFiles.Replacement(target);
        var metadata = SiloPublicationState.BindingMetadata(silo.Binding);
        var options = new SiloRebuildOptions(silo.Local, Writer: await silo.WriterEvidenceAsync().ConfigureAwait(false));
        await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        var sealedImage = await File.ReadAllBytesAsync(target, token).ConfigureAwait(false);
        if (wal) await silo.Index.InitializeAsync(token).ConfigureAwait(false);
        if (recovery)
        {
            // Normal initialization would consume an already staged replacement.
            await File.WriteAllBytesAsync(replacement, sealedImage, token).ConfigureAwait(false);
            CollectionAssert.AreEqual(sealedImage, await File.ReadAllBytesAsync(replacement, token).ConfigureAwait(false));
        }

        var identity = SiloFiles.Identity(target);
        Assert.IsNotNull(identity);
        string? committed;
        using (var observer = new SiloLiveFileObserver(silo.RootPath))
        using (var live = await SiloSqlite.OpenAsync(target, token).ConfigureAwait(false))
        using (var transaction = writer ? SiloSqlite.BeginImmediate(live) : SiloSqlite.BeginReadSnapshot(live))
        {
            Assert.AreEqual(wal ? "wal" : "delete", await SiloSqlite.ScalarStringAsync(live, transaction,
                "PRAGMA journal_mode;", token).ConfigureAwait(false));
            committed = await ReadPublicationAsync(live, transaction, token).ConfigureAwait(false);
            Assert.IsNotNull(committed);
            var locks = LockCount(identity.Value.Inode);
            Assert.IsGreaterThan(0, locks);
            var before = observer.Capture();
            for (var attempt = 0; attempt < 4; attempt++)
            {
                Assert.AreEqual(recovery, File.Exists(replacement));
                if (recovery) CollectionAssert.AreEqual(sealedImage, observer.Capture()[replacement]);
                var error = await Assert.ThrowsExactlyAsync<IOException>(AttemptAsync).ConfigureAwait(false);
                StringAssert.Contains(error.Message, "busy Silo catalog", StringComparison.Ordinal);
                Assert.AreEqual(locks, LockCount(identity.Value.Inode));
                Assert.AreEqual(identity, SiloFiles.Identity(target));
                Assert.AreSame(live, transaction.Connection);
                Assert.AreEqual(recovery, File.Exists(replacement));
                Assert.IsFalse(File.Exists(SiloCatalogFiles.Retired(target)));
                Assert.IsFalse(File.Exists(SiloCatalogFiles.Building(target)));
                Assert.AreEqual(committed, await ReadPublicationAsync(live, transaction, token).ConfigureAwait(false));
                SiloDatabaseOwnershipTests.AssertFiles(before, observer.Capture());
            }
            await transaction.RollbackAsync(token).ConfigureAwait(false);
            // Keep the client open after ending the transaction. Its owner still has a usable handle.
            Assert.AreEqual(recovery, File.Exists(replacement));
            if (recovery) CollectionAssert.AreEqual(sealedImage, observer.Capture()[replacement]);
            var idle = observer.Capture();
            var busy = await Assert.ThrowsExactlyAsync<IOException>(AttemptAsync).ConfigureAwait(false);
            StringAssert.Contains(busy.Message, "busy Silo catalog", StringComparison.Ordinal);
            SiloDatabaseOwnershipTests.AssertFiles(idle, observer.Capture());
            Assert.AreEqual(identity, SiloFiles.Identity(target));
            Assert.AreEqual(committed, await ReadPublicationAsync(live, null, token).ConfigureAwait(false));
        }

        Assert.AreEqual(recovery, File.Exists(replacement));
        if (recovery) CollectionAssert.AreEqual(sealedImage, await File.ReadAllBytesAsync(replacement, token).ConfigureAwait(false));
        await AttemptAsync().ConfigureAwait(false);
        Assert.AreNotEqual(identity, SiloFiles.Identity(target));
        Assert.IsFalse(File.Exists(replacement));
        await silo.RestartAsync().ConfigureAwait(false);
        using var reopened = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        Assert.AreEqual(committed, await ReadPublicationAsync(reopened, null, token).ConfigureAwait(false));
        return;

        async Task AttemptAsync()
        {
            if (recovery)
                await SiloCatalogFiles.RecoverAsync(target, SiloCatalogIndex.Format, metadata, token).ConfigureAwait(false);
            else
                await silo.RebuildAsync(options).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task InitializationConsumesTheSealedReplacementBeforeOpeningTheCatalog()
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, 1)).ConfigureAwait(false);
        var target = silo.Index.Path;
        var replacement = SiloCatalogFiles.Replacement(target);
        await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        File.Copy(target, replacement);
        var sealedIdentity = SiloFiles.Identity(replacement);
        Assert.IsNotNull(sealedIdentity);
        Assert.AreNotEqual(SiloFiles.Identity(target), sealedIdentity);
        await silo.Index.InitializeAsync(token).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(replacement));
        Assert.AreEqual(sealedIdentity, SiloFiles.Identity(target));
        using var read = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        Assert.IsNotNull(await ReadPublicationAsync(read, null, token).ConfigureAwait(false));
    }

    [TestMethod]
    [DataRow(SiloCatalogFiles.ReplacementSuffix)]
    [DataRow(SiloCatalogFiles.RetiredSuffix)]
    [DataRow(SiloCatalogFiles.BuildingSuffix)]
    public async Task RecoveryAlsoProtectsAnOpenCompanion(string suffix)
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        await silo.PublishAsync(SiloDrafts.Capture(silo.Payloads, 1)).ConfigureAwait(false);
        var target = silo.Index.Path;
        var companion = target + suffix;
        await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        if (suffix == SiloCatalogFiles.RetiredSuffix) File.Move(target, companion);
        else File.Copy(target, companion);
        var identity = SiloFiles.Identity(companion)!.Value;
        string? committed;
        using (var observer = new SiloLiveFileObserver(silo.RootPath))
        using (var client = await SiloSqlite.OpenAsync(companion, token).ConfigureAwait(false))
        using (var writer = SiloSqlite.BeginImmediate(client))
        {
            committed = await ReadPublicationAsync(client, writer, token).ConfigureAwait(false);
            Assert.IsNotNull(committed);
            var locks = LockCount(identity.Inode);
            Assert.IsGreaterThan(0, locks);
            var files = observer.Capture();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var error = await Assert.ThrowsExactlyAsync<IOException>(RecoverAsync).ConfigureAwait(false);
                StringAssert.Contains(error.Message, "busy Silo catalog", StringComparison.Ordinal);
                Assert.AreEqual(locks, LockCount(identity.Inode));
                Assert.AreEqual(identity, SiloFiles.Identity(companion));
                Assert.AreEqual(committed, await ReadPublicationAsync(client, writer, token).ConfigureAwait(false));
                SiloDatabaseOwnershipTests.AssertFiles(files, observer.Capture());
            }
        }
        await RecoverAsync().ConfigureAwait(false);
        Assert.IsFalse(File.Exists(companion));
        if (suffix != SiloCatalogFiles.BuildingSuffix) Assert.AreEqual(identity, SiloFiles.Identity(target));
        using var read = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        Assert.AreEqual(committed, await ReadPublicationAsync(read, null, token).ConfigureAwait(false));

        Task RecoverAsync() => SiloCatalogFiles.RecoverAsync(target, SiloCatalogIndex.Format,
            SiloPublicationState.BindingMetadata(silo.Binding), token).AsTask();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PreflightAndOtherOwnersKeepTheExistingLock(bool wal)
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var target = silo.Index.Path;
        var metadata = SiloPublicationState.BindingMetadata(silo.Binding);
        if (!wal) await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        using var second = new SiloCatalogIndex(target, silo.Binding, silo.Clock);
        using var live = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        using var transaction = SiloSqlite.BeginImmediate(live);
        var inode = SiloFiles.Identity(target)!.Value.Inode;
        var locks = LockCount(inode);
        Assert.IsGreaterThan(0, locks);
        var cursor = await second.ReadCursorAsync(token).ConfigureAwait(false);
        Assert.IsNotNull(cursor.Position);
        Assert.AreEqual(locks, LockCount(inode));
        await SiloSqlite.CheckBeforeOpenAsync(target, SiloCatalogIndex.Format, metadata, token).ConfigureAwait(false);
        Assert.AreEqual(locks, LockCount(inode));
        await SiloCatalogFiles.PreflightAsync(target, SiloCatalogIndex.Format, metadata, token).ConfigureAwait(false);
        Assert.AreEqual(locks, LockCount(inode));
        await Assert.ThrowsExactlyAsync<IOException>(() => SiloSqlite.InspectAsync(target, SiloCatalogIndex.Format, metadata,
            silo.RootPath, token, inspectCopy: static (_, _) => throw new AssertFailedException("A live file was copied.")).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual(locks, LockCount(inode));
        var other = new SiloStorageBinding("wrong-instance", silo.Binding.StoreId, silo.Binding.Bucket);
        using var stale = new SiloCatalogIndex(target, other, silo.Clock);
        await Assert.ThrowsExactlyAsync<SiloConflictException>(() => stale.InitializeAsync(token).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(locks, LockCount(inode));
        Assert.AreEqual(cursor, await second.ReadCursorAsync(token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task AnAliasCannotBypassAnOpeningOrActiveClient()
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var target = silo.Index.Path;
        var links = Directory.CreateTempSubdirectory();
        try
        {
            var alias = Directory.CreateSymbolicLink(Path.Combine(links.FullName, "alias"), silo.RootPath);
            var other = Path.Combine(alias.FullName, Path.GetFileName(target));
            Assert.AreEqual(SiloFiles.Identity(target), SiloFiles.Identity(other));
            // Before the native open there is no POSIX lock yet. The reservation must already protect both names.
            using (var opening = await SiloFileLease.ConnectAsync(target, token).ConfigureAwait(false))
            {
                Assert.ThrowsExactly<IOException>(() => SiloFileLease.Replace(other).Dispose());
                using var refused = SiloFileLease.TryInspect(other);
                Assert.IsNull(refused);
            }
            using (var client = await SiloSqlite.OpenAsync(other, token).ConfigureAwait(false))
            using (var writer = SiloSqlite.BeginImmediate(client))
            {
                var inode = SiloFiles.Identity(target)!.Value.Inode;
                var locks = LockCount(inode);
                Assert.IsGreaterThan(0, locks);
                await Assert.ThrowsExactlyAsync<IOException>(() => silo.RebuildAsync()).ConfigureAwait(false);
                Assert.IsNotNull((await silo.Index.ReadCursorAsync(token).ConfigureAwait(false)).Position);
                Assert.AreEqual(locks, LockCount(inode));
                await Assert.ThrowsExactlyAsync<IOException>(() => silo.RebuildAsync()).ConfigureAwait(false);
                Assert.AreEqual(locks, LockCount(inode));
            }
            using (var reserved = SiloFileLease.Replace(target))
            {
                await Assert.ThrowsExactlyAsync<IOException>(() => SiloSqlite.OpenAsync(other, token).AsTask()).ConfigureAwait(false);
            }
            await silo.RebuildAsync().ConfigureAwait(false);
        }
        finally
        {
            links.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task CancellationOrAnOpenFailureDoesNotLeakALease()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        using (var inspection = SiloFileLease.TryInspect(path))
        {
            Assert.IsNotNull(inspection);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = SiloSqlite.OpenAsync(path, cancelled.Token).AsTask();
            Assert.IsFalse(pending.IsCompleted);
            await cancelled.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
            Assert.ThrowsExactly<IOException>(() => SiloFileLease.Replace(path).Dispose());
        }
        var absent = Path.Combine(silo.RootPath, "absent.db");
        await Assert.ThrowsExactlyAsync<SqliteException>(
            () => SiloSqlite.OpenAsync(absent, SqliteOpenMode.ReadWrite, token).AsTask()).ConfigureAwait(false);
        using var exclusive = SiloFileLease.Replace(absent);
        using var connection = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false);
        await connection.CloseAsync().ConfigureAwait(false);
        await connection.OpenAsync(token).ConfigureAwait(false);
        Assert.ThrowsExactly<IOException>(() => SiloFileLease.Replace(path).Dispose());
        await connection.DisposeAsync().ConfigureAwait(false);
        await silo.RebuildAsync().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task LastCloseCannotTurnALiveInspectionIntoAnImmutableRead()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        using var second = new SiloCatalogIndex(path, silo.Binding, silo.Clock);
        var cursor = await second.ReadCursorAsync(token).ConfigureAwait(false);
        Assert.IsNotNull(cursor.Position);
        using var first = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        Assert.AreEqual(cursor, await second.ReadCursorAsync(token).ConfigureAwait(false));

        // Pause at the boundary between recording the companions and opening the SQLite snapshot.
        using (var inspection = SiloFileLease.BeginInspection(path, path + "-wal", path + "-journal", out var files))
        {
            Assert.IsTrue(File.Exists(path + "-wal"));
            Assert.IsTrue(File.Exists(path + "-shm"));
            await first.DisposeAsync().ConfigureAwait(false);
            Assert.IsFalse(File.Exists(path + "-wal"));
            Assert.IsFalse(File.Exists(path + "-shm"));
            Assert.ThrowsExactly<IOException>(files.RequireUnchanged);

            Assert.IsTrue(inspection.UsesSqlite);
            using var raw = SiloFileLease.TryInspect(path);
            Assert.IsNull(raw);
            Assert.ThrowsExactly<IOException>(() => SiloFileLease.Replace(path).Dispose());
            Assert.AreEqual(cursor, await second.ReadCursorAsync(token).ConfigureAwait(false));
        }
        Assert.AreEqual(cursor, await second.ReadCursorAsync(token).ConfigureAwait(false));
        using var idle = SiloFileLease.Replace(path);
    }

    [TestMethod]
    public async Task InvalidCompanionDuringCaptureReleasesTheReservation()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        var invalid = Directory.CreateDirectory(path + "-wal");
        await Assert.ThrowsExactlyAsync<IOException>(() => silo.Index.ReadCursorAsync(TestContext.CancellationToken).AsTask())
            .ConfigureAwait(false);
        Assert.IsTrue(Directory.Exists(invalid.FullName));
        using var idle = SiloFileLease.Replace(path);
    }

    [TestMethod]
    public async Task PrivateWalValidationKeepsTheSourceReservedDuringTheBindingCheck()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        await LeaveCommittedWalAsync(silo.Index, token).ConfigureAwait(false);
        var before = SiloDatabaseOwnershipTests.Capture(silo.RootPath);

        // Observe admission during binding validation on the copy, without a global hook or opening a descriptor.
        Task? waiting = null;
        var binding = SiloPublicationState.BindingMetadata(silo.Binding);
        var metadata = new Mock<IReadOnlyDictionary<string, string>>();
        metadata.Setup(values => values.GetEnumerator()).Returns(() =>
        {
            using var opener = SiloFileLease.TryConnect(path, out var pending);
            Assert.IsNull(opener);
            Assert.IsFalse(pending.IsCompleted);
            waiting = pending;
            return binding.GetEnumerator();
        });
        Assert.IsTrue(await SiloSqlite.InspectAsync(path, SiloCatalogIndex.Format, metadata.Object, silo.RootPath, token)
            .ConfigureAwait(false));
        Assert.IsNotNull(waiting);
        Assert.IsTrue(waiting.IsCompletedSuccessfully);
        SiloDatabaseOwnershipTests.AssertUnchanged(silo.RootPath, before);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CopyCallbacksCanReopenTheSourceButCannotHideAChangedFileSet(bool afterClose)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        var metadata = SiloPublicationState.BindingMetadata(silo.Binding);
        Assert.IsFalse(File.Exists(path + "-wal"));
        var reopened = false;

        async ValueTask ReopenAsync(CancellationToken ct)
        {
            await LeaveCommittedWalAsync(silo.Index, ct).ConfigureAwait(false);
            reopened = true;
        }

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => SiloSqlite.InspectAsync(
            path, SiloCatalogIndex.Format, metadata, silo.RootPath, token,
            inspect: afterClose ? null : (_, _, ct) => ReopenAsync(ct),
            inspectCopy: afterClose ? (_, ct) => ReopenAsync(ct) : null).AsTask()).ConfigureAwait(false);
        Assert.IsTrue(reopened);
        StringAssert.Contains(error.Message, "Silo database files changed during inspection", StringComparison.Ordinal);
        using var read = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        Assert.AreEqual(42L, await SiloSqlite.ScalarLongAsync(read, null,
            "SELECT evaluated_unix_ms FROM catalog_authority;", token).ConfigureAwait(false));
    }

    private static async ValueTask LeaveCommittedWalAsync(SiloCatalogIndex index, CancellationToken token)
    {
        using (var writer = await index.OpenConnectionAsync(token).ConfigureAwait(false))
        {
            SiloSqlite.SetCheckpointOnClose(writer, enabled: false);
            await SiloSqlite.ExecuteAsync(writer, null, "UPDATE catalog_authority SET evaluated_unix_ms = 42;", token)
                .ConfigureAwait(false);
        }
        Assert.IsGreaterThan(32L, new FileInfo(index.Path + "-wal").Length);
    }

    [TestMethod]
    public async Task ParallelOwnersCanReadWhileAnExistingWriterCommitsAndCloses()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        using var second = new SiloCatalogIndex(path, silo.Binding, silo.Clock);
        using var first = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        using var writer = SiloSqlite.BeginImmediate(first);
        await SiloSqlite.ExecuteAsync(first, writer, "UPDATE catalog_authority SET evaluated_unix_ms = 42;", token).ConfigureAwait(false);
        var readers = Enumerable.Range(0, 4).Select(i => Task.Run(
            async () => await (i % 2 == 0 ? silo.Index : second).OpenConnectionAsync(token).ConfigureAwait(false), token)).ToArray();
        var opened = await Task.WhenAll(readers).WaitAsync(token).ConfigureAwait(false);
        try
        {
            Assert.ThrowsExactly<IOException>(() => SiloFileLease.Replace(path).Dispose());
            await writer.CommitAsync(token).ConfigureAwait(false);
            await first.DisposeAsync().ConfigureAwait(false);
            foreach (var reader in opened)
            {
                Assert.AreEqual(42L, await SiloSqlite.ScalarLongAsync(reader, null,
                    "SELECT evaluated_unix_ms FROM catalog_authority;", token).ConfigureAwait(false));
                Assert.ThrowsExactly<IOException>(() => SiloFileLease.Replace(path).Dispose());
            }
        }
        finally
        {
            foreach (var reader in opened) await reader.DisposeAsync().ConfigureAwait(false);
        }
        await silo.RebuildAsync().ConfigureAwait(false);
    }

    private static Task<string?> ReadPublicationAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token) =>
        SiloSqlite.ScalarStringAsync(connection, transaction, """
            SELECT json_array(group_id,revision_id,manifest_sha256,state) FROM publications
            WHERE group_id=$group AND revision_id='r1' AND state='visible';
            """, token, ("$group", SiloDrafts.CaptureGroup(1))).AsTask();

    // Evidence only. The product never polls /proc to decide whether a file is safe.
    private static int LockCount(ulong inode)
    {
        var pid = FormattableString.Invariant($" {Environment.ProcessId} ");
        var file = FormattableString.Invariant($":{inode} ");
        return File.ReadLines("/proc/locks").Count(line => line.Contains(pid, StringComparison.Ordinal) &&
            line.Contains(file, StringComparison.Ordinal) && line.Contains(" POSIX ", StringComparison.Ordinal));
    }
}
