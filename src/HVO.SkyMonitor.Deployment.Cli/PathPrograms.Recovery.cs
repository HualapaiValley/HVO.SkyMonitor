using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal static partial class PathPrograms
{
    // The receipt authenticates the bytes. Bind the particular extracted files and destination
    // to activation as well. A rename preserves the inode, including across a retry after reboot.
    internal sealed record RecoveryRecord(string Original, string Saved, UnixNodeIdentity Identity,
        string? Destination, PathProgramSet? Desired);

    internal sealed record RecoveryPlan(InstallationPaths Target, string Digest, IReadOnlyList<RecoveryRecord> Records)
    {
        internal async Task ApplyAsync(string? expectedDigest, CancellationToken cancellationToken)
        {
            if (Digest != expectedDigest)
                throw InstallerException.Refused("The PATH recovery plan differs from the staged activation.");

            using var root = NativeLinux.OpenDirectoryNoFollow(Target.ProductRoot);
            foreach (var record in Records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (NativeLinux.TryGetNodeIdentity(record.Saved) is null)
                {
                    RequirePublishedIdentity(record.Original, record.Identity);
                    NativeLinux.RenameNodeAt(root, Path.GetRelativePath(Target.ProductRoot, record.Original),
                        Path.GetRelativePath(Target.ProductRoot, record.Saved));
                    NativeLinux.FlushDirectory(Path.GetDirectoryName(record.Saved)!);
                    NativeLinux.FlushDirectory(Path.GetDirectoryName(record.Original)!);
                }
                RequirePublishedIdentity(record.Saved, record.Identity);
                // Nothing was published here. Only explicit reinstall/rollback may claim a target.
                if (record.Destination is not { } destination || record.Desired is not { } desired)
                    continue;
                if (NativeLinux.TryGetNodeIdentity(destination) is null)
                    await WriteSetAsync(destination, desired, cancellationToken).ConfigureAwait(false);
                await VerifyRecoveredSetAsync(destination, desired, cancellationToken).ConfigureAwait(false);
            }
            RequireDetached(Target);
        }
    }

    internal static void RequireDetached(InstallationPaths paths)
    {
        SafeFileSystem.EnsureSafeExistingAncestors(paths.DeploymentStateRoot);
        if (NativeLinux.TryGetNodeIdentity(CurrentRecord(paths)) is not null)
            throw InvalidRecovery();
    }

    // Before the move, every input must be in the staged instance. On retry an original
    // can instead be in the recovery directory. Only a byte-exact derived image record
    // may occupy its old slot, and the current publication slot must stay empty.
    internal static async Task<RecoveryPlan> PlanRecoveryAsync(
        string stage, string instance, InstanceManifest source, InstallationPaths target, string productionRoot,
        string imageId, IReadOnlyList<BackupArchiveEntry> inventory, CancellationToken cancellationToken)
    {
        const string prefix = BackupArchive.InstancePrefix + "state/deployment/";
        var directory = Path.Combine(instance, "state", "deployment");
        SafeFileSystem.EnsureSafeExistingAncestors(directory);
        SafeFileSystem.EnsureSafeExistingAncestors(stage);
        var staged = instance != target.InstanceRoot;
        var from = Locations.For(InstallationPaths.Create(source.ProductRoot, source.InstanceId, source.Catalog.CatalogId), productionRoot);
        var to = Locations.For(target, productionRoot);
        var entries = inventory.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Path[prefix.Length..], StringComparer.Ordinal);
        var records = new List<RecoveryRecord>();
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var cache = new HashSet<string>(StringComparer.Ordinal);
        using var pin = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        pin.AppendData(Encoding.UTF8.GetBytes(target.ProductRoot));
        var deployment = NativeLinux.GetNodeIdentity(directory);
        PinIdentity(deployment);
        foreach (var name in entries.Keys.Where(IsRecord).OrderByDescending(static name => name == RecordName)
                     .ThenBy(static name => name, StringComparer.Ordinal))
        {
            var original = Path.Combine(directory, name);
            var saved = Path.Combine(stage, "source-" + name);
            var detached = NativeLinux.TryGetNodeIdentity(saved) is not null;
            if (staged && detached || entries[name].Type != BackupArchiveEntry.FileType)
                throw InvalidRecovery();
            var path = detached ? saved : original;
            var (set, identity) = await ReadRecoverySetAsync(path, entries[name], from, cancellationToken).ConfigureAwait(false);
            PinIdentity(identity);
            var current = name == RecordName;
            if (string.IsNullOrEmpty(set.ImageId) ||
                (current ? set.ImageId != source.Image.ImageId : Path.GetFileName(ImageRecord(target, set.ImageId)) != name) ||
                set.Programs.Where(static program => program.Name == "hvo-sky-install")
                    .Select(static program => program.Sha256).Distinct(StringComparer.Ordinal).Count() != 1)
                throw InvalidRecovery();
            foreach (var program in set.Programs)
                cache.Add(program.Sha256);
            if (!detached) expected.Add(name);
            if (current)
            {
                records.Add(new(original, saved, identity, null, null));
                continue;
            }

            var desired = set with
            {
                ImageId = set.ImageId == source.Image.ImageId ? imageId : set.ImageId,
                Programs = set.Programs.Select(Rebind).ToArray()
            };
            var destination = ImageRecord(target, desired.ImageId);
            pin.AppendData(SetDigest(desired));
            if (desired.ImageId != set.ImageId && entries.ContainsKey(Path.GetFileName(destination)))
                throw InvalidRecovery();
            if (detached && NativeLinux.TryGetNodeIdentity(destination) is not null)
            {
                await VerifyRecoveredSetAsync(destination, desired, cancellationToken).ConfigureAwait(false);
                expected.Add(Path.GetFileName(destination));
            }
            records.Add(new(original, saved, identity, destination, desired));
        }
        if (!expected.SetEquals(Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).OfType<string>().Where(IsRecord)))
            throw InvalidRecovery();
        foreach (var hash in cache.Order(StringComparer.Ordinal))
        {
            var path = Path.Combine(directory, "programs", hash);
            SafeFileSystem.EnsureSafeExistingAncestors(Path.GetDirectoryName(path)!);
            if (!entries.TryGetValue("programs/" + hash, out var entry) || entry.Sha256 != hash)
                throw InvalidRecovery();
            await using var stream = SafeFileSystem.OpenOwnerFileRead(path);
            var identity = NativeLinux.GetOpenNodeIdentity(stream.SafeFileHandle, path);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)) != hash)
                throw InvalidRecovery();
            RequirePublishedIdentity(path, identity);
            PinIdentity(identity);
        }
        return new(target, Convert.ToHexStringLower(pin.GetHashAndReset()), records);

        void PinIdentity(UnixNodeIdentity identity)
        {
            // The original and saved files must move on one filesystem. Mount IDs
            // can change at reboot, so compare locally and persist only the inode.
            if (identity.MountId != deployment.MountId)
                throw InvalidRecovery();
            pin.AppendData(BitConverter.GetBytes(identity.Inode));
        }

        static bool IsRecord(string name) => name == RecordName ||
            name.StartsWith("path-programs-", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal) &&
            !name.Contains('/', StringComparison.Ordinal);

        PathProgram Rebind(PathProgram program)
        {
            var destination = program.Target == from.MachineInstaller ? to.MachineInstaller :
                Path.Combine(Path.GetDirectoryName(program.Target) == from.SharedBin ? to.SharedBin : to.UserBin, program.Name);
            EnsureTrustedDestination(destination, DestinationRoot(target, productionRoot));
            return program with { Target = destination, PreviousSha256 = null };
        }
    }

    private static async Task<(PathProgramSet Set, UnixNodeIdentity Identity)> ReadRecoverySetAsync(
        string path, BackupArchiveEntry entry, Locations locations, CancellationToken cancellationToken)
    {
        await using var stream = SafeFileSystem.OpenOwnerFileRead(path);
        var identity = NativeLinux.GetOpenNodeIdentity(stream.SafeFileHandle, path);
        if (stream.Length != entry.Size || entry.Size is < 2 or > 4 * 1024 * 1024)
            throw InvalidRecovery();
        var bytes = new byte[checked((int)entry.Size)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != entry.Sha256)
            throw InvalidRecovery();
        RequirePublishedIdentity(path, identity);
        try
        {
            return (ValidateSet(JsonSerializer.Deserialize(bytes, DeploymentJsonContext.Default.PathProgramSet), locations), identity);
        }
        catch (JsonException)
        {
            throw InvalidRecovery();
        }
    }

    private static byte[] SetDigest(PathProgramSet desired) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(desired, DeploymentJsonContext.Default.PathProgramSet));

    private static async Task VerifyRecoveredSetAsync(string path, PathProgramSet desired, CancellationToken cancellationToken)
    {
        SafeFileSystem.ValidateOwnerFile(path);
        if (await HashAsync(path, cancellationToken).ConfigureAwait(false) != Convert.ToHexStringLower(SetDigest(desired)))
            throw InvalidRecovery();
    }

    private static InstallerException InvalidRecovery() =>
        InstallerException.Refused("The retained PATH program records or cache differ from the authenticated recovery inventory.");
}
