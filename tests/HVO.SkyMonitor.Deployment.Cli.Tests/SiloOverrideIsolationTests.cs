using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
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

    private static async Task AssertIsolationAsync<T>(Func<T> read, Action<T?> write, Func<string, T> createOverride)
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
