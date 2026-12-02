using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloOverrideIsolationTests
{
    [TestMethod]
    public Task MountTableOverride_IsolatedAcrossAsyncContexts()
        => AssertIsolationAsync(
            () => SiloDataRootExclusivity.ReadMountTable,
            value => SiloDataRootExclusivity.ReadMountTable = value,
            name => _ => name);

    [TestMethod]
    public Task ClientFactoryOverride_IsolatedAcrossAsyncContexts()
        => AssertIsolationAsync(
            () => SiloCommands.ClientFactory,
            value => SiloCommands.ClientFactory = value,
            name => uri => new SiloFirstBootClient(new Uri(uri, name)));

    [TestMethod]
    public Task DockerFactoryOverride_IsolatedAcrossAsyncContexts()
        => AssertIsolationAsync(
            () => SiloCommands.DockerFactory,
            value => SiloCommands.DockerFactory = value,
            name => () => new DockerClient(new ScriptedDocker((_, _) => ScriptedDocker.Ok(name))));

    [TestMethod]
    public Task BackupVaultOverride_IsolatedAcrossAsyncContexts()
        => AssertIsolationAsync(
            () => BackupVault.Override,
            value => BackupVault.Override = value,
            name => root => new OwnerBackupVault(new BackupVaultFiles(Path.Combine(root, name))));

    [TestMethod]
    public async Task BackupVaultOverride_FlowsIntoChildTaskAndStaysOutOfSibling()
    {
        var productRoot = Path.GetFullPath("test-product");
        var request = new LifecycleRequest(LifecycleOperationKind.Backup, Guid.NewGuid(), productRoot,
            dryRun: false, resume: false, json: false);
        var siblingMayResolve = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sibling = ResolveSiblingVaultAsync();

        BackupVault.Override = root => new OwnerBackupVault(new BackupVaultFiles(Path.Combine(root, "child-vault")));
        try
        {
            var child = Task.Run(() => BackupVault.For(request));
            siblingMayResolve.SetResult();
            await Task.WhenAll(child, sibling);

            var childVault = await child;
            var siblingVault = await sibling;
            Assert.AreEqual(Path.Combine(productRoot, "child-vault"), childVault.Root);
            Assert.IsInstanceOfType<OwnerBackupVault>(siblingVault);
            Assert.AreEqual(Path.Combine(productRoot, BackupVault.FolderName), siblingVault.Root);
        }
        finally
        {
            BackupVault.Override = null;
        }

        async Task<IBackupVault> ResolveSiblingVaultAsync()
        {
            await siblingMayResolve.Task;
            return BackupVault.ForProductRoot(productRoot);
        }
    }

    [TestMethod]
    public void ClearingBackupVaultOverride_RestoresOwnerBackupVault()
    {
        var productRoot = Path.GetFullPath("test-product");
        var overrideVault = new OwnerBackupVault(new BackupVaultFiles(Path.Combine(productRoot, "override")));

        BackupVault.Override = _ => overrideVault;
        try
        {
            Assert.AreSame(overrideVault, BackupVault.ForProductRoot(productRoot));
        }
        finally
        {
            BackupVault.Override = null;
        }

        var vault = BackupVault.ForProductRoot(productRoot);
        Assert.IsNull(BackupVault.Override);
        Assert.IsInstanceOfType<OwnerBackupVault>(vault);
        Assert.AreEqual(Path.Combine(productRoot, BackupVault.FolderName), vault.Root);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public void UnsetMountTableOverride_ReadsProcMountInfo()
    {
        var mountTable = SiloDataRootExclusivity.ReadMountTable("self");

        Assert.IsNotEmpty(SiloDataRootExclusivity.Locate("/", mountTable).Device);
    }

    [TestMethod]
    public void UnsetFactoryOverrides_CreateFreshClients()
    {
        var address = new Uri("http://localhost");

        Assert.AreNotSame(SiloCommands.ClientFactory(address), SiloCommands.ClientFactory(address));
        Assert.AreNotSame(SiloCommands.DockerFactory(), SiloCommands.DockerFactory());
    }

    private static async Task AssertIsolationAsync<T>(Func<T?> read, Action<T?> write, Func<string, T> createOverride)
        where T : Delegate
    {
        var fallback = read();
        var parentOverride = createOverride("parent");
        var firstMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRestored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        write(parentOverride);
        try
        {
            // Both flows set their override before the first can clear and restore it. The second then checks its own.
            var first = ExerciseOverrideAsync(createOverride("first"), firstMayFinish.Task, firstRestored);
            var second = ExerciseOverrideAsync(createOverride("second"), firstRestored.Task);
            var parentWhileBothActive = read();
            firstMayFinish.SetResult();

            await Task.WhenAll(first, second);

            Assert.AreSame(parentOverride, parentWhileBothActive);
            Assert.AreSame(parentOverride, read());
        }
        finally
        {
            write(null);
        }

        Assert.AreSame(fallback, read());

        async Task ExerciseOverrideAsync(T replacement, Task ready, TaskCompletionSource? restored = null)
        {
            var previous = read();
            write(replacement);
            try
            {
                await ready;

                Assert.AreSame(parentOverride, previous);
                Assert.AreSame(replacement, read());
                write(null);
                Assert.AreSame(fallback, read());
            }
            finally
            {
                write(previous);
                restored?.SetResult();
            }

            Assert.AreSame(previous, read());
        }
    }
}
