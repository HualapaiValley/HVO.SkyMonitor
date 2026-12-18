using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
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
    [DataRow(true, "host creation")]
    [DataRow(false, "host shutdown")]
    public async Task WarmUpExpiryJoinsTheRealHostAndRemovesItsStateAsync(bool expireDuringStartup, string phase)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var scratch = Directory.CreateTempSubdirectory("warm-");
        var phaseProbe = new WarmUpExpiry(deadline, expireDuringStartup);
        int? port = null;
        Task? captureWorker = null;
        var stopped = default(CancellationToken);
        var timer = Stopwatch.StartNew();
        try
        {
            var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                CameraAgentBrowserAcceptanceTests.WarmUpCenteredCaptureAsync(
                    scratch.FullName, services => services.AddSingleton<IHostedService>(phaseProbe),
                    host =>
                    {
                        port = host.BaseAddress.Port;
                        captureWorker = host.Services.GetServices<IHostedService>().OfType<CameraCaptureService>().Single().ExecuteTask;
                        stopped = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped;
                    }, deadline.Token, TestContext.CancellationToken)).ConfigureAwait(false);

            Assert.IsTrue(phaseProbe.Expired.IsCompletedSuccessfully);
            Assert.IsTrue(phaseProbe.Exited.IsCompletedSuccessfully);
            var afterExpiry = Stopwatch.GetElapsedTime(await phaseProbe.Expired.ConfigureAwait(false));
            Assert.IsLessThan(TimeSpan.FromSeconds(30), afterExpiry);
            StringAssert.Contains(exception.Message, $"VirtualSky warm-up {phase} expired", StringComparison.Ordinal);
            StringAssert.Contains(exception.Message, CenteredOperationsFixture.CameraId, StringComparison.Ordinal);
            AssertPublicDiagnostic(exception.Message, scratch.FullName);
            Assert.IsEmpty(scratch.EnumerateFileSystemInfos().ToArray());

            if (port is { } closedPort)
            {
                Assert.IsNotNull(captureWorker);
                Assert.IsTrue(captureWorker.IsCompleted);
                Assert.IsTrue(stopped.IsCancellationRequested);
                using var socket = new TcpClient();
                await Assert.ThrowsExactlyAsync<SocketException>(() =>
                    socket.ConnectAsync(IPAddress.Loopback, closedPort, TestContext.CancellationToken).AsTask()).ConfigureAwait(false);
            }

            TestContext.WriteLine(exception.Message);
            TestContext.WriteLine(FormattableString.Invariant(
                $"total_ms={timer.Elapsed.TotalMilliseconds:F1} after_expiry_ms={afterExpiry.TotalMilliseconds:F1} phase_worker_exited=true listener={(port is null ? "never published" : "closed")} scratch_empty=true"));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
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
            CameraAgentKestrelFixture.InstallationVerificationToken, CameraAgentKestrelFixture.LifecycleControlToken
        })
        {
            Assert.IsFalse(message.Contains(privateValue, StringComparison.Ordinal), "A private value escaped into the timeout diagnostic.");
        }
    }

    private sealed class WarmUpExpiry(CancellationTokenSource deadline, bool duringStartup) : IHostedService
    {
        private readonly TaskCompletionSource<long> _expired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<long> Expired => _expired.Task;
        internal Task Exited => _exited.Task;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (!duringStartup)
                return;

            Expire();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _exited.SetResult();
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (!duringStartup)
            {
                Expire();
                _exited.TrySetResult();
            }
            return Task.CompletedTask;
        }

        private void Expire()
        {
            if (_expired.TrySetResult(Stopwatch.GetTimestamp()))
                deadline.Cancel();
        }
    }
}
