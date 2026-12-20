using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
[DoNotParallelize]
public sealed class PathProgramsTests
{
    [TestMethod]
    [DataRow(true, true, "home")]
    [DataRow(false, true, "shared")]
    [DataRow(true, false, "home")]
    public void FolderOrder_PrefersTheUserFolderThenUnprivilegedSharedFolder(bool homeWritable, bool sharedWritable, string expected)
    {
        var locations = new PathPrograms.Locations("home", "shared", "machine");
        Assert.AreEqual(expected, PathPrograms.SelectClientFolder(locations,
            folder => folder == "home" ? homeWritable : sharedWritable));
    }

    [TestMethod]
    public void FolderOrder_RefusesWhenNeitherFolderIsWritable()
        => Assert.ThrowsExactly<InstallerException>(() => PathPrograms.SelectClientFolder(
            new("home", "shared", "machine"), _ => false));

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task Publish_UpgradeIdempotenceAndRollback_PreserveTheReplacedBytesAndMode()
    {
        using var fixture = new ProgramFixture();
        var first = await fixture.SourceAsync("first");
        var next = await fixture.SourceAsync("next");
        await fixture.PublishAsync(first.Path, fixture.Target, first.Sha256, CancellationToken.None);
        await fixture.PublishAsync(next.Path, fixture.Target, next.Sha256, CancellationToken.None);
        await fixture.PublishAsync(next.Path, fixture.Target, next.Sha256, CancellationToken.None);
        Assert.AreEqual("first", await File.ReadAllTextAsync(fixture.Target + ".previous"));
        File.SetUnixFileMode(fixture.Target, UnixFileMode.UserRead);
        await fixture.PublishAsync(next.Path, fixture.Target, next.Sha256, CancellationToken.None);
        Assert.AreEqual((UnixFileMode)0x1ed, File.GetUnixFileMode(fixture.Target));
        await fixture.PublishAsync(first.Path, fixture.Target, first.Sha256, CancellationToken.None);
        Assert.AreEqual("first", await File.ReadAllTextAsync(fixture.Target));
        Assert.AreEqual("next", await File.ReadAllTextAsync(fixture.Target + ".previous"));
        Assert.AreEqual(0, Directory.GetFiles(fixture.Root, "*.new").Length);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task Publish_MismatchedSource_PreservesBothExistingCopies()
    {
        using var fixture = new ProgramFixture();
        var source = await fixture.SourceAsync("new release");
        var previous = await fixture.SourceAsync("previous");
        var installed = await fixture.SourceAsync("installed");
        await fixture.PublishAsync(previous.Path, fixture.Target, previous.Sha256, CancellationToken.None);
        await fixture.PublishAsync(installed.Path, fixture.Target, installed.Sha256, CancellationToken.None);
        await File.WriteAllTextAsync(source.Path, "tampered");
        await Assert.ThrowsExactlyAsync<InstallerException>(() => fixture.PublishAsync(
            source.Path, fixture.Target, source.Sha256, CancellationToken.None));
        Assert.AreEqual("installed", await File.ReadAllTextAsync(fixture.Target));
        Assert.AreEqual("previous", await File.ReadAllTextAsync(fixture.Target + ".previous"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Publish_RefusesLinkedSourceOrTarget(bool linkedSource)
    {
        using var fixture = new ProgramFixture();
        var source = await fixture.SourceAsync("verified");
        var linked = Path.Combine(fixture.Root, "link");
        File.CreateSymbolicLink(linked, source.Path);
        await Assert.ThrowsExactlyAsync<InstallerException>(() => fixture.PublishAsync(
            linkedSource ? linked : source.Path, linkedSource ? fixture.Target : linked, source.Sha256, CancellationToken.None));
        Assert.AreEqual("verified", await File.ReadAllTextAsync(source.Path));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task Removal_RefusesChangedBytesAndCanResumeAfterTheyAreMovedAside()
    {
        using var fixture = new ProgramFixture();
        var source = await fixture.SourceAsync("owned");
        await File.WriteAllTextAsync(fixture.Target, "changed outside installer");
        await Assert.ThrowsExactlyAsync<InstallerException>(() => PathPrograms.RemoveMatchingAsync(
            fixture.Target, source.Sha256, fixture.Root, CancellationToken.None));
        Assert.IsTrue(File.Exists(fixture.Target));
        File.Move(fixture.Target, fixture.Target + ".aside");
        await PathPrograms.RemoveMatchingAsync(fixture.Target, source.Sha256, fixture.Root, CancellationToken.None);
        await fixture.PublishAsync(source.Path, fixture.Target, source.Sha256, CancellationToken.None);
        await PathPrograms.RemoveMatchingAsync(fixture.Target, source.Sha256, fixture.Root, CancellationToken.None);
        Assert.IsFalse(File.Exists(fixture.Target));
        Assert.IsTrue(File.Exists(fixture.Target + ".aside"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task Hints_PreferAnExecutableDurableInstallerAndFallBackToTheRunningFile()
    {
        using var fixture = new ProgramFixture();
        var durable = fixture.Target;
        var running = Path.Combine(fixture.Root, "hvo-sky-install-temporary");
        Assert.AreEqual(running, InstallerProgram.DurableOf(running, durable));
        await File.WriteAllTextAsync(durable, "durable installer");
        File.SetUnixFileMode(durable, UnixFileMode.UserRead);
        Assert.AreEqual(running, InstallerProgram.DurableOf(running, durable));
        File.SetUnixFileMode(durable, (UnixFileMode)0x1ed);
        Assert.AreEqual(durable, InstallerProgram.DurableOf(running, durable));
    }

    [TestMethod]
    [DataRow("install", "none", true)]
    [DataRow("remove", "none", true)]
    [DataRow("delete", "none", false)]
    [DataRow("install", "../outside", false)]
    public void PrivilegedHelper_OnlyAcceptsTheFixedOperationAndChecksums(string operation, string previous, bool valid)
    {
        var args = new[] { PrivilegedPathInstaller.CommandName, "/var/lib/hvo-sky", Guid.NewGuid().ToString("D"),
            operation, new string('a', 64), previous };
        Assert.AreEqual(valid, PrivilegedPathInstaller.ValidArguments(args));
        Assert.IsFalse(PrivilegedPathInstaller.ValidArguments([.. args, "/arbitrary/target"]));
        args[2] = Guid.Empty.ToString("D");
        Assert.IsFalse(PrivilegedPathInstaller.ValidArguments(args));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, 0x1ff)]
    [DataRow(true, 0x1ff)]
    [DataRow(false, 0x1fd)]
    [DataRow(true, 0x1fd)]
    [DataRow(false, 0x1ef)]
    [DataRow(true, 0x1ef)]
    public async Task Correction1_UntrustedDestinationOrAncestor_IsRefusedWithoutChangingFiles(bool ancestor, int mode)
    {
        using var accounts = new PathProgramAccountScope(privateGroup: false);
        using var fixture = new ProgramFixture();
        var source = await fixture.SourceAsync("verified release");
        var folder = Path.Combine(fixture.Root, "untrusted");
        var destination = Path.Combine(folder, ancestor ? "bin/hvo-sky" : "hvo-sky");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.SetUnixFileMode(folder, (UnixFileMode)mode);
        await File.WriteAllTextAsync(destination, "keep current");
        await File.WriteAllTextAsync(destination + ".previous", "keep previous");
        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
            fixture.PublishAsync(source.Path, destination, source.Sha256, CancellationToken.None));
        Assert.IsTrue(failure.IsRefusal);
        StringAssert.Contains(failure.Message, "not writable by other users", StringComparison.Ordinal);
        Assert.AreEqual("keep current", await File.ReadAllTextAsync(destination));
        Assert.AreEqual("keep previous", await File.ReadAllTextAsync(destination + ".previous"));
        Assert.AreEqual(0, Directory.GetFiles(folder, "*.new", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task Correction1_SubstitutedVerifiedStage_IsRefusedBeforeReplacingTheCommand()
    {
        using var fixture = new ProgramFixture();
        var first = await fixture.SourceAsync("installed release");
        var next = await fixture.SourceAsync("next release");
        await fixture.PublishAsync(first.Path, fixture.Target, first.Sha256, CancellationToken.None);
        var hook = NativeLinux.DirectoryFlushed;
        var substituted = false;
        try
        {
            NativeLinux.DirectoryFlushed = folder =>
            {
                var stage = Directory.GetFiles(fixture.Root, "*.new").SingleOrDefault();
                if (!substituted && folder == fixture.Root && stage is not null)
                {
                    substituted = true;
                    File.Delete(stage);
                    File.WriteAllText(stage, "substituted stage");
                }
            };
            await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                fixture.PublishAsync(next.Path, fixture.Target, next.Sha256, CancellationToken.None));
        }
        finally { NativeLinux.DirectoryFlushed = hook; }
        Assert.IsTrue(substituted);
        Assert.AreEqual("installed release", await File.ReadAllTextAsync(fixture.Target));
        Assert.IsFalse(File.Exists(fixture.Target + ".previous"));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public void Recovery_RejectsAmbiguousSourceLayout()
    {
        var locations = PathPrograms.Locations.Production("/home/deployer/.local/bin");
        var hash = new string('a', 64);
        var set = new PathProgramSet("sha256:" + hash, "1.2.0",
        [
            new("hvo-sky", Path.Combine(locations.UserBin, "hvo-sky"), hash),
            new("hvo-sky-install", Path.Combine(locations.UserBin, "hvo-sky-install"), hash),
            new("hvo-sky-install", locations.MachineInstaller, hash)
        ]);
        // Both layouts fit every recorded role, even though their unused shared bins differ.
        Assert.ThrowsExactly<InstallerException>(() =>
            PathPrograms.SourceLayout(set, locations with { SharedBin = "/other/bin" }));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("previous-only")]
    [DataRow("consecutive-image-only")]
    [DataRow("cleared-evicted")]
    [DataRow("cleared-missing-history")]
    [DataRow("cleared-missing-set")]
    [DataRow("wrong-history")]
    [DataRow("conflicting-history-version")]
    [DataRow("conflicting-older-version")]
    [DataRow("conflicting-predecessor")]
    [DataRow("resolved-release")]
    [DataRow("changed-history")]
    [DataRow("unlisted-history")]
    [DataRow("unlisted-current-release")]
    [DataRow("missing-image-set")]
    [DataRow("conflicting-active-set")]
    [DataRow("conflicting-resolved-set")]
    [DataRow("different-version")]
    [DataRow("different-hash")]
    [DataRow("different-client-role")]
    public async Task Recovery_RequiresCorroboratedMaintenancePublication(string scenario)
    {
        using var root = new ProgramFixture();
        using var source = await LifecycleContractTests.LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Installed);
        using var release = ReleaseFixture.Create(archivePlatforms: []);
        var token = CancellationToken.None;
        var paths = source.Paths;
        var production = InstallRequest.DefaultProductRoot;
        var target = InstallationPaths.Create(root.Root, source.InstanceId, source.Manifest.Catalog.CatalogId);
        var active = source.Manifest.Image;
        var previous = active with { ImageId = "sha256:" + new string('d', 64) };
        var manifest = source.Manifest with { PreviousImage = previous };
        var other = active with { ImageId = "sha256:" + new string('e', 64) };
        var acquired = await ReleaseAcquirer.AcquireImageAsync(release.Folder, ReleaseImageSource.Registry, active.Architecture, token);
        Assert.IsNotNull(acquired);
        await ReleaseRecords.SettleAsync(paths, acquired, previous, token);
        await PathPrograms.SettleAsync(paths, production, release.Folder, previous.ImageId, token);
        await ReleaseRecords.SettleAsync(paths, null, active, token);
        await PathPrograms.SettleAsync(paths, production, null, active.ImageId, token);

        var directory = paths.DeploymentStateRoot;
        var history = Path.Combine(directory, ReleaseRecords.RecordsFileName);
        var current = Path.Combine(directory, PathPrograms.RecordName);
        var image = Path.Combine(directory, $"path-programs-{previous.ImageId[7..]}.json");
        var set = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(current, token), DeploymentJsonContext.Default.PathProgramSet)!;
        var client = set.Programs.Single(program => program.Name == "hvo-sky");
        var installer = set.Programs.First(program => program.Name == "hvo-sky-install");
        if (scenario is "cleared-evicted" or "cleared-missing-history" or "cleared-missing-set")
            manifest = manifest with { PreviousImage = null };
        switch (scenario)
        {
            case "cleared-missing-history":
            case "previous-only": File.Delete(history); break;
            case "consecutive-image-only":
                manifest = manifest with { PreviousImage = other };
                break;
            case "cleared-evicted":
            case "conflicting-history-version":
            case "conflicting-older-version":
            case "conflicting-predecessor":
            case "resolved-release":
                var records = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(history, token),
                    DeploymentJsonContext.Default.CameraAgentImageReleaseRecords)!;
                var evidence = records.Records.Single();
                if (scenario == "conflicting-history-version")
                    evidence = evidence with { ReleaseVersion = "1.1.0" };
                else
                {
                    evidence = evidence with { ImageId = other.ImageId };
                    if (scenario != "resolved-release")
                        await SafeFileSystem.WriteJsonAtomicAsync(Path.Combine(directory, $"path-programs-{other.ImageId[7..]}.json"),
                            set with { ImageId = other.ImageId, Version = scenario == "conflicting-older-version" ? "1.1.0" : set.Version },
                            DeploymentJsonContext.Default.PathProgramSet, token);
                    if (scenario == "conflicting-predecessor")
                        manifest = manifest with { PreviousImage = other };
                }
                await SafeFileSystem.WriteJsonAtomicAsync(history, records with { Records = [evidence] },
                    DeploymentJsonContext.Default.CameraAgentImageReleaseRecords, token);
                break;
            case "wrong-history":
                await ReleaseRecords.SettleAsync(paths, acquired, active, token);
                await ReleaseRecords.SettleAsync(paths, null, other, token);
                break;
            case "cleared-missing-set":
            case "missing-image-set": File.Delete(image); break;
            case "conflicting-resolved-set":
            case "conflicting-active-set":
                var conflictingId = scenario == "conflicting-resolved-set" ? other.ImageId : active.ImageId;
                await SafeFileSystem.WriteJsonAtomicAsync(Path.Combine(directory, $"path-programs-{conflictingId[7..]}.json"),
                    set with { ImageId = conflictingId }, DeploymentJsonContext.Default.PathProgramSet, token);
                break;
            case "different-version":
                await SafeFileSystem.WriteJsonAtomicAsync(image, set with { Version = "1.1.0" }, DeploymentJsonContext.Default.PathProgramSet, token);
                break;
            case "different-hash":
            case "different-client-role":
                var changed = scenario == "different-hash" ? client with { Sha256 = installer.Sha256 } :
                    client with { Target = Path.Combine(PathPrograms.Locations.For(paths, production).SharedBin, client.Name) };
                await SafeFileSystem.WriteJsonAtomicAsync(current, set with
                {
                    Programs = set.Programs.Select(program => program == client ? changed : program).ToArray()
                }, DeploymentJsonContext.Default.PathProgramSet, token);
                break;
        }

        var inventory = new List<BackupArchiveEntry>();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            inventory.Add(new(BackupArchive.InstancePrefix + Path.GetRelativePath(paths.InstanceRoot, file),
                BackupArchiveEntry.FileType, "0600", new FileInfo(file).Length, await PathPrograms.HashAsync(file, token)));
        if (scenario == "changed-history")
            await File.AppendAllTextAsync(history, " ", token);
        if (scenario == "unlisted-history")
            inventory.RemoveAll(entry => Path.GetFileName(entry.Path) == ReleaseRecords.RecordsFileName);
        if (scenario == "unlisted-current-release")
            SafeFileSystem.WriteTextAtomic(Path.Combine(directory, ReleaseRecords.CurrentFileName), "unlisted");
        Task<PathPrograms.RecoveryPlan> PlanAsync() => PathPrograms.PlanRecoveryAsync(root.Root, paths.InstanceRoot,
            manifest, target, production, scenario is "resolved-release" or "conflicting-resolved-set" ? other.ImageId : active.ImageId,
            inventory, token);
        if (scenario is "previous-only" or "consecutive-image-only" or "cleared-evicted")
        {
            var plan = await PlanAsync();
            var desired = plan.Records.Where(record => record.Desired is not null).Select(record => record.Desired!.ImageId).ToArray();
            CollectionAssert.AreEquivalent(scenario == "cleared-evicted" ? new[] { previous.ImageId, other.ImageId } : [previous.ImageId], desired);
        }
        else
            await Assert.ThrowsExactlyAsync<InstallerException>(PlanAsync);
        Assert.IsTrue(File.Exists(current));
        Assert.IsFalse(Directory.Exists(target.InstanceRoot));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("user")]
    [DataRow("shared")]
    [DataRow("production-source")]
    [DataRow("foreign-home")]
    [DataRow("foreign-home-shared")]
    [DataRow("mixed-homes")]
    [DataRow("mixed-isolated-user")]
    [DataRow("non-local-bin")]
    [DataRow("relative-home")]
    [DataRow("unnormalized-home")]
    [DataRow("linked-home")]
    [DataRow("file-home")]
    [DataRow("unsearchable-home")]
    [DataRow("resolved-image")]
    [DataRow("different-previous-hashes")]
    [DataRow("cache-after-recovery")]
    [DataRow("untrusted-folder")]
    [DataRow("untrusted-production-home")]
    [DataRow("untrusted-production-shared")]
    [DataRow("linked-target")]
    [DataRow("changed-target")]
    [DataRow("unowned-previous")]
    [DataRow("missing-cache")]
    [DataRow("changed-cache")]
    [DataRow("linked-cache")]
    [DataRow("linked-record")]
    [DataRow("wrong-image")]
    [DataRow("wrong-current")]
    [DataRow("foreign-role")]
    [DataRow("mixed-roles")]
    [DataRow("mixed-records")]
    [DataRow("changed-record")]
    [DataRow("changed-intent")]
    [DataRow("substituted-record")]
    [DataRow("unexpected-current")]
    [DataRow("changed-output")]
    public async Task Recovery_OnlyRetainsAuthenticatedRollbackInputs(string scenario)
    {
        using var root = new ProgramFixture();
        using var source = await LifecycleContractTests.LifecycleFixture.CreateAsync(InstanceLifecycleCondition.Installed);
        var token = CancellationToken.None;
        var production = scenario == "production-source" ? source.Root : InstallRequest.DefaultProductRoot;
        var target = InstallationPaths.Create(root.Root, source.InstanceId, source.Manifest.Catalog.CatalogId);
        var userProfile = Path.Combine(source.Root, "deployer");
        var from = PathPrograms.Locations.For(source.Paths, production, userProfile);
        var to = PathPrograms.Locations.For(target, production);
        const string foreignBin = "/home/hvo-source-deployer/.local/bin";
        var home = Path.Combine(source.Root, "foreign-home");
        if (scenario == "linked-home")
            Directory.CreateSymbolicLink(home, Directory.CreateDirectory(Path.Combine(source.Root, "actual-home")).FullName);
        if (scenario == "file-home")
            await File.WriteAllTextAsync(home, "not a directory", token);
        from = scenario switch
        {
            "foreign-home" or "foreign-home-shared" or "mixed-homes" => PathPrograms.Locations.Production(foreignBin),
            "mixed-isolated-user" => PathPrograms.Locations.Production(from.UserBin),
            "non-local-bin" => PathPrograms.Locations.Production("/home/hvo-source-deployer/bin"),
            "relative-home" => PathPrograms.Locations.Production("relative/.local/bin"),
            "unnormalized-home" => PathPrograms.Locations.Production("/home/other/../deployer/.local/bin"),
            "linked-home" or "file-home" or "unsearchable-home" => PathPrograms.Locations.Production(Path.Combine(home, ".local", "bin")),
            _ => from
        };
        var shared = scenario is "shared" or "foreign-home-shared" or "mixed-homes" or "untrusted-production-shared";
        var stage = Path.Combine(target.OperationsRoot, "stage");
        var instance = Path.Combine(stage, "instance");
        var directory = Path.Combine(instance, "state", "deployment");
        var current = Path.Combine(directory, PathPrograms.RecordName);
        var resolved = scenario == "resolved-image";
        var rollbackId = resolved || scenario == "different-previous-hashes" ? source.Manifest.Image.ImageId : "sha256:" + new string('e', 64);
        var resolvedId = resolved ? "sha256:" + new string('d', 64) : source.Manifest.Image.ImageId;
        var retainedId = resolved ? resolvedId : rollbackId;
        var imageName = $"path-programs-{rollbackId[7..]}.json";
        var rollback = Path.Combine(directory, imageName);
        var content = await root.SourceAsync("release");
        var cache = Path.Combine(directory, "programs", content.Sha256);
        SafeFileSystem.WriteTextAtomic(cache, "release");
        var sourceClient = Path.Combine(shared ? from.SharedBin : from.UserBin, "hvo-sky");
        var client = Path.Combine(shared ? to.SharedBin : to.UserBin, "hvo-sky");
        if (scenario == "shared")
        {
            Directory.CreateDirectory(from.SharedBin);
            File.CreateSymbolicLink(sourceClient, content.Path);
        }
        var set = new PathProgramSet(scenario == "wrong-image" ? source.Manifest.Image.ImageId : rollbackId, "1.2.0",
        [
            new("hvo-sky", scenario == "foreign-role" ? root.Target : sourceClient, content.Sha256, content.Sha256),
            new("hvo-sky-install", Path.Combine(from.UserBin, "hvo-sky-install"), content.Sha256),
            new("hvo-sky-install", from.MachineInstaller, content.Sha256)
        ]);
        await SafeFileSystem.WriteJsonAtomicAsync(rollback, set, DeploymentJsonContext.Default.PathProgramSet, token);
        var host = PathPrograms.Locations.Production(Path.Combine(userProfile, ".local", "bin"));
        var publication = set with { ImageId = scenario == "wrong-current" ? rollbackId : source.Manifest.Image.ImageId };
        if (scenario == "different-previous-hashes")
            publication = publication with
            {
                Programs = set.Programs.Reverse().Select(program => program with { PreviousSha256 = null }).ToArray()
            };
        if (scenario == "mixed-homes")
            publication = publication with
            {
                Programs = set.Programs.Select(program => program.Target == Path.Combine(foreignBin, "hvo-sky-install")
                    ? program with { Target = "/home/other/.local/bin/hvo-sky-install" } : program).ToArray()
            };
        if (scenario is "mixed-roles" or "mixed-records")
            publication = publication with
            {
                Programs =
                [
                    new("hvo-sky", Path.Combine(host.UserBin, "hvo-sky"), content.Sha256),
                    new("hvo-sky-install", Path.Combine(host.UserBin, "hvo-sky-install"), content.Sha256),
                    new("hvo-sky-install", scenario == "mixed-roles" ? from.MachineInstaller : host.MachineInstaller, content.Sha256)
                ]
            };
        await SafeFileSystem.WriteJsonAtomicAsync(current, publication, DeploymentJsonContext.Default.PathProgramSet, token);
        var inventory = new List<BackupArchiveEntry>();
        foreach (var file in new[] { current, rollback, cache })
            inventory.Add(new(BackupArchive.InstancePrefix + Path.GetRelativePath(instance, file), BackupArchiveEntry.FileType,
                "0600", new FileInfo(file).Length, await PathPrograms.HashAsync(file, token)));

        if (scenario is "untrusted-production-home" or "untrusted-production-shared")
        {
            using var accounts = new PathProgramAccountScope(privateGroup: false);
            var sharedBin = Path.Combine(source.Root, "shared-bin");
            var folder = shared ? sharedBin : Path.Combine(userProfile, ".local");
            Directory.CreateDirectory(folder);
            File.SetUnixFileMode(folder, PathPrograms.ProgramMode | UnixFileMode.GroupWrite);
            var refusal = await Assert.ThrowsExactlyAsync<InstallerException>(() => PathPrograms.PlanRecoveryAsync(
                stage, instance, source.Manifest, target, target.ProductRoot, resolvedId, inventory, token, userProfile, sharedBin));
            Assert.IsTrue(refusal.IsRefusal);
            StringAssert.Contains(refusal.Message, $"PATH program folder '{folder}'", StringComparison.Ordinal);
            Assert.IsTrue(File.Exists(current));
            Assert.IsFalse(Directory.Exists(target.InstanceRoot));
            return;
        }
        Task<PathPrograms.RecoveryPlan> PlanAsync() => PathPrograms.PlanRecoveryAsync(stage, instance, source.Manifest,
            target, production, resolvedId, inventory, token);
        if (scenario == "unsearchable-home")
        {
            if (NativeLinux.getuid() == 0) Assert.Inconclusive("Search denial requires a non-root test user.");
            Directory.CreateDirectory(from.UserBin);
            File.SetUnixFileMode(home, UnixFileMode.None);
            try { await Assert.ThrowsExactlyAsync<InstallerException>(PlanAsync); }
            finally { File.SetUnixFileMode(home, SafeFileSystem.OwnerDirectoryMode); }
            Assert.IsTrue(File.Exists(current));
            Assert.IsFalse(Directory.Exists(target.InstanceRoot));
            return;
        }
        switch (scenario)
        {
            case "untrusted-folder":
                Directory.CreateDirectory(to.UserBin);
                File.SetUnixFileMode(to.UserBin, (UnixFileMode)0x1ff);
                break;
            case "missing-cache": File.Delete(cache); break;
            case "changed-cache": SafeFileSystem.WriteTextAtomic(cache, "changed"); break;
            case "linked-cache": File.Delete(cache); File.CreateSymbolicLink(cache, content.Path); break;
            case "linked-record": File.Move(rollback, root.Target); File.CreateSymbolicLink(rollback, root.Target); break;
            case "changed-record": await File.AppendAllTextAsync(rollback, " ", token); break;
        }
        if (scenario is "missing-cache" or "changed-cache" or "linked-cache" or "linked-record" or
            "mixed-homes" or "mixed-isolated-user" or "non-local-bin" or "relative-home" or "unnormalized-home" or "linked-home" or "file-home" or
            "changed-record" or "wrong-current" or "wrong-image" or "foreign-role" or "mixed-roles" or "mixed-records" or "untrusted-folder")
        {
            await Assert.ThrowsExactlyAsync<InstallerException>(PlanAsync);
            Assert.IsTrue(File.Exists(current));
            Assert.IsFalse(Directory.Exists(target.InstanceRoot));
            return;
        }

        var intent = await PlanAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(target.InstanceRoot)!);
        Directory.Move(instance, target.InstanceRoot);
        instance = target.InstanceRoot;
        if (scenario == "substituted-record")
        {
            var path = Path.Combine(target.DeploymentStateRoot, imageName);
            SafeFileSystem.WriteTextAtomic(path, await File.ReadAllTextAsync(path, token));
        }
        var moved = await PlanAsync();
        if (scenario is "changed-intent" or "substituted-record")
        {
            var digest = scenario == "changed-intent" ? new string('0', 64) : intent.Digest;
            await Assert.ThrowsExactlyAsync<InstallerException>(() => moved.ApplyAsync(digest, token));
            Assert.IsTrue(File.Exists(Path.Combine(target.DeploymentStateRoot, PathPrograms.RecordName)));
            return;
        }
        await moved.ApplyAsync(intent.Digest, token);
        if (resolved) Assert.IsFalse(File.Exists(Path.Combine(target.DeploymentStateRoot, imageName)));
        var output = Path.Combine(target.DeploymentStateRoot, $"path-programs-{retainedId[7..]}.json");
        if (scenario is "changed-output" or "unexpected-current")
        {
            if (scenario == "unexpected-current") output = Path.Combine(target.DeploymentStateRoot, PathPrograms.RecordName);
            SafeFileSystem.WriteTextAtomic(output, "local change");
            await Assert.ThrowsExactlyAsync<InstallerException>(PlanAsync);
            Assert.AreEqual("local change", await File.ReadAllTextAsync(output, token));
            return;
        }
        var desired = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(output, token), DeploymentJsonContext.Default.PathProgramSet)!;
        CollectionAssert.AreEquivalent(new[] { client, Path.Combine(to.UserBin, "hvo-sky-install"), to.MachineInstaller },
            desired.Programs.Select(program => program.Target).ToArray());
        Assert.IsTrue(desired.Programs.All(program => program.PreviousSha256 is null));
        Assert.IsFalse(File.Exists(client));
        Assert.IsEmpty(await PathPrograms.ProjectAsync(target, token));
        Assert.AreEqual(retainedId, desired.ImageId);
        if (scenario == "cache-after-recovery")
        {
            SafeFileSystem.WriteTextAtomic(PathPrograms.Cached(target, content.Sha256), "changed");
            await Assert.ThrowsExactlyAsync<InstallerException>(() => PathPrograms.VerifyRollbackAsync(target, production, retainedId, token));
            await Assert.ThrowsExactlyAsync<InstallerException>(() => PathPrograms.SettleAsync(target, production, null, retainedId, token));
            Assert.IsFalse(File.Exists(client));
            return;
        }
        await PathPrograms.VerifyRollbackAsync(target, production, retainedId, token);
        if (scenario is "linked-target" or "changed-target" or "unowned-previous")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(client)!);
            if (scenario == "linked-target") File.CreateSymbolicLink(client, content.Path);
            if (scenario == "changed-target") SafeFileSystem.WriteTextAtomic(client, "foreign");
            if (scenario == "unowned-previous") File.Copy(content.Path, client + ".previous");
            var before = FileSystemActivity.Snapshot(Path.Combine(root.Root, "programs"));
            await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                PathPrograms.PlanAsync(target, production, null, retainedId, LifecycleOperationKind.Rollback, token));
            await Assert.ThrowsExactlyAsync<InstallerException>(() => PathPrograms.SettleAsync(target, production, null, retainedId, token));
            FileSystemActivity.AssertUnchanged(before, FileSystemActivity.Snapshot(Path.Combine(root.Root, "programs")), "Rollback changed foreign files");
            return;
        }
        await PathPrograms.SettleAsync(target, production, null, retainedId, token);
        Assert.AreEqual(content.Sha256, await PathPrograms.HashAsync(client, token));
        Assert.AreEqual(3, (await PathPrograms.ProjectAsync(target, token)).Count);
        if (scenario == "shared") Assert.AreEqual(content.Path, new FileInfo(sourceClient).LinkTarget);
    }

    private sealed class ProgramFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"hvo-path-file-{Guid.NewGuid():N}");
        internal string Target => Path.Combine(Root, "hvo-sky-install");

        private PathProgramRecord? publication;

        internal ProgramFixture() => Directory.CreateDirectory(Root, SafeFileSystem.OwnerDirectoryMode);

        internal async Task PublishAsync(string source, string target, string sha256, CancellationToken cancellationToken)
        {
            await PathPrograms.PublishAsync(source, target, sha256,
                publication is null ? null : publication with { PendingSha256 = sha256 }, Root, cancellationToken);
            publication = new("hvo-sky-install", target, "1.0.0", sha256,
                await PathPrograms.HashAsync(target + ".previous", cancellationToken));
        }

        internal async Task<(string Path, string Sha256)> SourceAsync(string content)
        {
            var path = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(path, content);
            return (path, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path))));
        }

        public void Dispose()
        {
            SafeFileSystem.MakeTreeOwnerWritable(Root);
            Directory.Delete(Root, recursive: true);
        }
    }
}
