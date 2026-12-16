using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.Silo.S3;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloDatabaseOwnershipTests
{
    internal const string Foreign = "CREATE TABLE sqliteXforeign(value TEXT); INSERT INTO sqliteXforeign VALUES('original');";
    internal const string Ordinary = "CREATE TABLE application_data(value TEXT); INSERT INTO application_data VALUES('original');";
    private const string Drifted = "a drifted schema";
    private const string Unversioned = "unversioned schema objects";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("catalog", false)]
    [DataRow("catalog", true)]
    [DataRow("publication", false)]
    [DataRow("publication", true)]
    [DataRow("archive", false)]
    [DataRow("archive", true)]
    public async Task EachOwnerProtectsMainAndCommittedRowsThroughRestart(string owner, bool versioned)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        (string Suffix, bool Control)[] layouts =
        [
            ("", false), ("-shm", false), ("-wal", false), ("-journal", false), ("committed", false),
            ("live", true), ("live", false), ("writer", true), ("writer", false)
        ];
        var controls = new Dictionary<(bool, string), (byte Before, byte After)>();
        foreach (var (ordinary, (suffix, control)) in layouts.SelectMany(layout => new[] { (false, layout), (true, layout) }))
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var path = Path.Combine(directory.FullName, "owner.db");
                async Task StartAsync()
                {
                    if (owner == "archive")
                        await new SiloArchiveIndex(path, Archive(silo)).InitializeAsync(token).ConfigureAwait(false);
                    else if (owner == "publication")
                        await new SiloPublicationState(path, silo.Binding, silo.Clock).InitializeAsync(token).ConfigureAwait(false);
                    else
                    {
                        using var index = new SiloCatalogIndex(path, silo.Binding, silo.Clock);
                        await index.InitializeAsync(token).ConfigureAwait(false);
                    }
                }

                if (versioned) await StartAsync().ConfigureAwait(false);
                using var observer = new SiloLiveFileObserver(directory.FullName);
                using var db = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false);
                await SiloSqlite.ExecuteAsync(db, null, "PRAGMA journal_mode=WAL;", token).ConfigureAwait(false);
                await SiloSqlite.ExecuteAsync(db, null, ordinary ? Ordinary : Foreign, token).ConfigureAwait(false);
                await SiloSqlite.ExecuteAsync(db, null, "PRAGMA wal_checkpoint(TRUNCATE);", token).ConfigureAwait(false);
                var twoRows = suffix is "committed" or "live" or "writer";
                if (twoRows)
                    await SiloSqlite.ExecuteAsync(db, null, ordinary ? "INSERT INTO application_data VALUES('wal');" :
                        "INSERT INTO sqliteXforeign VALUES('wal');", token).ConfigureAwait(false);
                if (suffix == "committed")
                {
                    var snapshot = observer.Capture();
                    var main = snapshot[path];
                    var wal = snapshot[path + "-wal"];
                    await db.CloseAsync().ConfigureAwait(false);
                    await File.WriteAllBytesAsync(path, main, token).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(path + "-wal", wal, token).ConfigureAwait(false);
                }
                else if (!twoRows)
                {
                    await db.CloseAsync().ConfigureAwait(false);
                    if (suffix.Length > 0)
                        await File.WriteAllBytesAsync(path + suffix, suffix == "-shm" ? "stray"u8.ToArray() : [], token).ConfigureAwait(false);
                }

                using var pending = suffix == "writer" ? SiloSqlite.BeginImmediate(db) : null;
                var live = suffix is "writer" or "live";
                var files = live ? observer.Capture() : Capture(directory.FullName);
                if (control)
                {
                    // A normal SQLite reader of this one-frame WAL can advance read-mark[1].
                    // Measure it on an independent matching fixture. Never discount other bytes.
                    using (var read = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = path,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false
                    }.ToString()))
                    {
                        await read.OpenAsync(token).ConfigureAwait(false);
                        _ = await SiloSqlite.ScalarLongAsync(read, null, "SELECT count(*) FROM sqlite_schema;", token).ConfigureAwait(false);
                    }
                    var afterRead = observer.Capture();
                    var mark = (Before: files[path + "-shm"][104], After: afterRead[path + "-shm"][104]);
                    Assert.IsTrue(mark.Before == mark.After || mark == (0, 1));
                    controls.Add((ordinary, suffix), mark);
                    AssertLiveRead(files, afterRead, mark, "SQLite control");
                    continue;
                }
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(StartAsync).ConfigureAwait(false);
                    Assert.AreEqual(versioned ? Drifted : Unversioned, error.Found, suffix);
                    StringAssert.Contains(error.Message, "fresh install required", StringComparison.Ordinal);
                    StringAssert.Contains(error.Message, "refused read-only and left unchanged", StringComparison.Ordinal);
                    var after = live ? observer.Capture() : Capture(directory.FullName);
                    if (live) AssertLiveRead(files, after, controls[(ordinary, suffix)], "Silo refusal");
                    else AssertFiles(files, after);
                    await AssertRowsAsync(path, ordinary, twoRows, token, observed: after).ConfigureAwait(false);
                }

                void AssertLiveRead(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after,
                    (byte Before, byte After) expected, string operation)
                {
                    var shm = path + "-shm";
                    var observed = (before[shm][104], after[shm][104]);
                    TestContext.WriteLine(FormattableString.Invariant(
                        $"{operation}, {owner}, versioned {versioned}, ordinary {ordinary}, {suffix}, SHM[104] {observed.Item1} -> {observed.Item2}"));
                    Assert.AreEqual(expected, observed);
                    var expectedFiles = new Dictionary<string, byte[]>(before, StringComparer.Ordinal) { [shm] = [.. before[shm]] };
                    expectedFiles[shm][104] = expected.After;
                    AssertFiles(expectedFiles, after);
                }
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    [TestMethod]
    [DataRow("CREATE VIEW sqliteXalias AS SELECT * FROM silo_meta;")]
    [DataRow("CREATE INDEX SqliteXextra ON silo_meta(value);")]
    [DataRow("CREATE TRIGGER sqliteXtrigger BEFORE DELETE ON silo_meta BEGIN SELECT 1; END;")]
    [DataRow("DROP INDEX roles_disposition;")]
    [DataRow("DROP TRIGGER catalog_cursor_forward;")]
    [DataRow("CREATE TABLE sqliteXstat1(tbl,idx,stat);")]
    public async Task EveryDefinitionCountsOnCachedAndFreshOpens(string sql)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        await ExecuteAsync(silo.Index.Path, sql, token).ConfigureAwait(false);
        var files = Capture(silo.RootPath);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.Index.ReadCursorAsync(token).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.Index.InitializeAsync(token).AsTask()).ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, files);
    }

    [TestMethod]
    public async Task SupportedIndexesTriggersAndEngineTablesSurviveReopen()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var archive = new SiloArchiveIndex(Path.Combine(silo.RootPath, "archive.db"), Archive(silo));
        await archive.InitializeAsync(token).ConfigureAwait(false);
        await archive.SavePrefixAsync(new(2, 1), new string('a', 64), token).ConfigureAwait(false);
        foreach (var path in new[] { silo.Index.Path, silo.State.Path, Path.Combine(silo.RootPath, "archive.db") })
            await ExecuteAsync(path, "CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT); DROP TABLE t; ANALYZE;", token)
                .ConfigureAwait(false);
        await silo.RestartAsync().ConfigureAwait(false);
        await archive.InitializeAsync(token).ConfigureAwait(false);
        Assert.AreEqual(new SiloJournalPosition(2, 1), (await archive.ReadPrefixAsync(token).ConfigureAwait(false)).Position);
        Assert.AreEqual((await silo.State.ReadHeadAsync(token).ConfigureAwait(false)).Position,
            (await silo.Index.ReadCursorAsync(token).ConfigureAwait(false)).Position);
    }

    [TestMethod]
    [DataRow("rebuild")]
    [DataRow("prefix")]
    [DataRow("replacement")]
    [DataRow("retired")]
    [DataRow("retired-with-replacement")]
    [DataRow("building")]
    [DataRow("mixed-replacement")]
    public async Task MatchingVersionAndBindingNeverAuthorizeRemovalOfForeignRows(string action)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync(install: action == "prefix").ConfigureAwait(false);
        var target = silo.Index.Path;
        var replacement = SiloCatalogFiles.Replacement(target);
        var retired = SiloCatalogFiles.Retired(target);
        await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        if (action is "replacement" or "mixed-replacement" or "retired-with-replacement") File.Copy(target, replacement);
        if (action is "retired" or "retired-with-replacement") File.Move(target, retired);
        if (action == "building") File.Copy(target, SiloCatalogFiles.Building(target));
        var source = action switch
        {
            "building" => SiloCatalogFiles.Building(target),
            "mixed-replacement" => replacement,
            "retired" or "retired-with-replacement" => retired,
            _ => target
        };
        await ExecuteAsync(source, Foreign, token).ConfigureAwait(false);
        var writer = await silo.WriterEvidenceAsync().ConfigureAwait(false);
        var files = Capture(silo.RootPath);
        var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.RebuildAsync(
            new(silo.Local, Writer: action == "prefix" ? writer : SiloWriterEvidence.Empty, RequireVerifiedPrefix: action == "prefix")))
            .ConfigureAwait(false);
        Assert.AreEqual(Drifted, error.Found);
        AssertUnchanged(silo.RootPath, files);
        using var fresh = new SiloCatalogIndex(target, silo.Binding, silo.Clock);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => fresh.InitializeAsync(token).AsTask()).ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, files);
        await AssertRowsAsync(source, false, false, token).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("live")]
    [DataRow("retired")]
    [DataRow("duplicates")]
    [DataRow("live-with-replacement")]
    [DataRow("retired-with-replacement")]
    [DataRow("valid")]
    public async Task InterruptedRetirementProvesTheCommittedWalBeforeMovingAnything(string layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var target = silo.Index.Path;
        var retired = SiloCatalogFiles.Retired(target);
        await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        if (layout.EndsWith("-with-replacement", StringComparison.Ordinal))
            File.Copy(target, SiloCatalogFiles.Replacement(target));

        byte[] main;
        byte[] wal;
        using (var db = await SiloSqlite.OpenAsync(target, token).ConfigureAwait(false))
        {
            await SiloSqlite.ExecuteAsync(db, null, "PRAGMA journal_mode=WAL;", token).ConfigureAwait(false);
            await SiloSqlite.ExecuteAsync(db, null, "PRAGMA wal_checkpoint(TRUNCATE);", token).ConfigureAwait(false);
            main = await File.ReadAllBytesAsync(target, token).ConfigureAwait(false);
            await SiloSqlite.ExecuteAsync(db, null, layout == "valid"
                ? "UPDATE catalog_authority SET evaluated_unix_ms = 42;"
                : Foreign, token).ConfigureAwait(false);
            wal = await File.ReadAllBytesAsync(target + "-wal", token).ConfigureAwait(false);
            CollectionAssert.AreEqual(main, await File.ReadAllBytesAsync(target, token).ConfigureAwait(false),
                "The change must be in the WAL alone.");
        }
        File.Delete(target);
        await File.WriteAllBytesAsync(retired, main, token).ConfigureAwait(false);
        if (!layout.StartsWith("retired", StringComparison.Ordinal))
            await File.WriteAllBytesAsync(target + "-wal", wal, token).ConfigureAwait(false);
        if (layout.StartsWith("retired", StringComparison.Ordinal) || layout == "duplicates")
            await File.WriteAllBytesAsync(retired + "-wal", wal, token).ConfigureAwait(false);
        if (layout == "valid")
        {
            await silo.Index.InitializeAsync(token).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(retired));
            using var opened = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
            Assert.AreEqual(42L, await SiloSqlite.ScalarLongAsync(opened, null,
                "SELECT evaluated_unix_ms FROM catalog_authority;", token).ConfigureAwait(false));
            return;
        }

        var files = Capture(silo.RootPath);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(
                () => silo.Index.InitializeAsync(token).AsTask()).ConfigureAwait(false);
            Assert.AreEqual(layout == "duplicates" ? "ambiguous catalog recovery files" : Drifted, error.Found);
            AssertUnchanged(silo.RootPath, files);
        }
        await AssertRowsAsync(retired, false, false, token, File.Exists(retired + "-wal") ? retired + "-wal" : target + "-wal")
            .ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("-wal")]
    [DataRow("-journal")]
    [DataRow("-shm")]
    [DataRow(".replacement-wal")]
    [DataRow(".retired-journal")]
    [DataRow(".building-wal")]
    public async Task AnOrphanCompanionCannotAuthorizeAnEmptyDatabase(string suffix)
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var target = silo.Index.Path;
        File.Delete(target);
        await File.WriteAllBytesAsync(target + suffix, "unresolved"u8.ToArray(), token).ConfigureAwait(false);
        var files = Capture(silo.RootPath);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.Index.InitializeAsync(token).AsTask())
            .ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.RebuildAsync()).ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, files);
    }

    [TestMethod]
    [DataRow(nameof(SiloFaultPoint.AfterReplacementReady))]
    [DataRow(nameof(SiloFaultPoint.AfterTargetRetired))]
    public async Task NoDestructiveContinuationWhenTheSetChangesAtASwapBoundary(string name)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var boundary = Enum.Parse<SiloFaultPoint>(name);
        var replacement = SiloCatalogFiles.Replacement(silo.Index.Path);
        var other = Path.Combine(silo.RootPath, "other.db");
        await ExecuteAsync(other, Foreign, TestContext.CancellationToken).ConfigureAwait(false);
        Dictionary<string, byte[]>? changed = null;
        var faults = new SiloTestFaults
        {
            OnHit = point =>
            {
                if (point != boundary) return;
                File.Move(other, replacement, overwrite: true);
                changed = Capture(silo.RootPath);
            }
        };
        await Assert.ThrowsExactlyAsync<IOException>(() => silo.RebuildAsync(faults: faults)).ConfigureAwait(false);
        Assert.IsNotNull(changed);
        AssertUnchanged(silo.RootPath, changed);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.RebuildAsync()).ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, changed);
        await AssertRowsAsync(replacement, false, false, TestContext.CancellationToken).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ExclusiveCatalogReplacementDoesNotRunOverAnActiveWriter()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var target = silo.Index.Path;
        using var live = await SiloSqlite.OpenAsync(target, TestContext.CancellationToken).ConfigureAwait(false);
        using var transaction = SiloSqlite.BeginImmediate(live);
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => silo.RebuildAsync()).ConfigureAwait(false);
        StringAssert.Contains(error.Message, "Silo database files are busy", StringComparison.Ordinal);
        Assert.IsFalse(File.Exists(SiloCatalogFiles.Building(target)));
        Assert.IsFalse(File.Exists(SiloCatalogFiles.Replacement(target)));
        Assert.IsFalse(File.Exists(SiloCatalogFiles.Retired(target)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DirectInspectionAndPreflightRefuseBeforeCallbacksEvenWithLiteralUriCharacters(bool versioned)
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var token = TestContext.CancellationToken;
        var path = Path.Combine(silo.RootPath, "catalog%2F%23?#.db");
        if (OperatingSystem.IsWindows()) path = Path.Combine(silo.RootPath, "catalog%2F%23.db");
        if (versioned) File.Copy(silo.Index.Path, path);
        await ExecuteAsync(path, Foreign, token).ConfigureAwait(false);
        var before = Capture(silo.RootPath);
        var metadata = SiloPublicationState.BindingMetadata(silo.Binding);
        var preflight = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() =>
            SiloSqlite.CheckBeforeOpenAsync(path, SiloCatalogIndex.Format, metadata, token).AsTask()).ConfigureAwait(false);
        var inspection = await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() =>
            SiloSqlite.InspectAsync(path, SiloCatalogIndex.Format, metadata, silo.RootPath, token,
                inspect: static (_, _, _) => throw new AssertFailedException("Unexpected inspection callback."),
                inspectCopy: static (_, _) => throw new AssertFailedException("Unexpected copy callback.")).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(versioned ? Drifted : Unversioned, preflight.Found);
        Assert.AreEqual(preflight.Message, inspection.Message);
        AssertUnchanged(silo.RootPath, before);
    }

    [TestMethod]
    public async Task AnActiveConnectionCannotVouchForANewMainAtTheSameName()
    {
        if (!OperatingSystem.IsLinux()) return;
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var target = silo.Index.Path;
        var foreign = Path.Combine(silo.RootPath, "other.db");
        await ExecuteAsync(foreign, Foreign, token).ConfigureAwait(false);
        using var observer = new SiloLiveFileObserver(silo.RootPath);
        using var active = await silo.Index.OpenConnectionAsync(token).ConfigureAwait(false);
        var original = target + ".saved";
        File.Move(target, original);
        try
        {
            File.Move(foreign, target);
            var before = observer.Capture();
            await Assert.ThrowsExactlyAsync<IOException>(() => silo.Index.ReadCursorAsync(token).AsTask()).ConfigureAwait(false);
            AssertFiles(before, observer.Capture());
        }
        finally
        {
            if (File.Exists(target)) File.Move(target, foreign);
            File.Move(original, target);
        }
        await AssertRowsAsync(foreign, false, false, token).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task CancellationWhileInspectingASetDoesNotCleanScratchOrPublishTheReplacement()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var path = silo.Index.Path;
        await silo.Index.SealForReplacementAsync(token).ConfigureAwait(false);
        File.Copy(path, SiloCatalogFiles.Replacement(path));
        File.Copy(path, path + SiloCatalogFiles.InspectionInfix + Guid.NewGuid().ToString("N"));
        var builderScratch = SiloCatalogFiles.Building(path) + SiloCatalogFiles.InspectionInfix + Guid.NewGuid().ToString("N");
        File.Copy(path, builderScratch);
        await File.WriteAllBytesAsync(builderScratch + "-wal", [1, 2, 3], token).ConfigureAwait(false);
        var neighbor = builderScratch + "-wal.backup";
        File.Copy(builderScratch + "-wal", neighbor);
        var before = Capture(silo.RootPath);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => silo.Index.InitializeAsync(cancelled.Token).AsTask())
            .ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, before);

        var replacement = SiloCatalogFiles.Replacement(path);
        var savedReplacement = before[replacement];
        await ExecuteAsync(replacement, Foreign, token).ConfigureAwait(false);
        before = Capture(silo.RootPath);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.Index.InitializeAsync(token).AsTask()).ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, before);

        await File.WriteAllBytesAsync(replacement, savedReplacement, token).ConfigureAwait(false);
        await silo.Index.InitializeAsync(token).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(replacement));
        CollectionAssert.AreEqual(new[] { neighbor }, Directory.EnumerateFiles(silo.RootPath)
            .Where(file => file.Contains(SiloCatalogFiles.InspectionInfix, StringComparison.Ordinal)).ToArray());
        CollectionAssert.AreEqual(before[neighbor], await File.ReadAllBytesAsync(neighbor, token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task RetiredOperationEvidenceMustRemainASealedVerifiedWriter()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var root = silo.StateRoot.Root;
        var retired = root.Resolve("retired.db");
        File.Copy(silo.State.Path, retired);
        var clean = Capture(root.Path);
        using (var connection = await SiloArchiveTakeover.OpenRetiredAsync(root, silo.Binding, token).ConfigureAwait(false))
        {
            var expected = await silo.State.ReadHeadAsync(token).ConfigureAwait(false);
            Assert.AreEqual(expected, await SiloPublicationState.ReadHeadAsync(connection, null, token).ConfigureAwait(false));
        }
        AssertUnchanged(root.Path, clean);
        await ExecuteAsync(retired, Foreign, token).ConfigureAwait(false);
        var changed = Capture(root.Path);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(
            () => SiloArchiveTakeover.OpenRetiredAsync(root, silo.Binding, token).AsTask()).ConfigureAwait(false);
        AssertUnchanged(root.Path, changed);
    }

    [TestMethod]
    public async Task AReopenCannotRecreateAMissingStore()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        File.Delete(silo.Index.Path);
        File.Delete(silo.State.Path);
        var files = Capture(silo.RootPath);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.Index.ReadCursorAsync(TestContext.CancellationToken).AsTask())
            .ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<SiloFormatRefusedException>(() => silo.WriterEvidenceAsync()).ConfigureAwait(false);
        AssertUnchanged(silo.RootPath, files);
    }

    private static SiloArchiveMarker Archive(SiloHarness silo) =>
        new(SiloArchiveStore.MarkerFormat, "archive-test", "archive", silo.Binding.BindingId, SiloArchiveStore.RetentionPolicy);

    internal static Dictionary<string, byte[]> Capture(string directory) =>
        Directory.EnumerateFiles(directory).Where(path => Path.GetFileName(path) != SiloStateRoot.LockFileName)
            .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);

    internal static void AssertUnchanged(string directory, Dictionary<string, byte[]> before)
        => AssertFiles(before, Capture(directory));

    internal static void AssertFiles(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after)
    {
        CollectionAssert.AreEquivalent(before.Keys.ToArray(), after.Keys.ToArray());
        foreach (var (name, bytes) in before)
            CollectionAssert.AreEqual(bytes, after[name], name);
    }

    internal static async Task AssertRowsAsync(string path, bool ordinary, bool twoRows, CancellationToken token,
        string? wal = null, Dictionary<string, byte[]>? observed = null)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var copy = Path.Combine(directory.FullName, "observer.db");
            wal ??= path + "-wal";
            if (observed is null)
            {
                File.Copy(path, copy);
                if (File.Exists(wal)) File.Copy(wal, copy + "-wal");
            }
            else
            {
                await File.WriteAllBytesAsync(copy, observed[path], token).ConfigureAwait(false);
                if (observed.TryGetValue(wal, out var bytes))
                    await File.WriteAllBytesAsync(copy + "-wal", bytes, token).ConfigureAwait(false);
            }
            using var db = await SiloSqlite.OpenAsync(copy, token).ConfigureAwait(false);
            var sql = await SiloSqlite.ScalarStringAsync(db, null,
                "SELECT sql FROM sqlite_schema WHERE name=$name;", token, ("$name", ordinary ? "application_data" : "sqliteXforeign"))
                .ConfigureAwait(false);
            Assert.AreEqual((ordinary ? Ordinary : Foreign).Split(';')[0], sql);
            var rows = await SiloSqlite.ScalarStringAsync(db, null, ordinary ?
                "SELECT json_group_array(value ORDER BY rowid) FROM application_data;" :
                "SELECT json_group_array(value ORDER BY rowid) FROM sqliteXforeign;", token).ConfigureAwait(false);
            Assert.AreEqual(twoRows ? "[\"original\",\"wal\"]" : "[\"original\"]", rows);
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static async Task ExecuteAsync(string path, string sql, CancellationToken token)
    {
        using var db = await SiloSqlite.OpenAsync(path, token).ConfigureAwait(false);
        await SiloSqlite.ExecuteAsync(db, null, sql, token).ConfigureAwait(false);
    }
}
