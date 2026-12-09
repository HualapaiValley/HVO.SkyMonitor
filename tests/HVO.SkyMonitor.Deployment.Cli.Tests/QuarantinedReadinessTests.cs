using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

/// <summary>
/// Backup and upgrade readiness when the only unhealthy checks are a processing-lane quarantine. The predicate is the
/// decision <c>--allow-quarantined-readiness</c> adds; archive checksums are not part of it.
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed partial class QuarantinedReadinessTests
{
    private static readonly ApprovedCatalogContract Catalog = ProductionCatalog.Get(HygV44.CatalogId);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);

    // Bound assertion failures if polling stops scheduling timers.
    private static readonly TimeSpan TestWatchdog = TimeSpan.FromSeconds(10);

    [TestMethod]
    public void TryAccept_LaneQuarantineAndTerminalOutcome_IsReady()
    {
        using var document = JsonDocument.Parse(Health(laneQuarantine: 1, processing: "terminal;processing-quarantine"));

        Assert.IsTrue(QuarantinedReadiness.TryAccept(document.RootElement, Catalog, out var reason), reason);
        Assert.AreEqual(string.Empty, reason);
    }

    [TestMethod]
    public void TryAccept_LaneQuarantineWithoutProcessingFailure_IsReady()
    {
        using var document = JsonDocument.Parse(Health(laneQuarantine: 1, processing: null));

        Assert.IsTrue(QuarantinedReadiness.TryAccept(document.RootElement, Catalog, out _));
    }

    [TestMethod]
    [DataRow(0, "terminal", null)]
    [DataRow(1, "terminal;retry", null)]
    [DataRow(1, "processing-quarantine", null)]
    [DataRow(1, "terminal", "disk-pressure")]
    public void TryAccept_AnyOtherUnhealthyCheck_IsRefused(int quarantine, string? processing, string? other)
    {
        using var document = JsonDocument.Parse(Health(quarantine, processing, other));

        Assert.IsFalse(QuarantinedReadiness.TryAccept(document.RootElement, Catalog, out var reason));
        Assert.IsGreaterThan(0, reason.Length);
    }

    [TestMethod]
    public void TryAccept_CatalogMismatch_IsRefused()
    {
        using var document = JsonDocument.Parse(Health(1, "terminal").Replace("\"4.4\"", "\"4.5\"", StringComparison.Ordinal));

        Assert.IsFalse(QuarantinedReadiness.TryAccept(document.RootElement, Catalog, out var reason));
        StringAssert.Contains(reason, "catalog", StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task WaitForHealth_QuarantineOnly503_SucceedsWhenAllowed()
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        var timeout = TimeSpan.FromSeconds(5);
        using var handler = Script(Health(1, "terminal"));

        await StartHealthWait(CreateClient(handler, clock), timeout, allowQuarantinedReadiness: true)
            .WaitAsync(TestWatchdog);

        await ExpectTimerAsync(clock, timeout);
        Assert.AreEqual(2, handler.RequestCount);

        using var recovering = Script(Health(1, "terminal"), recoveredHealth: Health(0, null));
        var wait = StartHealthWait(CreateClient(recovering, clock), timeout);
        await ExpectTimerAsync(clock, timeout);
        var poll = await ExpectPollAsync(clock, recovering, requests: 2);
        Assert.IsFalse(wait.IsCompleted);
        clock.Advance(poll, PollInterval);
        await wait.WaitAsync(TestWatchdog);
        Assert.AreEqual(4, recovering.RequestCount);
    }

    [TestMethod]
    public async Task WaitForHealth_QuarantineOnly503_StillFailsWithoutTheFlag()
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        using var handler = Script(Health(1, "terminal"));
        var wait = StartHealthWait(CreateClient(handler, clock), HealthTimeout);

        var deadline = await ExpectTimerAsync(clock, HealthTimeout);
        var poll = await ExpectPollAsync(clock, handler, requests: 2);
        var lastMillisecond = TimeSpan.FromMilliseconds(1);
        clock.Advance(poll, PollInterval - lastMillisecond);
        Assert.IsFalse(wait.IsCompleted);
        Assert.AreEqual(2, handler.RequestCount);
        clock.Advance(poll, lastMillisecond);

        await ExpectPollAsync(clock, handler, requests: 4);
        clock.Advance(deadline, HealthTimeout - PollInterval);
        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => wait.WaitAsync(TestWatchdog));

        StringAssert.Contains(failure.Message, "did not become ready", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, handler.RequestCount);
        Assert.AreEqual(4, handler.RequestCount);
    }

    [TestMethod]
    public async Task WaitForHealth_AnotherUnhealthyCheck_FailsWithTheFlag()
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        using var handler = Script(Health(1, "terminal", "disk-pressure"));
        var client = CreateClient(handler, clock);
        var wait = StartHealthWait(client, HealthTimeout, allowQuarantinedReadiness: true);

        var deadline = await ExpectTimerAsync(clock, HealthTimeout);
        await ExpectPollAsync(clock, handler, requests: 2);
        clock.Advance(deadline, HealthTimeout);
        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => wait.WaitAsync(TestWatchdog));

        StringAssert.Contains(failure.Message, "disk-pressure", StringComparison.Ordinal);
        Assert.AreEqual(2, handler.RequestCount);

        using var cancellation = new CancellationTokenSource();
        var canceledWait = StartHealthWait(client, HealthTimeout, allowQuarantinedReadiness: true, cancellationToken: cancellation.Token);
        await ExpectTimerAsync(clock, HealthTimeout);
        var pending = await ExpectPollAsync(clock, handler, requests: 4);
        await cancellation.CancelAsync();

        var canceled = await Assert.ThrowsAsync<OperationCanceledException>(() => canceledWait.WaitAsync(TestWatchdog));
        Assert.AreEqual(cancellation.Token, canceled.CancellationToken);
        clock.Advance(pending, PollInterval);
        Assert.AreEqual(4, handler.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitForHealth_DiskPressureNamesFailingCheckAfterALongHealthReport(bool allowQuarantinedReadiness)
    {
        const string secret = "health-report-test-credential";
        var report = JsonNode.Parse(Health(0, null, "disk-pressure"))!;
        report["checks"]!.AsArray().Insert(0, JsonSerializer.SerializeToNode(new
        {
            name = $"broken\u001b[31m\t token=\"{secret}\"",
            status = "Unhealthy"
        }));
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        using var handler = Script(report.ToJsonString());
        var wait = StartHealthWait(CreateClient(handler, clock), HealthTimeout, allowQuarantinedReadiness);

        var deadline = await ExpectTimerAsync(clock, HealthTimeout);
        await ExpectPollAsync(clock, handler, requests: 2);
        clock.Advance(deadline, HealthTimeout);

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => wait.WaitAsync(TestWatchdog));
        StringAssert.Contains(failure.Message, "Unhealthy checks: broken", StringComparison.Ordinal);
        StringAssert.Contains(failure.Message, "disk-pressure", StringComparison.Ordinal);
        Assert.IsFalse(failure.Message.Contains(secret, StringComparison.Ordinal), failure.Message);
        Assert.IsFalse(failure.Message.Any(char.IsControl), failure.Message);
    }

    [TestMethod]
    public async Task WaitForHealth_DeadlineCancelsNextProbe_PreservesDiskPressureDiagnostic()
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        var probeStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ScriptedHandler(async (request, count, token) =>
        {
            if (count == 4)
            {
                Assert.AreEqual("/health", request.RequestUri!.AbsolutePath);
                var responseDelay = Task.Delay(Timeout.InfiniteTimeSpan, token);
                probeStarted.SetResult(token);
                await responseDelay;
            }

            return count switch
            {
                1 or 3 => new HttpResponseMessage(HttpStatusCode.OK),
                2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent(Health(0, null, "disk-pressure"))
                },
                _ => throw new AssertFailedException("Unexpected readiness probe.")
            };
        });
        var wait = StartHealthWait(CreateClient(handler, clock), HealthTimeout);

        var deadline = await ExpectTimerAsync(clock, HealthTimeout);
        var poll = await ExpectPollAsync(clock, handler, requests: 2);
        clock.Advance(poll, PollInterval);
        var probeToken = await probeStarted.Task.WaitAsync(TestWatchdog);
        Assert.IsFalse(probeToken.IsCancellationRequested);
        clock.Advance(deadline, HealthTimeout - PollInterval);

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => wait.WaitAsync(TestWatchdog));
        Assert.IsTrue(probeToken.IsCancellationRequested);
        Assert.AreEqual(4, handler.RequestCount);
        StringAssert.Contains(failure.Message, "Unhealthy checks: disk-pressure.", StringComparison.Ordinal);
        StringAssert.Contains(failure.Message, "HTTP 503", StringComparison.Ordinal);
        StringAssert.Contains(failure.Message, "Check the affected volume and free space or grow it if capacity is low.", StringComparison.Ordinal);
        Assert.DoesNotContain("No complete health report was received.", failure.Message);
    }

    [TestMethod]
    [DataRow("catalog-mismatch", "CameraAgent readiness report or catalog identity does not match the instance.")]
    [DataRow("http-error", "CameraAgent /alive returned HTTP 200 and /health returned HTTP 502.")]
    [DataRow("invalid-json", "invalid start of a value")]
    [DataRow("no-unhealthy-checks", "CameraAgent /health returned HTTP 503.")]
    [DataRow("transport-error", "The health connection failed.")]
    [DataRow("probe-timeout", "A CameraAgent health probe timed out.")]
    public async Task WaitForHealth_LaterProbeWithoutUnhealthyChecks_ClearsDiskPressureDiagnostic(string finalProbe, string expected)
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        using var handler = new ScriptedHandler((_, count, _) => Task.FromResult(count switch
        {
            1 or 3 => new HttpResponseMessage(HttpStatusCode.OK),
            2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(Health(0, null, "disk-pressure"))
            },
            4 => finalProbe switch
            {
                "catalog-mismatch" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Health(0, null).Replace("\"4.4\"", "\"4.5\"", StringComparison.Ordinal))
                },
                "http-error" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                "invalid-json" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("x") },
                "no-unhealthy-checks" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(Health(0, null)) },
                "transport-error" => throw new HttpRequestException("The health connection failed."),
                "probe-timeout" => throw new TaskCanceledException(),
                _ => throw new AssertFailedException("Unexpected final probe.")
            },
            _ => throw new AssertFailedException("Unexpected readiness probe.")
        }));
        var wait = StartHealthWait(CreateClient(handler, clock), HealthTimeout);

        var deadline = await ExpectTimerAsync(clock, HealthTimeout);
        var poll = await ExpectPollAsync(clock, handler, requests: 2);
        clock.Advance(poll, PollInterval);
        await ExpectPollAsync(clock, handler, requests: 4);
        clock.Advance(deadline, HealthTimeout - PollInterval);

        var failure = await Assert.ThrowsExactlyAsync<InstallerException>(() => wait.WaitAsync(TestWatchdog));
        StringAssert.Contains(failure.Message, expected, StringComparison.Ordinal);
        Assert.DoesNotContain("disk-pressure", failure.Message);
        Assert.DoesNotContain("free space or grow it", failure.Message);
    }

    [TestMethod]
    public async Task WaitForHealth_DeploymentLocationDeferredThenReady_RequiresSuccessfulSemanticHealth()
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        using var handler = new ScriptedHandler((_, count, _) => Task.FromResult(count switch
        {
            2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(Health(0, null, "deployment-location"))
            },
            4 => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Health(0, null))
            },
            1 or 3 => new HttpResponseMessage(HttpStatusCode.OK),
            _ => throw new AssertFailedException("Unexpected readiness probe.")
        }));
        var wait = StartHealthWait(CreateClient(handler, clock), HealthTimeout);

        await ExpectTimerAsync(clock, HealthTimeout);
        var poll = await ExpectPollAsync(clock, handler, requests: 2);
        Assert.IsFalse(wait.IsCompleted);
        clock.Advance(poll, PollInterval);

        await wait.WaitAsync(TestWatchdog);
        Assert.AreEqual(4, handler.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitForHealth_InFlightProbeHonorsDeadlineAndCallerCancellation(bool cancel)
    {
        var clock = new ManualTimerTimeProvider(TestWatchdog);
        var timeout = TimeSpan.FromMilliseconds(200);
        var probeStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ScriptedHandler(async (_, _, token) =>
        {
            var responseDelay = Task.Delay(Timeout.InfiniteTimeSpan, token);
            probeStarted.SetResult(token);
            await responseDelay;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var caller = new CancellationTokenSource();
        var pending = StartHealthWait(CreateClient(handler, clock), timeout, cancellationToken: caller.Token);
        var deadline = await ExpectTimerAsync(clock, timeout);
        var probeToken = await probeStarted.Task.WaitAsync(TestWatchdog);
        Assert.IsFalse(pending.IsCompleted);

        if (cancel)
        {
            await caller.CancelAsync();
            Assert.IsTrue(probeToken.IsCancellationRequested, "Caller cancellation must cancel the in-flight probe.");
            var canceled = await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TestWatchdog));
            Assert.AreEqual(caller.Token, canceled.CancellationToken);
        }
        else
        {
            var lastMillisecond = TimeSpan.FromMilliseconds(1);
            clock.Advance(deadline, timeout - lastMillisecond);
            Assert.IsFalse(probeToken.IsCancellationRequested);
            Assert.IsFalse(pending.IsCompleted);
            clock.Advance(deadline, lastMillisecond);
            Assert.IsTrue(probeToken.IsCancellationRequested, "The readiness deadline must cancel the in-flight probe.");

            var exception = await Assert.ThrowsExactlyAsync<InstallerException>(() => pending.WaitAsync(TestWatchdog));
            StringAssert.Contains(exception.Message, "did not become ready within", StringComparison.Ordinal);
        }

        Assert.AreEqual(1, handler.RequestCount);
    }

    [TestMethod]
    public void Flags_AreAttestationsAndDoNotChangeTheJournaledRequest()
    {
        var id = Guid.Parse("0e4af399-9984-48eb-b119-27ac3e327756");
        var plain = new LifecycleRequest(LifecycleOperationKind.Backup, id, "/var/lib/hvo-sky", false, false, false);
        var flagged = plain with { AllowQuarantinedReadiness = true, Abort = true };

        Assert.AreEqual(plain.ComputeRequestSha256(), flagged.ComputeRequestSha256());
    }

    [TestMethod]
    public void Parse_BackupAdmitsTheFlags_AndOtherCommandsDoNotTakeAbort()
    {
        var id = Guid.NewGuid().ToString("D");
        var parsed = (LifecycleRequest)CommandLine.ParseCommand(
            ["cameraagent", "backup", "--instance-id", id, "--product-root", "/srv/hvo/product", "--abort", "--allow-quarantined-readiness"],
            allowTestProductRoot: true);

        Assert.IsTrue(parsed.Abort);
        Assert.IsTrue(parsed.AllowQuarantinedReadiness);
        var refused = Assert.ThrowsExactly<InstallUsageException>(() => CommandLine.ParseCommand(
            ["cameraagent", "upgrade", "--instance-id", id, "--product-root", "/srv/hvo/product",
                "--image-ref", $"sha256:{new string('a', 64)}", "--abort"],
            allowTestProductRoot: true));
        StringAssert.Contains(refused.Message, "--abort", StringComparison.Ordinal);
        var unknown = Assert.ThrowsExactly<InstallUsageException>(() => CommandLine.ParseCommand(
            ["catalog", "install", "--catalog-bundle", "/srv/hvo/bundle", "--product-root", "/srv/hvo/product", "--allow-quarantined-readiness"],
            allowTestProductRoot: true));
        StringAssert.Contains(unknown.Message, "'--allow-quarantined-readiness'", StringComparison.Ordinal);
    }

    private static OwnerBootstrapClient CreateClient(ScriptedHandler handler, TimeProvider clock)
        => new(new Uri("http://camera.invalid"), handler, protectedReadTimeout: null, timeProvider: clock);

    // A missing poll delay can make the client retry synchronously before returning a task.
    private static Task StartHealthWait(
        OwnerBootstrapClient client, TimeSpan timeout, bool allowQuarantinedReadiness = false,
        CancellationToken cancellationToken = default)
        => Task.Run(
            () => client.WaitForHealthAsync(Catalog, cancellationToken, timeout, allowQuarantinedReadiness),
            cancellationToken);

    private static async Task<ManualTimerTimeProvider.ScheduledTimer> ExpectPollAsync(
        ManualTimerTimeProvider clock, ScriptedHandler handler, int requests)
    {
        var poll = await ExpectTimerAsync(clock, PollInterval);
        Assert.AreEqual(requests, handler.RequestCount);
        return poll;
    }

    private static async Task<ManualTimerTimeProvider.ScheduledTimer> ExpectTimerAsync(
        ManualTimerTimeProvider clock, TimeSpan delay)
    {
        var timer = await clock.NextTimerAsync();
        Assert.AreEqual(delay, timer.Due - clock.GetUtcNow());
        return timer;
    }

    private static ScriptedHandler Script(string unavailableHealth, string? recoveredHealth = null)
        => new((request, count, _) =>
        {
            // Bound the worker's retries even if it never schedules a poll timer.
            Assert.IsLessThanOrEqualTo(4, count, "Unexpected readiness probe.");
            var isAlive = count % 2 == 1;
            Assert.AreEqual(isAlive ? "/alive" : "/health", request.RequestUri!.AbsolutePath);
            var recovered = count > 2 ? recoveredHealth : null;
            var status = isAlive || recovered is not null ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable;
            var body = isAlive ? """{"status":"Healthy"}""" : recovered ?? unavailableHealth;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

    private static string Health(int laneQuarantine, string? processing, string? other = null)
    {
        var laneStatus = laneQuarantine > 0 ? "Unhealthy" : "Healthy";
        var laneDescription = laneQuarantine > 0
            ? QuarantinedReadiness.LaneDescription
            : "Capture lanes are accepting and draining work.";
        var checks = new StringBuilder()
            .Append("{\"name\":\"catalog\",\"status\":\"Healthy\",\"description\":\"Catalog matches.\",\"data\":{\"CatalogId\":\"hyg-v44-production\",\"CatalogVersion\":\"4.4\",\"SchemaVersion\":\"3\",\"PreprocessingVersion\":\"4\",\"RowCount\":119613,\"PackageVersion\":\"hyg-v4.4-p4-s3-r1\"}},")
            .Append("{\"name\":\"capture-lanes\",\"status\":\"").Append(laneStatus)
            .Append("\",\"description\":\"").Append(laneDescription)
            .Append("\",\"data\":{\"Availability\":\"").Append(laneStatus)
            .Append("\",\"LaneCount\":1,\"PendingCount\":0,\"PendingBytes\":0,\"LeasedCount\":0,\"QuarantineCount\":")
            .Append(laneQuarantine.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(",\"Reason\":\"required-quarantine\",\"RequiredQuarantinedLaneCount\":1,\"RequiredPressureLaneCount\":0,\"OperationalFailureCount\":0,\"RequiredProcessingQuarantineCount\":")
            .Append(laneQuarantine.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append("}},{\"name\":\"capture-admission\",\"status\":\"Healthy\",\"description\":\"Capture admission is intentionally paused.\",\"data\":{\"State\":\"Paused\",\"Version\":14,\"IsInitialized\":true}}");
        if (processing is null)
        {
            checks.Append(",{\"name\":\"capture-processing\",\"status\":\"Healthy\",\"description\":\"Capture processing is completing durable graphs.\",\"data\":{\"Availability\":\"Healthy\",\"PendingCount\":0,\"RetryCount\":0,\"TerminalCount\":0,\"OldestPendingAgeSeconds\":0,\"Reason\":\"completed\"}}");
        }
        else
        {
            checks.Append(",{\"name\":\"capture-processing\",\"status\":\"Unhealthy\",\"description\":\"")
                .Append(QuarantinedReadiness.ProcessingDescription)
                .Append("\",\"data\":{\"Availability\":\"Unhealthy\",\"PendingCount\":0,\"RetryCount\":0,\"TerminalCount\":1,\"LaneQuarantineTerminalCount\":1,\"ProcessingQuarantineCount\":")
                .Append(processing.Contains("processing-quarantine", StringComparison.Ordinal) ? "1" : "0")
                .Append(",\"MissingProductCount\":0,\"DurableStateUnavailable\":false,\"ReconciliationFailed\":false,\"ReplayTerminalCount\":0,\"ReplayRetryCount\":0,\"OldestPendingAgeSeconds\":0,\"Reason\":\"")
                .Append(processing)
                .Append("\"}}");
        }
        if (other is not null)
        {
            checks.Append(",{\"name\":\"").Append(other)
                .Append("\",\"status\":\"Unhealthy\",\"description\":\"Unrelated failure.\",\"data\":null}");
        }
        var status = laneQuarantine > 0 || processing is not null || other is not null ? "Unhealthy" : "Healthy";
        return "{\"status\":\"" + status + "\",\"checks\":[" + checks + "]}";
    }
}
