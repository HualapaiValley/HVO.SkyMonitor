using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

[TestClass]
[TestCategory("Integration")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class CenteredFixtureLifecycleTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(true, "host creation", false)]
    [DataRow(true, "host creation", true)]
    [DataRow(false, "host shutdown", false)]
    public async Task WarmUpExpiryJoinsTheRealHostAndRemovesItsStateAsync(bool expireDuringStartup, string phase, bool externalCancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var scratch = CameraAgentKestrelFixture.CreateScratchDirectory("warm-");
        var started = new TaskCompletionSource<WarmUpExpiry>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = Stopwatch.StartNew();
        try
        {
            var warmUp = CameraAgentBrowserAcceptanceTests.WarmUpCenteredCaptureAsync(
                scratch.FullName, services => services.AddSingleton<IHostedService>(provider =>
                    new WarmUpExpiry(provider, deadline, expireDuringStartup, started, release.Task)),
                deadline.Token, externalCancellation ? deadline.Token : TestContext.CancellationToken);
            await Task.WhenAny(warmUp, started.Task).ConfigureAwait(false);
            if (!started.Task.IsCompleted) await warmUp.ConfigureAwait(false);
            var phaseProbe = await started.Task.ConfigureAwait(false);
            try
            {
                await Task.WhenAny(warmUp, phaseProbe.Joining).ConfigureAwait(false);
                Assert.IsTrue(phaseProbe.Joining.IsCompletedSuccessfully);
                if (!expireDuringStartup)
                {
                    Assert.IsTrue(phaseProbe.CancellationObserved);
                    Assert.IsFalse(phaseProbe.CaptureWorker!.IsCompleted);
                    Assert.IsFalse(warmUp.IsCompleted);
                    Assert.IsNotEmpty(scratch.EnumerateFileSystemInfos().ToArray());
                }
            }
            finally
            {
                release.TrySetResult();
            }
            if (externalCancellation)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(() => warmUp).ConfigureAwait(false);
            }
            else
            {
                var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() => warmUp).ConfigureAwait(false);
                Assert.AreEqual($"VirtualSky warm-up {phase} expired with pending camera {CenteredOperationsFixture.CameraId}.",
                    exception.Message);
                AssertPublicDiagnostic(exception.Message, scratch.FullName);
                TestContext.WriteLine(exception.Message);
            }
            Assert.IsNotNull(phaseProbe.ExpiredAt);
            var afterExpiry = Stopwatch.GetElapsedTime(phaseProbe.ExpiredAt.Value);
            Assert.IsLessThan(TimeSpan.FromSeconds(10), afterExpiry);
            Assert.IsTrue(phaseProbe.CancellationObserved);
            Assert.IsEmpty(scratch.EnumerateFileSystemInfos().ToArray());

            Assert.IsNotNull(phaseProbe.Listener);
            Assert.IsNotNull(phaseProbe.CaptureWorker);
            Assert.IsTrue(phaseProbe.CaptureWorker.IsCompleted);
            Assert.IsTrue(phaseProbe.Disposed);
            // The partially started host disposes its services without reaching ApplicationStopped.
            if (!expireDuringStartup)
                Assert.IsTrue(phaseProbe.ApplicationStopped.IsCancellationRequested);
            using var socket = new TcpClient();
            var refused = await Assert.ThrowsExactlyAsync<SocketException>(() =>
                socket.ConnectAsync(IPAddress.Loopback, phaseProbe.Listener.Port, TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
            Assert.AreEqual(SocketError.ConnectionRefused, refused.SocketErrorCode);

            TestContext.WriteLine(FormattableString.Invariant(
                $"total_ms={timer.Elapsed.TotalMilliseconds:F1} after_expiry_ms={afterExpiry.TotalMilliseconds:F1} phase_canceled_and_joined=true held_worker={!expireDuringStartup} external_cancel={externalCancellation} listener=bound_then_refused capture_worker_completed=true host_disposed=true application_stopped={phaseProbe.ApplicationStopped.IsCancellationRequested} scratch_empty=true diagnostic_private_values=0"));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task JoiningDoesNotHideWorkerFaultsAsync()
    {
        var failure = new InvalidOperationException("capture failed");
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            CameraAgentKestrelFixture.FixtureStartupCancellation.JoinWorkerAsync(Task.FromException(failure))).ConfigureAwait(false));

        await AssertJoinedFailureAsync(duringStartup: true).ConfigureAwait(false);
        await AssertJoinedFailureAsync(duringStartup: false).ConfigureAwait(false);
        await AssertJoinedFailureAsync(duringStartup: false, holdWorker: true).ConfigureAwait(false);
    }

    private async Task AssertJoinedFailureAsync(bool duringStartup, bool holdWorker = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var scratch = CameraAgentKestrelFixture.CreateScratchDirectory("join-");
        var hostFailure = new InvalidOperationException(duringStartup ? "startup failed" : "stop failed");
        var workerFailure = new TimeoutException("capture timed out");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FaultingHost? probe = null;
        try
        {
            var exception = await Assert.ThrowsExactlyAsync<AggregateException>(async () =>
            {
                var fixture = await CameraAgentKestrelFixture.CreateAsync(services =>
                    services.AddSingleton<IHostedService>(provider =>
                        probe = new FaultingHost(provider, duringStartup, hostFailure,
                            holdWorker ? release.Task : Task.FromException(workerFailure))),
                    scratchRoot: scratch.FullName, startupCancellation: deadline.Token).ConfigureAwait(false);
                await fixture.DisposeAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);

            var failures = exception.Flatten().InnerExceptions;
            Assert.HasCount(2, failures);
            Assert.AreSame(hostFailure, failures[0]);
            Assert.IsNotNull(probe?.Worker);
            if (holdWorker)
            {
                Assert.IsInstanceOfType<TimeoutException>(failures[1]);
                Assert.IsFalse(probe.Worker.IsCompleted);
                Assert.IsNotEmpty(scratch.EnumerateFileSystemInfos().ToArray());
            }
            else
            {
                Assert.AreSame(workerFailure, failures[1]);
                Assert.IsTrue(probe.Worker.IsFaulted);
                Assert.IsEmpty(scratch.EnumerateFileSystemInfos().ToArray());
            }
            TestContext.WriteLine($"during_startup={duringStartup} join_timeout={holdWorker} both_failures_preserved=true scratch_retained={holdWorker}");
        }
        finally
        {
            release.TrySetResult();
            if (probe?.Worker is { } worker)
                await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            scratch.Delete(recursive: true);
        }
    }

    private sealed class FaultingHost(IServiceProvider services, bool duringStartup,
        Exception hostFailure, Task completion) : IHostedService
    {
        internal Task? Worker { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            var startup = services.GetServices<IHostedService>()
                .OfType<CameraAgentKestrelFixture.FixtureStartupCancellation>().Single();
            // Force a fault or hold without letting the join finish ahead of the real capture task.
            var capture = startup.CaptureTask?.Invoke();
            Assert.IsNotNull(capture);
            Worker = Task.WhenAll(capture, completion);
            startup.CaptureTask = () => Worker;
            return duringStartup ? Task.FromException(hostFailure) : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) =>
            duringStartup ? Task.CompletedTask : Task.FromException(hostFailure);
    }

    [TestMethod]
    public Task QualificationExpiryReportsActualPendingRevisionAsync() =>
        new CameraAgentBrowserAcceptanceTests { TestContext = TestContext }
            .RunCenteredQualificationAsync("Mono16-Full", CameraPixelFormat.Mono16, 0, 0, expirePublicationWait: true);

    internal static void AssertPublicDiagnostic(string message, string fixtureRoot)
    {
        foreach (var privateValue in new[]
        {
            fixtureRoot, CameraAgentKestrelFixture.OwnerEmail, CameraAgentKestrelFixture.OwnerPassword,
            CameraAgentKestrelFixture.NonOwnerEmail, CameraAgentKestrelFixture.NonOwnerPassword,
            CameraAgentKestrelFixture.InstallationVerificationToken, CameraAgentKestrelFixture.LifecycleControlToken
        })
        {
            Assert.IsFalse(message.Contains(privateValue, StringComparison.Ordinal), "A private value escaped into the timeout diagnostic.");
        }
    }

    private sealed class WarmUpExpiry(IServiceProvider services, CancellationTokenSource deadline, bool duringStartup,
        TaskCompletionSource<WarmUpExpiry> started, Task release) : IHostedService, IDisposable
    {
        internal Task Joining { get; private set; } = null!;
        internal long? ExpiredAt { get; private set; }
        internal bool CancellationObserved { get; private set; }
        internal Uri? Listener { get; private set; }
        internal Task? CaptureWorker { get; private set; }
        internal CancellationToken ApplicationStopped { get; private set; }
        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var server = services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
            Listener = new Uri(addresses.Single(static address =>
                Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host == "127.0.0.1"));
            CaptureWorker = services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().ExecuteTask;
            Assert.IsNotNull(CaptureWorker);
            Assert.IsFalse(CaptureWorker.IsCompleted);
            ApplicationStopped = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped;

            using (var socket = new TcpClient())
            {
                await socket.ConnectAsync(IPAddress.Loopback, Listener.Port, cancellationToken).ConfigureAwait(false);
            }

            Joining = services.GetServices<IHostedService>().OfType<CameraAgentKestrelFixture.FixtureStartupCancellation>()
                .Single().JoiningCapture.Task;
            if (!duringStartup)
                services.GetRequiredService<CenteredOperationsFixture>().CameraDisposal = release;
            started.SetResult(this);
            if (!duringStartup)
                return;

            await HoldUntilCanceledAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public Task StopAsync(CancellationToken cancellationToken) =>
            duringStartup ? Task.CompletedTask : HoldUntilCanceledAsync(cancellationToken);

        private async Task HoldUntilCanceledAsync(CancellationToken cancellationToken)
        {
            var held = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            Assert.IsFalse(held.IsCompleted);
            ExpiredAt = Stopwatch.GetTimestamp();
            await deadline.CancelAsync().ConfigureAwait(false);
            await held.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            CancellationObserved = held.IsCanceled;
        }
    }
}
