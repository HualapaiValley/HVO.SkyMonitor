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
    [DataRow(true, "host creation")]
    [DataRow(false, "host shutdown")]
    public async Task WarmUpExpiryJoinsTheRealHostAndRemovesItsStateAsync(bool expireDuringStartup, string phase)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var scratch = Directory.CreateTempSubdirectory("warm-");
        WarmUpExpiry? phaseProbe = null;
        var timer = Stopwatch.StartNew();
        try
        {
            var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                CameraAgentBrowserAcceptanceTests.WarmUpCenteredCaptureAsync(
                    scratch.FullName, services => services.AddSingleton<IHostedService>(provider =>
                        phaseProbe = new WarmUpExpiry(provider, deadline, expireDuringStartup)),
                    null, deadline.Token, TestContext.CancellationToken)).ConfigureAwait(false);

            Assert.IsNotNull(phaseProbe);
            Assert.IsNotNull(phaseProbe.ExpiredAt);
            var afterExpiry = Stopwatch.GetElapsedTime(phaseProbe.ExpiredAt.Value);
            Assert.IsLessThan(TimeSpan.FromSeconds(10), afterExpiry);
            Assert.IsTrue(phaseProbe.CancellationObserved);
            Assert.AreEqual($"VirtualSky warm-up {phase} expired with pending camera {CenteredOperationsFixture.CameraId}.",
                exception.Message);
            AssertPublicDiagnostic(exception.Message, scratch.FullName);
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

            TestContext.WriteLine(exception.Message);
            TestContext.WriteLine(FormattableString.Invariant(
                $"total_ms={timer.Elapsed.TotalMilliseconds:F1} after_expiry_ms={afterExpiry.TotalMilliseconds:F1} phase_canceled_and_joined=true listener=bound_then_refused capture_worker_completed=true host_disposed=true application_stopped={phaseProbe.ApplicationStopped.IsCancellationRequested} scratch_empty=true diagnostic_private_values=0"));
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
            CameraAgentKestrelFixture.NonOwnerEmail, CameraAgentKestrelFixture.NonOwnerPassword,
            CameraAgentKestrelFixture.InstallationVerificationToken, CameraAgentKestrelFixture.LifecycleControlToken
        })
        {
            Assert.IsFalse(message.Contains(privateValue, StringComparison.Ordinal), "A private value escaped into the timeout diagnostic.");
        }
    }

    private sealed class WarmUpExpiry(IServiceProvider services, CancellationTokenSource deadline, bool duringStartup) : IHostedService, IDisposable
    {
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
