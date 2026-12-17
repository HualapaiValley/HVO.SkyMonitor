using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment;

internal sealed partial class CameraAgentLifecycleManager
{
    private const string SiloPublicationDatabase = "raw/.silo/publication-state.db";

    internal static IReadOnlyList<string> BackupStores(InstallationPaths paths, InstanceManifest manifest)
    {
        var application = CameraAgentStateInventory.Stores;
        if (manifest.Silo is null)
            return application;
        const string directory = "raw/.silo";
        IReadOnlyList<string> local =
        [
            .. application,
            CameraAgentStateLayout.OrbitalElementsStore,
            CameraAgentStateLayout.SpaceWeatherStore,
            CameraAgentStateLayout.CalibrationFamiliesStore,
            SiloPublicationDatabase,
            "raw/.silo/catalog-index.db"
        ];
        var root = CameraAgentStateSnapshot.StorePath(paths.StateRoot, directory);
        SafeFileSystem.EnsureSafeExistingAncestors(root);
        if (!Directory.Exists(root))
            return local;
        return [.. local, .. Directory.EnumerateFiles(root, "silo-archive-*.db")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(static file => file.Length == 48 && Guid.TryParseExact(file.AsSpan(13, 32), "N", out _))
            .Order(StringComparer.Ordinal)
            .Select(static file => $"{directory}/{file}")];
    }

    internal static async Task<JsonObject> VerifySiloBackupAsync(SiloCommandRequest request, CancellationToken cancellationToken)
        => SiloBackupReport(await AuthenticateSiloBackupAsync(request, BackupVault.ForProductRoot(request.ProductRoot), cancellationToken)
            .ConfigureAwait(false), request.ReceiptSha256!);

    internal static async Task<JsonObject> StageSiloRecoveryAsync(
        SiloCommandRequest request, DockerClient docker, CancellationToken cancellationToken)
    {
        var vault = BackupVault.ForProductRoot(request.ProductRoot);
        var receipt = await AuthenticateSiloBackupAsync(request, vault, cancellationToken).ConfigureAwait(false);
        var paths = InstallationPaths.Create(request.ProductRoot, receipt.InstanceId, ProductionCatalog.DefaultCatalogId);
        await RequireAuthorizedDaemonAsync().ConfigureAwait(false);
        SafeFileSystem.CreateOwnerDirectory(paths.OperationsRoot);
        using var productLock = OperationLock.Acquire(Path.Combine(paths.OperationsRoot, "deployment.lock"),
            cancellationToken: cancellationToken);
        var stagingRoot = Path.Combine(paths.OperationsRoot, "recovery");
        SafeFileSystem.CreateOwnerDirectory(stagingRoot);
        var target = Path.Combine(stagingRoot, receipt.OperationId.ToString("D"));
        if (Directory.Exists(target) || File.Exists(target) || new DirectoryInfo(target).LinkTarget is not null)
            throw InstallerException.Refused("This backup already has a recovery staging directory on the selected host.");
        var temporary = Path.Combine(stagingRoot, $".partial-{Guid.NewGuid():N}");
        SafeFileSystem.CreateOwnerDirectory(temporary);
        try
        {
            var instance = Path.Combine(temporary, "instance");
            SafeFileSystem.CreateOwnerDirectory(instance);
            var (manifest, digest, length) = await ExtractBackupAsync(vault, receipt.Name, partial: false, instance,
                Path.Combine(temporary, "snapshots"), new BackupProgress(TextWriter.Null, request.Json, "extract", receipt.TotalBytes),
                cancellationToken).ConfigureAwait(false);
            RequireReceiptMatchesArchive(receipt, manifest, digest, length);
            var retained = await ReadManifestAsync(Path.Combine(instance, "instance-manifest.json"), cancellationToken, allowSiloLayout: true)
                .ConfigureAwait(false);
            if (retained.InstanceId != receipt.InstanceId || retained.Silo is not { } silo ||
                silo.StorageBindingId != receipt.Silo!.BindingId ||
                !File.Exists(Path.Combine(instance, "silo", ".minio.sys", "format.json")))
                throw InstallerException.Refused("The sealed backup does not contain its bound stock Silo volume and instance.");
            await RestoreStagedDatabasesAsync(temporary, instance, receipt.InstanceId, manifest.StateSnapshot, cancellationToken)
                .ConfigureAwait(false);
            var inventory = manifest.Silo!;
            var extractedPoint = ReadSiloBackupPoint(Path.Combine(instance, "state"), silo, inventory.Versions,
                receipt.Silo.CutoffUtc, inventory.SealedFence, inventory.Point.ArchiveReplicationKey);
            if (extractedPoint != receipt.Silo)
                throw InstallerException.Refused("The staged admission ledger and Silo checkpoint do not match the authenticated cutoff.");
            await RequireAuthorizedDaemonAsync().ConfigureAwait(false);
            var report = SiloBackupReport(receipt, request.ReceiptSha256!);
            report["state"] = "restoring";
            report["stagingRoot"] = target;
            report["targetDaemonId"] = request.TargetDaemonId;
            report["admissionsAfterCutoff"] = "unknown";
            SafeFileSystem.WriteTextAtomic(Path.Combine(temporary, "recovery-report.json"), report.ToJsonString());
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(temporary, target);
            SafeFileSystem.FlushDirectoryChain(stagingRoot, paths.ProductRoot);
            return report;
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }

        async Task RequireAuthorizedDaemonAsync()
        {
            if ((await docker.PreflightAsync(cancellationToken).ConfigureAwait(false)).Id != request.TargetDaemonId)
                throw InstallerException.Refused("The local Docker daemon differs from the authorized recovery target.");
        }
    }

    private static async Task RestoreStagedDatabasesAsync(
        string temporary, string instance, Guid instanceId, LifecycleStateSnapshot snapshot, CancellationToken cancellationToken)
    {
        var snapshotRoot = Path.Combine(temporary, "snapshots", snapshot.OperationId.ToString("D"), snapshot.SnapshotId.ToString("D"));
        var saved = await CameraAgentStateSnapshot.VerifyDirectoryAsync(snapshotRoot, instanceId, snapshot, cancellationToken)
            .ConfigureAwait(false);
        if (!saved.Databases.Any(static file => file is { RelativePath: SiloPublicationDatabase, Present: true }))
            throw InstallerException.Refused("The sealed Silo checkpoint does not contain its publication database.");
        var state = Path.Combine(instance, "state");
        foreach (var database in saved.Databases.Where(static file => file.Present))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = CameraAgentStateSnapshot.StorePath(state, database.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(snapshotRoot, database.SnapshotFile!), destination, overwrite: false);
            using var durable = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
#pragma warning disable CA1849 // FlushAsync does not provide the required flush-to-disk guarantee.
            durable.Flush(flushToDisk: true);
#pragma warning restore CA1849
            SafeFileSystem.FlushDirectoryChain(Path.GetDirectoryName(destination)!, instance);
        }
    }

    private static async Task<BackupRecord> AuthenticateSiloBackupAsync(
        SiloCommandRequest request, IBackupVault vault, CancellationToken cancellationToken)
        => (await ReadAuthenticatedSiloBackupAsync(request, vault, cancellationToken).ConfigureAwait(false)).Record;

    private static async Task<(BackupRecord Record, BackupArchiveManifest Archive)> ReadAuthenticatedSiloBackupAsync(
        SiloCommandRequest request, IBackupVault vault, CancellationToken cancellationToken,
        Func<string, bool, UnixFileMode, Stream?, CancellationToken, Task>? capture = null)
    {
        var name = request.Backup!;
        var record = await vault.ReadRecordAsync(name, cancellationToken).ConfigureAwait(false);
        if (record is not { Silo: { } point } || record.InstanceId != request.InstanceId ||
            record.RuntimeUid != NativeLinux.getuid() || record.RuntimeGid != NativeLinux.getgid() ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(record.ReceiptSha256()),
                Convert.FromHexString(request.ReceiptSha256!)))
            throw InstallerException.Refused("The Silo backup receipt is absent or does not match its independent digest and instance.");

        var storeId = SiloRuntimeProfile.StoreIdFor(record.InstanceId);
        var bucket = SiloRuntimeProfile.BucketFor(record.InstanceId);
        if (point.BindingId != SiloRuntimeProfile.StorageBindingIdFor(record.InstanceId, storeId, bucket))
            throw InstallerException.Refused("The authenticated receipt belongs to a different Silo storage binding.");
        var (archive, sha256, length) = await ReadBackupArchiveAsync(vault, name, partial: false, capture,
            new BackupProgress(TextWriter.Null, request.Json, "verify", record.TotalBytes), cancellationToken).ConfigureAwait(false);
        RequireReceiptMatchesArchive(record, archive, sha256, length);
        return (record, archive);
    }

    private static void RequireReceiptMatchesArchive(BackupRecord record, BackupArchiveManifest archive, string sha256, long length)
    {
        if (archive.Silo?.Point != record.Silo || record.ArchiveSha256 != sha256 || record.ArchiveLength != length ||
            archive.InstanceId != record.InstanceId || archive.OperationId != record.OperationId || archive.CreatedUtc != record.CreatedUtc ||
            archive.RuntimeUid != record.RuntimeUid || archive.RuntimeGid != record.RuntimeGid ||
            archive.TotalBytes != record.TotalBytes || archive.Entries.Count != record.Entries)
            throw InstallerException.Refused("The sealed archive does not match the authenticated Silo backup receipt.");
    }

    private static JsonObject SiloBackupReport(BackupRecord record, string receiptSha256)
    {
        var point = record.Silo!;
        return new JsonObject
        {
            ["instanceId"] = record.InstanceId,
            ["storageBindingId"] = point.BindingId,
            ["archive"] = record.Name,
            ["cutoffUtc"] = point.CutoffUtc,
            ["lastAdmissionUtc"] = point.LastAdmissionUtc,
            ["highestCaptureSequence"] = point.HighestCaptureSequence,
            ["journalGeneration"] = point.Generation,
            ["journalSequence"] = point.Sequence,
            ["exactVersions"] = point.VersionCount,
            ["archiveConfigured"] = point.HasArchive,
            ["archiveTakeoverKeySealed"] = point.ArchiveReplicationKey is not null,
            ["receiptSha256"] = receiptSha256,
            ["archiveSha256"] = record.ArchiveSha256
        };
    }

    private static async Task VerifySiloBackupSourceAsync(
        InstallationPaths paths, InstanceManifest manifest, ComposeFiles compose, DockerClient docker,
        SiloInstallationIdentity silo, CancellationToken cancellationToken)
    {
        if (manifest.LifecycleCondition != InstanceLifecycleCondition.Installed ||
            await docker.InspectContainerAsync(compose.ContainerName, cancellationToken).ConfigureAwait(false) is not { Running: true })
            throw InstallerException.Refused("A new Silo backup requires the installed CameraAgent to be running so it can drain and prove its cutoff.");

        await ValidateComposeAuthorityAsync(docker, compose, manifest, cancellationToken).ConfigureAwait(false);
        await SiloInstallation.VerifyAsync(docker, paths, manifest.InstanceId, silo, manifest.Image, manifest, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(IReadOnlyList<SiloBackupVersion> Versions, SiloBackupVersion Fence, string? ArchiveReplicationKey)> StopSiloForBackupAsync(
        ComposeFiles compose, DockerClient docker, InstanceManifest manifest, SiloInstallationIdentity silo,
        CancellationToken cancellationToken)
    {
        var siloName = SiloRuntimeProfile.ContainerNameFor(manifest.InstanceId);
        var platform = SiloImagePin.ForArchitecture(manifest.DockerDaemon.Architecture)
            ?? throw new InstallerException("This Docker architecture has no pinned stock Silo image.");
        var image = new SiloImageIdentity(silo.ImageReference, silo.ImageId, platform.Architecture, silo.ImagePlatformDigest,
            silo.ImageRelease, silo.ImageRevision);
        // Stop both app writers, then stop Silo to drain requests the server may still be carrying out.
        IReadOnlyList<string> applicationServices = compose.ReplayRunnerContainerName is null
            ? ["stop", "cameraagent"] : ["stop", "cameraagent", "replay-runner"];
        await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName, applicationServices,
            cancellationToken).ConfigureAwait(false);
        await RequireStoppedAsync(compose.ContainerName, docker, cancellationToken).ConfigureAwait(false);
        if (compose.ReplayRunnerContainerName is { } runner)
            await RequireStoppedAsync(runner, docker, cancellationToken).ConfigureAwait(false);
        var writerRuntime = await SiloInstallation.VerifyContainerAsync(docker, manifest.InstanceId, siloName, silo.DataRoot,
            image, expectApplication: false, cancellationToken).ConfigureAwait(false);
        await StopSiloAsync(writerRuntime).ConfigureAwait(false);

        // Reopen the same volume with no application writers for the census, so Silo can reconcile its on-disk state.
        await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName,
            ["up", "--detach", "--no-deps", SiloRuntimeProfile.ServiceName], cancellationToken).ConfigureAwait(false);
        await docker.WaitForSiloHealthyAsync(siloName, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        var local = await SiloInstallation.VerifyContainerAsync(docker, manifest.InstanceId, siloName, silo.DataRoot,
            image, expectApplication: false, cancellationToken).ConfigureAwait(false);
        if (local is not { ProcessId: > 0, ContainerId: { } containerId })
            throw new InstallerException("The verified stock Silo container changed while capture was draining.");

        string? archiveReplicationKey = null;
        if (silo.Archive is null)
            await RequireReplicationHeldAsync(docker, containerId, silo.Bucket, cancellationToken).ConfigureAwait(false);
        else
            archiveReplicationKey = await ReadBackupArchiveKeyAsync(docker, containerId, silo.Bucket, silo.Archive, cancellationToken)
                .ConfigureAwait(false);
        var result = await docker.ExecSiloScriptAsync(containerId, SiloRuntimeProfile.BackupInventoryScript(silo.Bucket), cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InstallerException("Stock Silo could not provide its exact version inventory.");
        var listed = SiloBackupInventory.ParseVersions(result.StandardOutput);
        var versions = new List<SiloBackupVersion>(listed.Count);
        foreach (var batch in listed.Chunk(128))
        {
            var payload = batch.Where(static version => !version.DeleteMarker).ToArray();
            var digests = Array.Empty<string>();
            if (payload.Length != 0)
            {
                var hashes = await docker.ExecSiloScriptAsync(containerId, SiloRuntimeProfile.BackupVersionHashesScript(silo.Bucket, payload),
                    cancellationToken).ConfigureAwait(false);
                digests = hashes.StandardOutput.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (hashes.ExitCode != 0 || digests.Length != payload.Length || !digests.All(SiloBackupPoint.Digest))
                    throw new InstallerException("Stock Silo could not verify the bytes of every listed exact version.");
            }
            var next = 0;
            versions.AddRange(batch.Select(version => version.DeleteMarker ? version : version with { Sha256 = digests[next++] }));
        }
        if (!versions.Any(version => version is { DeleteMarker: false, Key: CameraAgentSiloBinding.MarkerKey } &&
            version.VersionId == silo.MarkerVersionId && version.Sha256 == silo.MarkerSha256) ||
            !versions.Any(static version => version is { DeleteMarker: false, Key: CameraAgentSiloBinding.FenceKey }))
            throw new InstallerException("The Silo version inventory lacks the installed namespace marker or writer fence.");

        var current = await docker.ExecSiloScriptAsync(containerId, SiloRuntimeProfile.ReadFenceScript(silo.Bucket), cancellationToken)
            .ConfigureAwait(false);
        var fence = SelectSealedFence(current, versions);
        await StopSiloAsync(local).ConfigureAwait(false);
        return (versions, fence, archiveReplicationKey);

        async Task StopSiloAsync(SiloContainerObservation runtime)
        {
            if (runtime is not { ContainerId: { } id, ProcessId: > 0 })
                throw new InstallerException("Docker did not identify the verified Silo process.");
            var processPath = $"/proc/{runtime.ProcessId.Value.ToString(CultureInfo.InvariantCulture)}";
            if (!Directory.Exists(processPath))
                throw new InstallerException("The Silo process is not visible on this host.");
            await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName,
                ["stop", SiloRuntimeProfile.ServiceName], cancellationToken).ConfigureAwait(false);
            await RequireStoppedAsync(id, docker, cancellationToken).ConfigureAwait(false);
            if (Directory.Exists(processPath))
                throw new InstallerException("Stock Silo process exit could not be independently verified.");
            await docker.EnsureSiloDataRootExclusiveAsync(silo.DataRoot, siloName, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RequireStoppedAsync(string container, DockerClient docker, CancellationToken cancellationToken)
    {
        var status = await docker.InspectContainerAsync(container, cancellationToken).ConfigureAwait(false);
        if (status.Exists && status is not { Running: false, ProcessId: 0 })
            throw new InstallerException("Docker did not prove an instance container has stopped.");
    }

    private static SiloBackupPoint ReadSiloBackupPoint(
        string stateRoot, SiloInstallationIdentity silo, IReadOnlyList<SiloBackupVersion> versions, DateTimeOffset cutoff, SiloBackupVersion? fence, string? archiveReplicationKey)
    {
        using var state = OpenSiloStateDatabase(stateRoot, SiloPublicationDatabase);
        using var head = state.CreateCommand();
        head.CommandText = "SELECT writer_generation, generation, sequence, sha256, version_id FROM journal_head WHERE head_key = 1";
        using var reader = head.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(0) != silo.WriterGeneration || reader.IsDBNull(3) || reader.IsDBNull(4))
            throw new InstallerException("The stopped application has no committed head for its installed Silo writer.");

        using var raw = OpenSiloStateDatabase(stateRoot, "raw/journal/raw-ingress.db");
        using var admissions = raw.CreateCommand();
        admissions.CommandText = "SELECT MAX(durable_ingress_unix_ms), COALESCE(MAX(capture_sequence), 0) FROM raw_captures";
        using var admitted = admissions.ExecuteReader();
        _ = admitted.Read();
        var point = new SiloBackupPoint(silo.StorageBindingId, silo.Archive is not null, cutoff,
            admitted.IsDBNull(0) ? null : DateTimeOffset.FromUnixTimeMilliseconds(admitted.GetInt64(0)), admitted.GetInt64(1),
            reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
            versions.Count, SiloBackupInventory.HashVersions(versions))
        {
            FenceVersionId = fence?.VersionId,
            FenceSha256 = fence?.Sha256,
            ArchiveReplicationKey = archiveReplicationKey
        };
        if (!new SiloBackupInventory(point, versions).IsValid())
            throw new InstallerException("The stopped application's committed Silo head is absent from the exact version inventory.");
        return point;
    }

    private static SqliteConnection OpenSiloStateDatabase(string state, string relative)
        => OpenStateDatabase(CameraAgentStateSnapshot.StorePath(state, relative));

    private static SqliteConnection OpenStateDatabase(string path)
    {
        // SQLite resolves the current database and any committed WAL.
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch (SqliteException)
        {
            db.Dispose();
            throw;
        }
    }
}

internal sealed record SiloBackupVersion(string Key, string VersionId, long Length, bool DeleteMarker, string? Sha256 = null);

/// <summary>The independently retained receipt binds these facts to the archive SHA-256.</summary>
internal sealed record SiloBackupPoint(
    string BindingId, bool HasArchive, DateTimeOffset CutoffUtc, DateTimeOffset? LastAdmissionUtc, long HighestCaptureSequence,
    long Generation, long Sequence, string HeadSha256, string HeadVersionId, int VersionCount, string InventorySha256)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FenceVersionId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FenceSha256 { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArchiveReplicationKey { get; init; }

    public bool IsValid() => (ArchiveReplicationKey is null || HasArchive && ValidArchiveKey(ArchiveReplicationKey)) &&
        (FenceVersionId is null && FenceSha256 is null || ValidVersionId(FenceVersionId) && Digest(FenceSha256)) &&
        Digest(BindingId) && CutoffUtc.Offset == TimeSpan.Zero && CutoffUtc != default &&
        (LastAdmissionUtc is null || LastAdmissionUtc.Value.Offset == TimeSpan.Zero) &&
        HighestCaptureSequence >= 0 && Generation is > 0 and <= 999_999 && Sequence is > 0 and <= 999_999_999_999 &&
        Digest(HeadSha256) && ValidVersionId(HeadVersionId) && VersionCount >= 3 && Digest(InventorySha256);

    internal static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool ValidArchiveKey(string? value) =>
        value is { Length: >= 3 and <= 128 } && value.All(char.IsAsciiLetterOrDigit);

    internal static bool ValidVersionId(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');
}

internal sealed record SiloBackupInventory(SiloBackupPoint Point, IReadOnlyList<SiloBackupVersion> Versions)
{
    internal SiloBackupVersion? SealedFence => Point.FenceVersionId is { } version
        ? Versions.SingleOrDefault(item => item.Key == CameraAgentSiloBinding.FenceKey && !item.DeleteMarker &&
            item.VersionId == version && item.Sha256 == Point.FenceSha256)
        : null;

    public bool IsValid()
    {
        if (Point is null || !Point.IsValid() || Versions is null || Versions.Count != Point.VersionCount)
            return false;
        var seen = new HashSet<(string, string)>();
        var head = FormattableString.Invariant($"j/g{Point.Generation:D6}/{Point.Sequence:D12}.json");
        return Versions.All(version => ValidVersion(version) && seen.Add((version.Key, version.VersionId)) &&
                (version.DeleteMarker ? version.Sha256 is null : SiloBackupPoint.Digest(version.Sha256))) &&
            Versions.Any(static version => version is { DeleteMarker: false, Key: CameraAgentSiloBinding.MarkerKey }) &&
            Versions.Any(static version => version is { DeleteMarker: false, Key: CameraAgentSiloBinding.FenceKey }) &&
            Versions.Any(version => !version.DeleteMarker && version.Key == head && version.VersionId == Point.HeadVersionId &&
                version.Sha256 == Point.HeadSha256) &&
            (Point.FenceVersionId is null || SealedFence is not null) && HashVersions(Versions) == Point.InventorySha256;
    }

    internal static IReadOnlyList<SiloBackupVersion> ParseVersions(string output)
    {
        if (output.Length > 16 * 1024 * 1024)
            throw new InstallerException("The exact version inventory exceeds the backup transport limit.");
        var versions = new List<SiloBackupVersion>();
        try
        {
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.GetProperty("status").GetString() != "success" || root.GetProperty("type").GetString() != "file")
                    throw new FormatException("The version listing contains an unexpected row.");
                var deleted = root.TryGetProperty("isDeleteMarker", out var marker) && marker.GetBoolean();
                var version = new SiloBackupVersion(root.GetProperty("key").GetString()!, root.GetProperty("versionId").GetString()!,
                    deleted ? 0 : root.GetProperty("size").GetInt64(), deleted);
                if (!ValidVersion(version))
                    throw new FormatException("The version listing contains a malformed locator.");
                versions.Add(version);
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InstallerException("Stock Silo returned an incomplete or unsupported version inventory.", exception);
        }
        return versions.OrderBy(static version => version.Key, StringComparer.Ordinal)
            .ThenBy(static version => version.VersionId, StringComparer.Ordinal).ToArray();
    }

    internal static string HashVersions(IReadOnlyList<SiloBackupVersion> versions)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var version in versions)
            hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{version.Key}\t{version.VersionId}\t{version.Length}\t{(version.DeleteMarker ? 1 : 0)}\t{version.Sha256}\n")));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool ValidVersion(SiloBackupVersion? version) =>
        version is { Key: { Length: > 0 and <= 1024 }, VersionId: not null, Length: >= 0 } &&
        version.Key.All(static c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.') &&
        version.Key.Split('/').All(static segment => segment is { Length: > 0 and <= 255 } && segment[0] != '.') &&
        SiloBackupPoint.ValidVersionId(version.VersionId) && (!version.DeleteMarker || version.Length == 0);
}
