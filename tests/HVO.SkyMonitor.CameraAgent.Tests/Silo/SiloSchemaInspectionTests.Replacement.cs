using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

public sealed partial class SiloSchemaInspectionTests
{
    private static readonly SiloStorageBinding CatalogBinding = new("instance-0001", "local-silo", "instance-bucket");

    [TestMethod]
    [DataRow("sqliteXforeign", "")]
    [DataRow("sqliteXforeign", "-shm")]
    [DataRow("sqliteXforeign", "-wal")]
    [DataRow("application_data", "")]
    [DataRow("application_data", "-shm")]
    [DataRow("application_data", "-wal")]
    public Task RebuildOfUnversionedCatalogPreservesForeignRows(string table, string sidecar) =>
        CheckReplacementAsync(table, sidecar, recovering: false);

    [TestMethod]
    [DataRow("sqliteXforeign", "")]
    [DataRow("sqliteXforeign", "-shm")]
    [DataRow("sqliteXforeign", "-wal")]
    [DataRow("application_data", "")]
    [DataRow("application_data", "-shm")]
    [DataRow("application_data", "-wal")]
    public Task RecoveryOfPendingReplacementPreservesForeignRows(string table, string sidecar) =>
        CheckReplacementAsync(table, sidecar, recovering: true);

    private static async Task CheckReplacementAsync(string table, string sidecar, bool recovering)
    {
        var scratch = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("catalog-replacement");
        try
        {
            var token = CancellationToken.None;
            var foreign = table == "sqliteXforeign" ? WildcardTable : ApplicationWithRow;
            var input = await CreateInputAsync(scratch, foreign, sidecar).ConfigureAwait(false);
            var reference = await InterruptEmptyRebuildAsync(scratch).ConfigureAwait(false);
            var directory = Path.Combine(scratch, "target");
            using (var root = SiloStateRoot.Acquire(directory))
            {
                var target = root.IndexDatabasePath;
                if (recovering)
                    input[".replacement"] = reference.Sealed;
                await WriteInputAsync(target, input).ConfigureAwait(false);
                var inspect = () => SiloSqlite.InspectAsync(target, Format, SiloPublicationState.BindingMetadata(CatalogBinding),
                    directory, token).AsTask();
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await AssertRefusedAsync(inspect, Unversioned).ConfigureAwait(false);
                    AssertFiles(target, input);
                    if (recovering)
                        await AssertRefusedAsync(() => RecoverAsync(target), Unversioned).ConfigureAwait(false);
                    else
                    {
                        var faults = new SiloTestFaults { OnHit = point => Assert.Fail($"Unexpected swap boundary {point}.") };
                        await AssertRefusedAsync(() => RebuildAsync(root, faults), Unversioned).ConfigureAwait(false);
                    }
                    AssertFiles(target, input);
                    await AssertOriginalAsync(scratch, foreign, input).ConfigureAwait(false);
                }
            }

            using var restart = SiloStateRoot.Acquire(directory);
            await AssertRefusedAsync(() => InitializeAsync(restart.IndexDatabasePath), Unversioned).ConfigureAwait(false);
            AssertFiles(restart.IndexDatabasePath, input);
            await AssertOriginalAsync(scratch, foreign, input).ConfigureAwait(false);
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [TestMethod]
    [DataRow("sqliteXforeign", false)]
    [DataRow("sqliteXforeign", true)]
    [DataRow("application_data", false)]
    [DataRow("application_data", true)]
    public async Task RecoveryChecksTheRetiredMainWithItsStillLiveWal(string table, bool hasReplacement)
    {
        var scratch = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("catalog-retired");
        try
        {
            var source = await CreateInputAsync(scratch, table == "sqliteXforeign" ? WildcardTable : ApplicationWithRow, "-wal")
                .ConfigureAwait(false);
            var input = new Dictionary<string, byte[]> { [".retired"] = source[""], ["-wal"] = source["-wal"] };
            var reference = await InterruptEmptyRebuildAsync(scratch).ConfigureAwait(false);
            if (hasReplacement)
                input[".replacement"] = reference.Sealed;

            // Both the table and its row are exclusively in the WAL at the other name.
            await CheckRecoveryControlAsync(scratch, input, reference, RecoveryOutcome.ForeignTable).ConfigureAwait(false);
            await AssertOriginalAsync(scratch, table == "sqliteXforeign" ? WildcardTable : ApplicationWithRow, source).ConfigureAwait(false);
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [TestMethod]
    [DataRow("replacement")]
    [DataRow("retired")]
    [DataRow("empty")]
    [DataRow("other-binding")]
    public async Task RecoveryDistinguishesBoundCatalogsFromInvalidReplacements(string kind)
    {
        var scratch = FileSystemTestPaths.CreatePhysicalTemporaryDirectory("catalog-controls");
        try
        {
            var reference = await InterruptEmptyRebuildAsync(scratch).ConfigureAwait(false);
            var input = new Dictionary<string, byte[]>();
            var expected = RecoveryOutcome.Installed;
            if (kind == "retired")
                input[".retired"] = reference.Sealed;
            else
            {
                input[""] = reference.Opened;
                input[".replacement"] = reference.Sealed;
                if (kind == "empty")
                {
                    input[".replacement"] = [];
                    expected = RecoveryOutcome.UnprovenReplacement;
                }
                else if (kind == "other-binding")
                {
                    input[".replacement"] = await OtherBindingAsync(scratch).ConfigureAwait(false);
                    expected = RecoveryOutcome.OtherBinding;
                }
            }
            await CheckRecoveryControlAsync(scratch, input, reference, expected).ConfigureAwait(false);
            if (kind == "empty")
            {
                var retired = new Dictionary<string, byte[]> { [".retired"] = [] };
                await CheckRecoveryControlAsync(Path.Combine(scratch, "empty-retired"), retired, reference, RecoveryOutcome.UnprovenRetired)
                    .ConfigureAwait(false);
            }
            if (kind == "replacement")
            {
                // Observe both swap boundaries and the complete genesis result on a proven target.
                var directory = Path.Combine(scratch, "valid-rebuild");
                using (var root = SiloStateRoot.Acquire(directory))
                {
                    var valid = new Dictionary<string, byte[]> { [""] = reference.Opened };
                    await WriteInputAsync(root.IndexDatabasePath, valid).ConfigureAwait(false);
                    await ObserveRebuildAsync(root, valid, reference).ConfigureAwait(false);
                }
                await AssertRestartsAsync(directory, reference.Opened).ConfigureAwait(false);
            }
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    private enum RecoveryOutcome { Installed, ForeignTable, UnprovenRetired, UnprovenReplacement, OtherBinding }

    private static async Task CheckRecoveryControlAsync(string scratch, Dictionary<string, byte[]> input,
        (byte[] Sealed, byte[] Opened) reference, RecoveryOutcome expected)
    {
        var directory = Path.Combine(scratch, "target");
        using (var root = SiloStateRoot.Acquire(directory))
        {
            var target = root.IndexDatabasePath;
            await WriteInputAsync(target, input).ConfigureAwait(false);
            if (expected == RecoveryOutcome.Installed)
            {
                await RecoverAsync(target).ConfigureAwait(false);
                AssertOnlyCatalog(target, reference.Sealed);
            }
            else
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await AssertInvalidAsync(() => RecoverAsync(target)).ConfigureAwait(false);
                    AssertFiles(target, input);
                }
            }
        }
        if (expected == RecoveryOutcome.Installed)
            await AssertRestartsAsync(directory, reference.Opened).ConfigureAwait(false);
        else
        {
            using var restart = SiloStateRoot.Acquire(directory);
            await AssertInvalidAsync(() => InitializeAsync(restart.IndexDatabasePath)).ConfigureAwait(false);
            AssertFiles(restart.IndexDatabasePath, input);
        }

        async Task AssertInvalidAsync(Func<Task> operation)
        {
            if (expected == RecoveryOutcome.ForeignTable)
                await AssertRefusedAsync(operation, Unversioned).ConfigureAwait(false);
            else if (expected == RecoveryOutcome.OtherBinding)
            {
                var error = await Assert.ThrowsExactlyAsync<SiloConflictException>(operation).ConfigureAwait(false);
                Assert.AreEqual("silo.binding-mismatch", error.Code);
                Assert.AreEqual("Silo catalog index belongs to another instance or storage binding (instance_id); it was left unchanged.",
                    error.Message);
            }
            else
                await AssertUnprovenAsync(operation, expected == RecoveryOutcome.UnprovenRetired ? "retired copy" : "replacement")
                    .ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> OtherBindingAsync(string scratch)
    {
        var path = Path.Combine(scratch, "other.db");
        var binding = new SiloStorageBinding("instance-0002", CatalogBinding.StoreId, CatalogBinding.Bucket);
        using var index = new SiloCatalogIndex(path, binding, new SiloTestClock(DateTimeOffset.UnixEpoch));
        await index.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        await index.SealForReplacementAsync(CancellationToken.None).ConfigureAwait(false);
        return await File.ReadAllBytesAsync(path).ConfigureAwait(false);
    }

    private static async Task AssertUnprovenAsync(Func<Task> operation, string subject)
    {
        var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(operation).ConfigureAwait(false);
        Assert.AreEqual("an empty or unproven catalog", error.Found);
        Assert.AreEqual($"Silo catalog index {subject} has format 'an empty or unproven catalog', which this CameraAgent " +
            "does not support (supported: 'hvo.cameraagent.silo.catalog-index/1'). It was refused read-only and left unchanged.",
            error.Message);
    }

    private static async Task ObserveRebuildAsync(SiloStateRoot root, Dictionary<string, byte[]> input,
        (byte[] Sealed, byte[] Opened) reference)
    {
        var target = root.IndexDatabasePath;
        var ready = new Dictionary<string, byte[]>(input) { [".replacement"] = reference.Sealed };
        var retired = new Dictionary<string, byte[]> { [".replacement"] = reference.Sealed, [".retired"] = input[""] };
        if (input.TryGetValue("-wal", out var wal))
            retired[".retired-wal"] = wal;
        var observed = new List<SiloFaultPoint>();
        var faults = new SiloTestFaults
        {
            OnHit = point =>
            {
                observed.Add(point);
                AssertFiles(target, point == SiloFaultPoint.AfterReplacementReady ? ready : retired);
            }
        };
        var result = await RebuildAsync(root, faults).ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { SiloFaultPoint.AfterReplacementReady, SiloFaultPoint.AfterTargetRetired }, observed);
        Assert.AreEqual("genesis", result.StartKind);
        Assert.IsNull(result.Anchor);
        Assert.AreEqual("genesis", result.Authority.StartKind);
        Assert.IsNull(result.Authority.Start);
        Assert.IsNull(result.Authority.PrefixEnd);
        Assert.AreEqual("tail", result.Authority.EndReason);
        Assert.IsFalse(result.Authority.UnknownInterval);
        Assert.IsTrue(result.Authority.CompleteThroughPrefixEnd);
        Assert.IsEmpty(result.Authority.UnprovenPublications);
        AssertOnlyCatalog(target, reference.Opened);
    }

    private static Task<SiloRebuildResult> RebuildAsync(SiloStateRoot root, SiloTestFaults? faults = null)
    {
        var store = new SiloTestStore(CatalogBinding.StoreId, CatalogBinding.Bucket);
        var authority = new SiloTestAuthority();
        return SiloCatalog.RebuildAsync(root, CatalogBinding, new SiloStoreSet(store), authority, authority,
            new SiloTestClock(DateTimeOffset.UnixEpoch), new(store, Writer: SiloWriterEvidence.Empty),
            CancellationToken.None, faults).AsTask();
    }

    // Keep the original sealed bytes and both observers outside the directory under test.
    private static async Task<(byte[] Sealed, byte[] Opened)> InterruptEmptyRebuildAsync(string scratch)
    {
        using var control = SiloStateRoot.Acquire(Path.Combine(scratch, "control"));
        var faults = new SiloTestFaults { Armed = SiloFaultPoint.AfterReplacementReady };
        var crash = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RebuildAsync(control, faults)).ConfigureAwait(false);
        Assert.AreEqual("simulated crash at AfterReplacementReady", crash.Message);
        var bytes = await File.ReadAllBytesAsync(control.IndexDatabasePath + ".replacement").ConfigureAwait(false);
        AssertFiles(control.IndexDatabasePath, new Dictionary<string, byte[]> { [".replacement"] = bytes });
        var copy = Path.Combine(scratch, "expected.db");
        await File.WriteAllBytesAsync(copy, bytes).ConfigureAwait(false);
        await AssertEmptyCatalogAsync(copy, "delete").ConfigureAwait(false);
        await InitializeAsync(copy).ConfigureAwait(false);
        var opened = await File.ReadAllBytesAsync(copy).ConfigureAwait(false);
        CollectionAssert.AreNotEqual(bytes, opened);
        await AssertEmptyCatalogAsync(copy, "wal").ConfigureAwait(false);
        return (bytes, opened);
    }

    private static async Task AssertEmptyCatalogAsync(string path, string journalMode)
    {
        var token = CancellationToken.None;
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        await check.OpenAsync(token).ConfigureAwait(false);
        using var expected = new SqliteConnection("Data Source=:memory:");
        await expected.OpenAsync(token).ConfigureAwait(false);
        await SiloSqlite.ExecuteAsync(expected, null, SiloCatalogIndex.SchemaSql, token).ConfigureAwait(false);
        // Include all schema rows, even names that matched the former LIKE wildcard.
        await AssertSameSchemaAsync(expected, check).ConfigureAwait(false);
        await AssertBoundCatalogAsync(check, CatalogBinding, journalMode).ConfigureAwait(false);
        Assert.AreEqual(0L, await SiloSqlite.ScalarLongAsync(check, null,
            "SELECT (SELECT count(*) FROM journal_records) + (SELECT count(*) FROM publications);", token).ConfigureAwait(false));
    }

    private static Task RecoverAsync(string target) => SiloCatalogFiles.RecoverAsync(target, Format,
        SiloPublicationState.BindingMetadata(CatalogBinding), CancellationToken.None).AsTask();

    private static async Task InitializeAsync(string target)
    {
        using var index = new SiloCatalogIndex(target, CatalogBinding, new SiloTestClock(DateTimeOffset.UnixEpoch));
        await index.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task AssertRestartsAsync(string directory, byte[] opened)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var restart = SiloStateRoot.Acquire(directory);
            await InitializeAsync(restart.IndexDatabasePath).ConfigureAwait(false);
            AssertOnlyCatalog(restart.IndexDatabasePath, opened);
        }
    }

    private static async Task WriteInputAsync(string target, Dictionary<string, byte[]> input)
    {
        foreach (var (suffix, bytes) in input)
            await File.WriteAllBytesAsync(target + suffix, bytes).ConfigureAwait(false);
        AssertFiles(target, input);
    }

    private static void AssertOnlyCatalog(string target, byte[] expected) =>
        AssertFiles(target, new Dictionary<string, byte[]> { [""] = expected });

    private static void AssertFiles(string target, Dictionary<string, byte[]> expected)
    {
        var directory = Path.GetDirectoryName(target)!;
        var spool = Path.Combine(directory, SiloStateRoot.SpoolDirectoryName);
        var names = expected.Keys.Select(suffix => target + suffix)
            .Append(Path.Combine(directory, SiloStateRoot.LockFileName)).Append(spool).ToArray();
        CollectionAssert.AreEquivalent(names, Directory.GetFileSystemEntries(directory));
        Assert.IsEmpty(Directory.GetFileSystemEntries(spool));
        foreach (var (suffix, bytes) in expected)
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(target + suffix), Path.GetFileName(target + suffix));
    }
}
