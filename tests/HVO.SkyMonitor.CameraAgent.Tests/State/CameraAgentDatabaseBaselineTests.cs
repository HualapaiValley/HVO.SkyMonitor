using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Sqlite;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.Data.Migrations;
using HVO.SkyMonitor.CameraAgent.Tests.Deployment;
using HVO.SkyMonitor.LocalFiles;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HVO.SkyMonitor.CameraAgent.Tests.State;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Deployment")]
[DoNotParallelize]
public sealed class CameraAgentDatabaseBaselineTests
{
    private const string InitialIdentityId = "20261128144428_InitialIdentity";
    private const string FutureIdentityId = "20261129000000_SyntheticForward";
    private const string RawJournal = "raw/journal/raw-ingress.db";
    private const string Identity = "identity/cameraagent_identity.db";
    private static readonly string[] DatabaseSuffixes = ["", "-wal", "-journal", "-shm"];

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("-wal")]
    [DataRow("-shm")]
    [DataRow("-journal")]
    public async Task CausalSatelliteJournalRefusesSidecarLinksOnBothInitialAndSubsequentOpens(string suffix)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        using var journal = new CausalSatelliteJournal(harness.RawRoot);
        await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var database = StoreDatabasePath(harness, "causalSatellite");
        var target = Path.Combine(harness.Root, "sidecar-target");
        const string contents = "outside database directory";
        await File.WriteAllTextAsync(target, contents).ConfigureAwait(false);
        File.CreateSymbolicLink(database + suffix, target);
        await Assert.ThrowsExactlyAsync<FileSystemFaultException>(() => harness.OpenStoreAsync("causalSatellite")).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<FileSystemFaultException>(() => journal.ReadNextAsync(DateTimeOffset.UnixEpoch, CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        Assert.AreEqual(contents, await File.ReadAllTextAsync(target).ConfigureAwait(false));
        Assert.AreEqual(target, new FileInfo(database + suffix).LinkTarget);
    }

    [TestMethod]
    [DataRow("localAutomations")]
    [DataRow("nightlyProducts")]
    [DataRow("orbitalElements")]
    [DataRow("spaceWeather")]
    [DataRow("calibrationFamilies")]
    [DataRow("timeLapses")]
    [DataRow("retainedIntegrity")]
    [DataRow("retainedValidation")]
    [DataRow("siloPublication")]
    [DataRow("siloCatalog")]
    [DataRow("siloArchive")]
    [DataRow("causalSatellite")]
    public async Task UnsupportedVersionInUncheckpointedWalIsRefusedWithoutCreatingSharedMemory(string store)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        var path = StoreDatabasePath(harness, store);
        var applicationId = ReadApplicationId(path);

        var snapshot = Directory.CreateTempSubdirectory();
        try
        {
            var copy = Path.Combine(snapshot.FullName, "crashed.db");
            using (var writer = Open(path))
            {
                Assert.AreEqual("wal", Scalar(writer, "PRAGMA journal_mode=WAL;"));
                _ = Scalar(writer, "PRAGMA wal_checkpoint(TRUNCATE);");
                WriteUnsupportedVersion(writer, store, 2, applicationId);
                File.Copy(path, copy);
                File.Copy(path + "-wal", copy + "-wal");
            }
            Assert.AreEqual(1, ReadHeaderVersion(copy), "The unsupported version must exist only in the committed WAL.");
            Assert.IsGreaterThan(0L, new FileInfo(copy + "-wal").Length);
            File.Copy(copy, path, overwrite: true);
            File.Copy(copy + "-wal", path + "-wal", overwrite: true);
        }
        finally { snapshot.Delete(recursive: true); }

        await AssertRecoveryFilesUntouchedAsync(path, "-wal", () => harness.OpenStoreAsync(store)).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("localAutomations", 0)]
    [DataRow("nightlyProducts", 0)]
    [DataRow("orbitalElements", 0)]
    [DataRow("spaceWeather", 0)]
    [DataRow("calibrationFamilies", 0)]
    [DataRow("timeLapses", 0)]
    [DataRow("retainedIntegrity", 0)]
    [DataRow("retainedValidation", 0)]
    [DataRow("retainedValidation", 2)]
    [DataRow("siloPublication", 0)]
    [DataRow("siloCatalog", 0)]
    [DataRow("siloArchive", 0)]
    [DataRow("causalSatellite", 0)]
    [DataRow("causalSatellite", 2)]
    public async Task UnsupportedVersionBehindHotRollbackJournalIsRefusedWithoutReplayingLiveFiles(string store, int version)
    {
        ArgumentNullException.ThrowIfNull(store);
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        var path = StoreDatabasePath(harness, store);
        var spilledVersion = store.StartsWith("silo", StringComparison.Ordinal) ? 0 : 1;
        MakeHotRollbackJournal(path, version, spilledVersion);

        var error = await AssertRecoveryFilesUntouchedAsync(path, "-journal", () => harness.OpenStoreAsync(store)).ConfigureAwait(false);
        if (store == "retainedValidation")
            StringAssert.Contains(error.Message, FormattableString.Invariant($"schema {version} "), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("siloPublication")]
    [DataRow("siloCatalog")]
    [DataRow("siloArchive")]
    public async Task CurrentSiloSchemaCanRecoverFromHotRollbackJournal(string store)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        var path = StoreDatabasePath(harness, store);
        MakeHotRollbackJournal(path, version: 1, spilledVersion: 0);

        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        Assert.IsFalse(File.Exists(path + "-journal"));
        Assert.AreEqual("1", CameraAgentStateStoreHarness.ReadSchema(path)["pragma:user_version"]);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(2, 1)]
    public async Task RetiredCatalogUsesTheJournalLeftBesideTheLiveName(int committed, int spilled)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        const string Store = "siloCatalog";
        await harness.OpenStoreAsync(Store).ConfigureAwait(false);
        var path = StoreDatabasePath(harness, Store);
        MakeHotRollbackJournal(path, committed, spilled);
        var retired = path + ".retired";
        File.Move(path, retired);
        if (committed == 1)
        {
            await harness.OpenStoreAsync(Store).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(retired));
            Assert.IsFalse(File.Exists(path + "-journal"));
            Assert.AreEqual("1", CameraAgentStateStoreHarness.ReadSchema(path)["pragma:user_version"]);
            return;
        }

        var directory = Path.GetDirectoryName(path)!;
        var original = Silo.SiloDatabaseOwnershipTests.Capture(directory);
        var error = await Assert.ThrowsExactlyAsync<Common.Silo.SiloFormatRefusedException>(
            () => harness.OpenStoreAsync(Store)).ConfigureAwait(false);
        StringAssert.Contains(error.Message, "user_version 2", StringComparison.Ordinal);
        Silo.SiloDatabaseOwnershipTests.AssertUnchanged(directory, original);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(2, false)]
    [DataRow(0, true)]
    [DataRow(2, true)]
    public async Task UnsupportedRetainedLedgerFailsClosedDuringDeploymentLocationStartup(int version, bool hotJournal)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var seed = new DeploymentLocationSeed("baseline", "operator-local-configuration", null, null, null,
            new ObservatoryLocation(35, -113, 0, "America/Phoenix"));
        using (var initial = harness.CreateLocationStore())
            _ = await initial.InitializeAsync(seed, CancellationToken.None).ConfigureAwait(false);

        var path = StoreDatabasePath(harness, "retainedIntegrity");
        if (hotJournal)
            MakeHotRollbackJournal(path, version, spilledVersion: 1);
        else
        {
            var applicationId = version == 0 ? 0 : ReadApplicationId(path);
            using var writer = Open(path);
            WriteUnsupportedVersion(writer, "retainedIntegrity", version, applicationId);
        }

        Func<ProtectedDeploymentLocationStore, ValueTask<DeploymentLocationSnapshot>>[] start =
        [
            store => store.LoadCurrentAsync(seed, false, static () => true, CancellationToken.None),
            store => store.InitializeAsync(seed, CancellationToken.None),
            store => store.ScrubCurrentAsync(seed, static () => true, CancellationToken.None),
            store => store.VerifyInstallationAsync(seed, CancellationToken.None)
        ];
        foreach (var operation in start)
        {
            var error = await AssertRecoveryFilesUntouchedAsync(path, hotJournal ? "-journal" : "", async () =>
            {
                using var store = harness.CreateLocationStore();
                _ = await operation(store).ConfigureAwait(false);
            }).ConfigureAwait(false);
            Assert.IsInstanceOfType<UnsupportedSqliteSchemaException>(error);
            StringAssert.Contains(error.Message, FormattableString.Invariant($"schema {version} "), StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetainedValidationStillRebuildsCorruptOrBaselineLayoutCaches(bool corrupt)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync("retainedValidation").ConfigureAwait(false);
        var path = StoreDatabasePath(harness, "retainedValidation");
        if (corrupt)
            await File.WriteAllTextAsync(path, "Not a SQLite database.").ConfigureAwait(false);
        else
        {
            using var database = Open(path);
            _ = Scalar(database, "DROP TABLE proofs;");
        }

        await harness.OpenStoreAsync("retainedValidation").ConfigureAwait(false);
        var schema = CameraAgentStateStoreHarness.ReadSchema(path);
        Assert.AreEqual("1", schema["pragma:user_version"]);
        Assert.IsTrue(schema.ContainsKey("table:proofs"));
    }

    [TestMethod]
    [DataRow("rawIngress", "silo_raw_admissions", 17)]
    [DataRow("siloPublication", "journal_head", 0)]
    [DataRow("siloCatalog", "catalog_authority", 0)]
    [DataRow("siloArchive", "archive_work", 0)]
    [DataRow("environmentalObservations", "environmental_observation_journal", 5)]
    [DataRow("timeLapses", "products", 1)]
    [DataRow("nightlyProducts", "nightly_window_products", 3)]
    [DataRow("localAutomations", "automation_script_stops", 4)]
    [DataRow("orbitalElements", "orbital_installation", 1)]
    [DataRow("spaceWeather", "swpc_products", 1)]
    [DataRow("calibrationFamilies", "calibration_families", 1)]
    [DataRow("retainedIntegrity", "metadata", 0)]
    [DataRow("retainedValidation", "proofs", 0)]
    [DataRow("processing", "processing_execution_manifest_counts", 12)]
    [DataRow("causalSatellite", "work", 0)]
    public async Task SqliteBaselineRefusesUnsupportedVersionsAndCanMigrateForward(
        string store, string requiredTable, int oldVersion)
    {
        var location = store == "processing" ? RawJournal :
            CameraAgentStateContractsLabelTests.Stores.Single(entry => entry.Store == store).Location;
        using var harness = CameraAgentStateStoreHarness.Create();
        if (store == "processing")
            await harness.OpenStoreAsync("rawIngress").ConfigureAwait(false);
        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        SqliteConnection.ClearAllPools();

        var path = harness.StorePath(location);
        var baselineSchema = CameraAgentStateStoreHarness.ReadSchema(path);
        Assert.IsTrue(baselineSchema.ContainsKey($"table:{requiredTable}"), store);
        Assert.AreEqual("1", baselineSchema["pragma:user_version"]);
        var applicationId = int.Parse(baselineSchema["pragma:application_id"], CultureInfo.InvariantCulture);
        Assert.IsGreaterThan(0, applicationId, store);
        if (store == "processing")
            Assert.AreEqual("1", baselineSchema["version:capture_processing_schema.version"]);

        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        SqliteConnection.ClearAllPools();
        CollectionAssert.AreEqual(baselineSchema.ToArray(), CameraAgentStateStoreHarness.ReadSchema(path).ToArray());

        using (var storage = Open(path))
            _ = Scalar(storage, "PRAGMA journal_mode=DELETE;");

        var checkpoint = $"{path}.baseline";
        File.Copy(path, checkpoint);
        using (var database = Open(path))
            WriteUnsupportedVersion(database, store, oldVersion, applicationId: 0);
        await AssertRefusedWithoutMutationAsync(harness, store, path).ConfigureAwait(false);
        if (store == "processing")
            await AssertRefusedWithoutMutationAsync(harness, "rawIngress", path).ConfigureAwait(false);
        File.Copy(checkpoint, path, overwrite: true);

        using (var database = Open(path))
            WriteUnsupportedVersion(database, store, 900, applicationId);
        await AssertRefusedWithoutMutationAsync(harness, store, path).ConfigureAwait(false);
        File.Copy(checkpoint, path, overwrite: true);

        var baselineRows = CameraAgentStateStoreHarness.Dump(path);
        using (var database = Open(path))
        {
            Assert.AreEqual("ok", Scalar(database, "PRAGMA integrity_check;"));
            Assert.AreEqual(0L, Scalar(database, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
            ApplySyntheticSqliteMigration(database, store, commit: false);
            Assert.AreEqual(baselineRows, CameraAgentStateStoreHarness.Dump(path), "An interrupted migration must roll back the DDL and version together.");
            ApplySyntheticSqliteMigration(database, store, commit: true);
            Assert.AreEqual(1L, Scalar(database, "SELECT version FROM future_schema_probe;"));
            Assert.AreEqual("ok", Scalar(database, "PRAGMA integrity_check;"));
            Assert.AreEqual(0L, Scalar(database, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
        }
        var upgraded = CameraAgentStateStoreHarness.Dump(path);
        var baselineLines = baselineRows.Split('\n').Where(line => !IsSchemaMarker(line)).ToArray();
        var upgradedLines = upgraded.Split('\n').Where(line =>
            !IsSchemaMarker(line) && !line.Contains("future_schema_probe", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEquivalent(baselineLines, upgradedLines, "The forward migration must preserve the existing schema and rows.");
        await AssertRefusedWithoutMutationAsync(harness, store, path).ConfigureAwait(false);

        File.Copy(checkpoint, path, overwrite: true);
        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        CollectionAssert.AreEqual(baselineSchema.ToArray(), CameraAgentStateStoreHarness.ReadSchema(path).ToArray());

        bool IsSchemaMarker(string line) => store == "processing"
            ? (line.Contains("capture_processing_schema", StringComparison.Ordinal) || line.Contains("CHECK(version = ", StringComparison.Ordinal))
            : line.StartsWith("PRAGMA user_version", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("space%20-at-100%")]
    [DataRow("percent%25%E2%98%83")]
    public async Task IdentityInspectsDatabaseInDirectoryWithLiteralPercent(string directoryName)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var directory = Directory.CreateDirectory(Path.Combine(harness.StateRoot, directoryName));
        var path = Path.Combine(directory.FullName, "identity.db");
        var context = harness.OpenIdentity(options => options.UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString()));
        await using var disposeContext = context.ConfigureAwait(false);
        await context.Database.MigrateAsync().ConfigureAwait(false);
        context.Users.Add(new ApplicationUser { Id = "baseline-user", UserName = "retained" });
        await context.SaveChangesAsync().ConfigureAwait(false);
        Assert.IsFalse(DatabaseSuffixes.Skip(1).Any(suffix => File.Exists(path + suffix)),
            "The fixture must take the immutable URI inspection path.");

        await CameraAgentIdentitySchema.InitializeAsync(context, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual("retained", (await context.Users.AsNoTracking().SingleAsync().ConfigureAwait(false)).UserName);
    }

    [TestMethod]
    [DataRow("space%20-at-100%")]
    [DataRow("percent%25%E2%98%83")]
    public void SqliteSchemaBaselineInspectsDatabaseInDirectoryWithLiteralPercent(string directoryName)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var directory = Directory.CreateDirectory(Path.Combine(harness.StateRoot, directoryName));
        var path = Path.Combine(directory.FullName, "baseline.db");
        using (var database = Open(path))
            _ = Scalar(database, "PRAGMA application_id = 42; PRAGMA user_version = 1;");
        Assert.IsFalse(DatabaseSuffixes.Skip(1).Any(suffix => File.Exists(path + suffix)),
            "The fixture must take the immutable URI inspection path.");

        Assert.IsFalse(SqliteSchemaBaseline.CheckBeforeOpen(path, "Test", version: 1, applicationId: 42, timeoutSeconds: 1));
    }

    [TestMethod]
    public async Task IdentityBaselineMatchesTheModelAndSupportsAnEfForwardMigration()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync("identity").ConfigureAwait(false);
        var path = harness.StorePath(Identity);
        var current = harness.OpenIdentity();
        await using (current.ConfigureAwait(false))
        {
            Assert.IsFalse(current.Database.HasPendingModelChanges());
            CollectionAssert.AreEqual(new[] { InitialIdentityId }, current.Database.GetMigrations().ToArray());
            CollectionAssert.AreEqual(new[] { InitialIdentityId }, (await current.Database.GetAppliedMigrationsAsync().ConfigureAwait(false)).ToArray());
            current.Users.Add(new ApplicationUser { Id = "baseline-user", UserName = "baseline" });
            await current.SaveChangesAsync().ConfigureAwait(false);
        }
        Assert.IsTrue(CameraAgentStateStoreHarness.ReadSchema(path).ContainsKey("table:AspNetUserPasskeys"));

        var future = harness.OpenIdentity(options => options.ReplaceService<IMigrationsAssembly, ForwardIdentityMigrations>());
        await using (future.ConfigureAwait(false))
        {
            await CameraAgentIdentitySchema.InitializeAsync(future, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { InitialIdentityId, FutureIdentityId }, (await future.Database.GetAppliedMigrationsAsync().ConfigureAwait(false)).ToArray());
            Assert.AreEqual("baseline", (await future.Users.SingleAsync().ConfigureAwait(false)).UserName);
            using (var version = Open(path))
                Assert.AreEqual(1L, Scalar(version, "SELECT version FROM future_schema_probe;"));
            await AssertRefusedWithoutMutationAsync(harness, "identity", path).ConfigureAwait(false);

            // The synthetic additive change has an exact EF downgrade. A real release must qualify its own rollback.
            await future.GetService<IMigrator>().MigrateAsync(InitialIdentityId).ConfigureAwait(false);
        }
        await harness.OpenStoreAsync("identity").ConfigureAwait(false);
        using var restored = Open(path);
        Assert.AreEqual("baseline", Scalar(restored, """SELECT "UserName" FROM "AspNetUsers";"""));
        Assert.AreEqual(0L, Scalar(restored, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'future_schema_probe';"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("20260827053715_InitialIdentity")]
    [DataRow("20990101000000_ForeignIdentity")]
    public async Task IdentityRefusesUnversionedLegacyAndUnknownDatabases(string migration)
    {
        ArgumentNullException.ThrowIfNull(migration);
        using var harness = CameraAgentStateStoreHarness.Create();
        var path = harness.StorePath(Identity);
        using (var database = Open(path))
        {
            using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE AspNetUsers(Id TEXT PRIMARY KEY); INSERT INTO AspNetUsers VALUES('retained-user');";
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            if (migration.Length != 0)
            {
                command.CommandText = """
                    CREATE TABLE "__EFMigrationsHistory"("MigrationId" TEXT PRIMARY KEY, "ProductVersion" TEXT);
                    INSERT INTO "__EFMigrationsHistory" VALUES ($migration, '10.0.0');
                    """;
                command.Parameters.AddWithValue("$migration", migration);
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
        await AssertRefusedWithoutMutationAsync(harness, "identity", path).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("MigrationId")]
    [DataRow("ProductVersion")]
    public async Task IdentityRefusesMalformedHistoryWithoutMutation(string remainingColumn)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var path = harness.StorePath(Identity);
        using (var database = Open(path))
        {
            _ = Scalar(database, remainingColumn == "MigrationId"
                ? """CREATE TABLE "__EFMigrationsHistory"("MigrationId" TEXT PRIMARY KEY);"""
                : """CREATE TABLE "__EFMigrationsHistory"("ProductVersion" TEXT NOT NULL);""");
        }

        var error = await AssertRefusedWithoutMutationAsync(harness, "identity", path).ConfigureAwait(false);
        Assert.IsInstanceOfType<InvalidDataException>(error);
        Assert.IsInstanceOfType<SqliteException>(error.InnerException);
        StringAssert.Contains(error.Message, "unsupported migration history", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task IdentityRefusesHotRollbackJournalWithoutReplayingLiveFiles()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var path = harness.StorePath(Identity);
        using (var database = Open(path))
            _ = Scalar(database, "CREATE TABLE AspNetUsers(Id TEXT PRIMARY KEY);");
        MakeHotRollbackJournal(path, version: 0, spilledVersion: 1);

        var error = await AssertRecoveryFilesUntouchedAsync(path, "-journal", () => harness.OpenStoreAsync("identity")).ConfigureAwait(false);
        Assert.IsInstanceOfType<InvalidDataException>(error);
        Assert.IsNull(error.InnerException, "Inspection should refuse the recovered schema.");
    }

    [TestMethod]
    public async Task CurrentIdentitySchemaCanRecoverFromHotRollbackJournal()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync("identity").ConfigureAwait(false);
        var path = harness.StorePath(Identity);
        var current = harness.OpenIdentity();
        await using (current.ConfigureAwait(false))
        {
            current.Users.Add(new ApplicationUser { Id = "baseline-user", UserName = "committed" });
            await current.SaveChangesAsync().ConfigureAwait(false);
        }
        MakeHotRollbackJournal(path, version: 0, spilledVersion: 1, uncommittedChanges: """
            UPDATE "__EFMigrationsHistory" SET "MigrationId" = '20990101000000_ForeignIdentity';
            UPDATE AspNetUsers SET UserName = 'uncommitted' WHERE Id = 'baseline-user';
            """);

        await harness.OpenStoreAsync("identity").ConfigureAwait(false);
        Assert.IsFalse(File.Exists(path + "-journal"));
        using var recovered = Open(path);
        Assert.AreEqual(InitialIdentityId, Scalar(recovered, "SELECT MigrationId FROM __EFMigrationsHistory;"));
        Assert.AreEqual("committed", Scalar(recovered, "SELECT UserName FROM AspNetUsers WHERE Id = 'baseline-user';"));
        Assert.AreEqual(0L, Scalar(recovered, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'rollback_probe';"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IdentityRefusesUnsupportedHistoryInWalWithoutUsingLiveSharedMemory(bool hasSharedMemory)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync("identity").ConfigureAwait(false);
        var path = harness.StorePath(Identity);
        var snapshot = Directory.CreateTempSubdirectory();
        try
        {
            var copy = Path.Combine(snapshot.FullName, "writer.db");
            File.Copy(path, copy);
            using var writer = Open(copy);
            Assert.AreEqual("wal", Scalar(writer, "PRAGMA journal_mode=WAL;"));
            _ = Scalar(writer, "PRAGMA wal_autocheckpoint=0;");
            _ = Scalar(writer, "UPDATE __EFMigrationsHistory SET MigrationId = '20990101000000_ForeignIdentity';");
            File.Copy(copy, path, overwrite: true);
            File.Copy(copy + "-wal", path + "-wal");
            if (hasSharedMemory)
                File.Copy(copy + "-shm", path + "-shm");
        }
        finally { snapshot.Delete(recursive: true); }

        var before = ReadDatabaseFingerprints(path);
        Assert.AreEqual(hasSharedMemory, File.Exists(path + "-shm"));
        InvalidDataException error;
        // An exclusive share makes any attempt to open the live shared-memory file for copying fail.
        using (hasSharedMemory ? File.Open(path + "-shm", FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => harness.OpenStoreAsync("identity")).ConfigureAwait(false);
        StringAssert.Contains(error.Message, "fresh install required", StringComparison.Ordinal);
        Assert.IsNull(error.InnerException, "Inspection should see the unsupported migration committed in the WAL.");
        CollectionAssert.AreEqual(before, ReadDatabaseFingerprints(path));
    }

    [TestMethod]
    public async Task IdentityRecoveryInspectionRequiresAClosedStartupConnection()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var context = harness.OpenIdentity();
        await using var disposeContext = context.ConfigureAwait(false);
        await context.Database.MigrateAsync().ConfigureAwait(false);
        await context.Database.OpenConnectionAsync().ConfigureAwait(false);
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        Assert.AreEqual("wal", Scalar(connection, "PRAGMA journal_mode=WAL;"));
        _ = Scalar(connection, "SELECT COUNT(*) FROM sqlite_schema;");
        Assert.IsTrue(File.Exists(harness.StorePath(Identity) + "-shm"));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => CameraAgentIdentitySchema.InitializeAsync(context, CancellationToken.None)).ConfigureAwait(false);

        StringAssert.Contains(error.Message, "closed startup connection", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task IdentityRefusesUnsupportedCheckpointedWalWithoutCreatingLiveSidecars()
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        await harness.OpenStoreAsync("identity").ConfigureAwait(false);
        var path = harness.StorePath(Identity);
        using (var database = Open(path))
        {
            Assert.AreEqual("wal", Scalar(database, "PRAGMA journal_mode=WAL;"));
            _ = Scalar(database, "UPDATE __EFMigrationsHistory SET MigrationId = '20990101000000_ForeignIdentity';");
        }
        var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        CollectionAssert.AreEqual(new byte[] { 2, 2 }, bytes[18..20], "The database must remain in WAL mode.");
        Assert.IsFalse(DatabaseSuffixes.Skip(1).Any(suffix => File.Exists(path + suffix)),
            "Closing the last writer must checkpoint the unsupported migration and remove all sidecars.");

        var error = await AssertRecoveryFilesUntouchedAsync(path, "", () => harness.OpenStoreAsync("identity")).ConfigureAwait(false);

        Assert.IsInstanceOfType<InvalidDataException>(error);
        Assert.IsNull(error.InnerException, "Inspection should read and reject the checkpointed migration history.");
        Assert.IsFalse(File.Exists(path + "-shm"), "Refusal must leave no live shared-memory sidecar.");
    }

    [TestMethod]
    [DataRow(false, SQLitePCL.raw.SQLITE_NOTADB)]
    [DataRow(true, SQLitePCL.raw.SQLITE_CORRUPT)]
    public async Task IdentityRefusesUnreadableDatabaseWithoutMutation(bool hasSqliteHeader, int sqliteErrorCode)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        var path = harness.StorePath(Identity);
        if (hasSqliteHeader)
        {
            using (var database = Open(path))
                _ = Scalar(database, "CREATE TABLE AspNetUsers(Id TEXT PRIMARY KEY);");
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            bytes[100] = 0; // Invalid b-tree page type after the intact 100-byte SQLite file header.
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        }
        else
        {
            await File.WriteAllTextAsync(path, "Not an SQLite database.").ConfigureAwait(false);
        }

        var error = await AssertRecoveryFilesUntouchedAsync(path, "", () => harness.OpenStoreAsync("identity")).ConfigureAwait(false);

        Assert.IsInstanceOfType<InvalidDataException>(error);
        Assert.IsInstanceOfType<SqliteException>(error.InnerException);
        Assert.AreEqual(sqliteErrorCode, ((SqliteException)error.InnerException).SqliteErrorCode);
        Assert.AreEqual("CameraAgent Identity database is corrupt or is not a SQLite database. Fresh install required.", error.Message);
    }

    [TestMethod]
    [DataRow("rawIngress", "DROP INDEX ix_raw_captures_gallery_time;")]
    [DataRow("transientRuntime", "DROP INDEX ix_transient_capture_work_backlog;")]
    [DataRow("environmentalObservations", "DROP TABLE environmental_location_held_polls;")]
    [DataRow("localAutomations", "DROP TABLE automation_script_stops;")]
    [DataRow("nightlyProducts", "DROP TABLE nightly_window_products;")]
    [DataRow("calibrationFamilies", "DROP TABLE calibration_families;")]
    public async Task CurrentSqliteSchemaDriftRequiresFreshInstall(string store, string drift)
    {
        using var harness = CameraAgentStateStoreHarness.Create();
        if (store == "transientRuntime")
            await harness.OpenStoreAsync("rawIngress").ConfigureAwait(false);
        await harness.OpenStoreAsync(store).ConfigureAwait(false);
        var path = StoreDatabasePath(harness, store == "transientRuntime" ? "rawIngress" : store);
        using (var database = Open(path))
        {
            _ = Scalar(database, drift);
            Assert.AreEqual(1L, Scalar(database, "PRAGMA user_version;"));
        }
        SqliteConnection.ClearAllPools();

        var error = await AssertRefusedWithoutMutationAsync(harness, store, path).ConfigureAwait(false);
        Assert.IsInstanceOfType<InvalidDataException>(error);
    }

    private static string StoreDatabasePath(CameraAgentStateStoreHarness harness, string store)
        => harness.StorePath(CameraAgentStateContractsLabelTests.Stores.Single(entry => entry.Store == store).Location);

    private static int ReadApplicationId(string path) => BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(path).AsSpan(68, 4));

    private static int ReadHeaderVersion(string path) => BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(path).AsSpan(60, 4));

    private static void MakeHotRollbackJournal(string path, int version, int spilledVersion, string? uncommittedChanges = null)
    {
        var applicationId = ReadApplicationId(path);
        var snapshot = Directory.CreateTempSubdirectory();
        try
        {
            var copy = Path.Combine(snapshot.FullName, "crashed.db");
            var spilledApplicationId = spilledVersion == 0 ? 0 : applicationId;
            using (var writer = Open(path))
            {
                Assert.AreEqual("delete", Scalar(writer, "PRAGMA journal_mode=DELETE;"));
                WriteUnsupportedVersion(writer, "rollback probe", version, version == 0 ? 0 : applicationId);
                _ = Scalar(writer, "PRAGMA cache_size=1; PRAGMA synchronous=FULL; BEGIN IMMEDIATE;");
                WriteUnsupportedVersion(writer, "rollback probe", spilledVersion, spilledApplicationId);
                if (uncommittedChanges is not null)
                    _ = Scalar(writer, uncommittedChanges);
                _ = Scalar(writer, "CREATE TABLE rollback_probe(bytes BLOB); INSERT INTO rollback_probe VALUES(randomblob(32768));");
                // Copy the spilled pages and journal before closing the live transaction rolls it back.
                File.Copy(path, copy);
                File.Copy(path + "-journal", copy + "-journal");
                _ = Scalar(writer, "ROLLBACK;");
            }
            // SQLite may keep page one in cache. Put the uncommitted markers in the copied page whose
            // before-image SQLite already saved in the real rollback journal.
            var bytes = File.ReadAllBytes(copy);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(60, 4), spilledVersion);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(68, 4), spilledApplicationId);
            File.WriteAllBytes(copy, bytes);
            using (var read = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString()))
            {
                var error = Assert.ThrowsExactly<SqliteException>(() =>
                {
                    read.Open();
                    _ = Scalar(read, "PRAGMA user_version;");
                });
                Assert.AreEqual(776, error.SqliteExtendedErrorCode, "The fixture must require writable rollback recovery.");
            }
            File.Copy(copy, path, overwrite: true);
            File.Copy(copy + "-journal", path + "-journal", overwrite: true);
        }
        finally { snapshot.Delete(recursive: true); }
    }

    private static async Task<Exception> AssertRecoveryFilesUntouchedAsync(string path, string recoverySuffix, Func<Task> open)
    {
        Assert.IsFalse(File.Exists(path + "-shm"), "The fixture must have no shared-memory file.");
        Assert.IsTrue(File.Exists(path + recoverySuffix));
        var before = ReadDatabaseFingerprints(path);
        var error = await Assert.ThrowsAsync<Exception>(open).ConfigureAwait(false);
        StringAssert.Contains(error.Message, "fresh install required", StringComparison.OrdinalIgnoreCase);
        CollectionAssert.AreEqual(before, ReadDatabaseFingerprints(path));
        return error;
    }

    private static KeyValuePair<string, string>[] ReadDatabaseFingerprints(string path)
        => DatabaseSuffixes.Where(suffix => File.Exists(path + suffix))
            .Select(suffix => KeyValuePair.Create(suffix, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path + suffix)))))
            .ToArray();

    private static async Task<Exception> AssertRefusedWithoutMutationAsync(CameraAgentStateStoreHarness harness, string store, string path)
    {
        var before = await ReadDurableFilesAsync(path).ConfigureAwait(false);
        var error = await Assert.ThrowsAsync<Exception>(() => harness.OpenStoreAsync(store)).ConfigureAwait(false);
        StringAssert.Contains(error.Message, "fresh install required", StringComparison.OrdinalIgnoreCase);
        SqliteConnection.ClearAllPools();
        var after = await ReadDurableFilesAsync(path).ConfigureAwait(false);
        CollectionAssert.AreEqual(before.Keys.ToArray(), after.Keys.ToArray(), store);
        foreach (var (file, bytes) in before)
            CollectionAssert.AreEqual(bytes, after[file], $"{store}: {file}");
        return error;
    }

    private static async Task<Dictionary<string, byte[]>> ReadDurableFilesAsync(string path)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var suffix in new[] { "", "-wal", "-journal" })
        {
            // A read-only SQLite connection may create empty coordination files.
            var file = path + suffix;
            if (new FileInfo(file) is { Exists: true, Length: > 0 })
                files.Add(suffix, await File.ReadAllBytesAsync(file).ConfigureAwait(false));
        }
        return files;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The version is a fixed integer case from the disposable store test.")]
    private static void WriteUnsupportedVersion(SqliteConnection database, string store, int version, int applicationId)
    {
        using var command = database.CreateCommand();
        command.CommandText = store == "processing"
            ? string.Create(CultureInfo.InvariantCulture, $"""
                PRAGMA ignore_check_constraints = ON;
                UPDATE capture_processing_schema SET version = {version};
                """)
            : SqliteSchemaBaseline.Stamp(version, applicationId);
        command.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The store selects between two fixed synthetic migration statements.")]
    private static void ApplySyntheticSqliteMigration(SqliteConnection db, string store, bool commit)
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = store == "processing"
            ? "SELECT version FROM capture_processing_schema WHERE schema_key = 1;"
            : "PRAGMA user_version;";
        Assert.AreEqual(1L, command.ExecuteScalar(), "The synthetic forward migration accepts only the shipped baseline.");
        command.CommandText = """
            CREATE TABLE future_schema_probe(version INTEGER NOT NULL) STRICT;
            INSERT INTO future_schema_probe VALUES (1);
            """;
        command.ExecuteNonQuery();
        command.CommandText = store == "processing" ? """
            ALTER TABLE capture_processing_schema RENAME TO baseline_processing_schema;
            CREATE TABLE capture_processing_schema(
                schema_key INTEGER PRIMARY KEY CHECK(schema_key = 1),
                version INTEGER NOT NULL CHECK(version = 2)
            ) STRICT;
            INSERT INTO capture_processing_schema SELECT schema_key, 2 FROM baseline_processing_schema WHERE version = 1;
            DROP TABLE baseline_processing_schema;
            """ : "PRAGMA user_version = 2;";
        command.ExecuteNonQuery();
        if (commit)
            tx.Commit();
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only fixed schema test queries reach this helper.")]
    private static object? Scalar(SqliteConnection database, string sql)
    {
        using var command = database.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "EF creates the replacement service through dependency injection.")]
    private sealed class ForwardIdentityMigrations : IMigrationsAssembly
    {
        public IReadOnlyDictionary<string, TypeInfo> Migrations { get; } = new SortedDictionary<string, TypeInfo>(StringComparer.Ordinal)
        {
            [InitialIdentityId] = typeof(InitialIdentity).GetTypeInfo(),
            [FutureIdentityId] = typeof(ForwardIdentity).GetTypeInfo()
        };

        public Assembly Assembly => typeof(InitialIdentity).Assembly;
        public ModelSnapshot ModelSnapshot => new ApplicationDbContextModelSnapshot();

        public string? FindMigrationId(string nameOrId)
            => Migrations.Keys.FirstOrDefault(id => id == nameOrId || id.EndsWith("_" + nameOrId, StringComparison.Ordinal));

        public Migration CreateMigration(TypeInfo migrationClass, string activeProvider)
        {
            var migration = migrationClass.AsType() == typeof(ForwardIdentity) ? new ForwardIdentity() : (Migration)new InitialIdentity();
            migration.ActiveProvider = activeProvider;
            return migration;
        }
    }

    [Migration(FutureIdentityId)]
    private sealed class ForwardIdentity : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("""
                CREATE TABLE future_schema_probe(version INTEGER NOT NULL) STRICT;
                INSERT INTO future_schema_probe VALUES (1);
                """);

        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.DropTable("future_schema_probe");
    }
}
