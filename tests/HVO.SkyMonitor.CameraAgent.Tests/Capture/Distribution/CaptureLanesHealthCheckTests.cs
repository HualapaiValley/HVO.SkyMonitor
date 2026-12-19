using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using Microsoft.Extensions.Time.Testing;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Capture.Distribution")]
public sealed class CaptureLanesHealthCheckTests
{
    private static readonly string[] ExpectedDataKeys =
    [
        "Availability", "LaneCount", "PendingCount", "PendingBytes", "LeasedCount", "QuarantineCount", "Reason",
        "RequiredQuarantinedLaneCount", "RequiredPressureLaneCount", "RequiredProcessingQuarantineCount", "OperationalFailureCount",
        "LiveOldestQueueAgeSeconds", "LiveAdmissionThrottled", "LiveCadenceWarning"
    ];

    [TestMethod]
    public async Task LiveQueueWarningHoldsAdmissionUntilTheLowerWatermark()
    {
        var now = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        var clock = new DurableCaptureDistributionTests.MutableTimeProvider(now);
        var state = new CaptureLaneState(clock, Options.Create(new CameraAgentHostOptions
        {
            ProcessingGraphs = new ProcessingGraphExecutionOptions
            {
                LiveMaximumQueueAgeSeconds = 100,
                LiveQueueAgeWarningFraction = 0.6
            }
        }));
        var check = new CaptureLanesHealthCheck(state);

        SetAge(59);
        Assert.IsNull(state.LiveAdmissionRelease);
        SetAge(60);
        var release = state.LiveAdmissionRelease;
        Assert.IsNotNull(release);
        var result = await check.CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Degraded, result.Status);
        Assert.AreEqual("live-queue-age-pressure", result.Data["Reason"]);
        Assert.AreEqual(60d, result.Data["LiveOldestQueueAgeSeconds"]);
        Assert.AreEqual(true, result.Data["LiveAdmissionThrottled"]);

        SetAge(45);
        Assert.AreSame(release, state.LiveAdmissionRelease);
        Assert.IsFalse(release.IsCompleted);
        SetAge(44);
        Assert.IsTrue(release.IsCompletedSuccessfully);
        Assert.IsNull(state.LiveAdmissionRelease);
        Assert.AreEqual(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false)).Status);

        void SetAge(int age) => state.Update([
            new CaptureLaneBacklog("standard", true, 1, 4, now, 0, 0, 0, OldestUnstartedLiveUtc: now.AddSeconds(-age))
        ]);
    }

    [TestMethod]
    public async Task ThreeLongConsecutiveExecutionsWarnAcrossTheIdleWindowAndRecover()
    {
        var clock = new FakeTimeProvider();
        var state = new CaptureLaneState(clock, Options.Create(new CameraAgentHostOptions()));
        state.Update([]);
        var cadence = TimeSpan.FromSeconds(20);
        var slow = TimeSpan.FromSeconds(110);
        var fast = TimeSpan.FromSeconds(10);

        for (var sample = 0; sample < 3; sample++)
        {
            state.BeginLiveExecution(cadence, CaptureCadenceMode.MinimumStartInterval);
            clock.Advance(slow);
            state.Update([]); // An unrelated backlog refresh while Live execution is active.
            Assert.IsFalse(state.Snapshot.LiveCadenceWarning);
            state.EndLiveExecution(slow);
        }

        var result = await new CaptureLanesHealthCheck(state).CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Degraded, result.Status);
        Assert.AreEqual("live-cadence-warning", result.Data["Reason"]);
        Assert.AreEqual(5.5d, result.Data["LiveExecutionCadenceRatio"]);
        Assert.IsNull(state.LiveAdmissionRelease);

        Complete(fast);
        Complete(fast);
        Assert.IsTrue(state.Snapshot.LiveCadenceWarning);
        Complete(fast);
        Assert.AreEqual(CaptureLaneAvailability.Healthy, state.Snapshot.Availability);

        void Complete(TimeSpan duration)
        {
            state.BeginLiveExecution(cadence, CaptureCadenceMode.MinimumStartInterval);
            clock.Advance(duration);
            state.EndLiveExecution(duration);
        }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Start after idle without an intervening refresh")]
    [DataRow(true, DisplayName = "Backlog refresh during idle")]
    public void IdleTimeBetweenExecutionsResetsTheStreak(bool refresh)
    {
        var clock = new FakeTimeProvider();
        var state = new CaptureLaneState(clock, Options.Create(new CameraAgentHostOptions()));
        state.Update([]);
        var cadence = TimeSpan.FromSeconds(20);
        Complete();
        Complete();
        clock.Advance(TimeSpan.FromSeconds(101));
        if (refresh)
        {
            state.Update([]);
            Assert.IsNull(state.Snapshot.LiveExecutionCadenceRatio);
        }
        Complete();
        Assert.IsFalse(state.Snapshot.LiveCadenceWarning);
        Complete();
        Complete();
        Assert.IsTrue(state.Snapshot.LiveCadenceWarning);

        void Complete()
        {
            state.BeginLiveExecution(cadence, CaptureCadenceMode.MinimumStartInterval);
            var duration = TimeSpan.FromSeconds(18);
            clock.Advance(duration);
            state.EndLiveExecution(duration);
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(20)]
    public void ContinuousCaptureClearsTheRatioRegardlessOfTheNominalInterval(int seconds)
    {
        var state = new CaptureLaneState(new FakeTimeProvider(), Options.Create(new CameraAgentHostOptions()));
        state.Update([]);
        for (var sample = 0; sample < 3; sample++)
        {
            state.BeginLiveExecution(TimeSpan.FromSeconds(20), CaptureCadenceMode.MinimumStartInterval);
            state.EndLiveExecution(TimeSpan.FromSeconds(25));
        }
        Assert.IsTrue(state.Snapshot.LiveCadenceWarning);

        for (var sample = 0; sample < 3; sample++)
        {
            state.BeginLiveExecution(TimeSpan.FromSeconds(seconds), CaptureCadenceMode.Continuous);
            state.EndLiveExecution(TimeSpan.FromSeconds(110));
        }

        Assert.IsFalse(state.Snapshot.LiveCadenceWarning);
        Assert.IsNull(state.Snapshot.LiveExecutionCadenceRatio);
    }

    [TestMethod]
    public void CancellationInterruptsTheCadenceStreakAndLeavesTheSamplerReady()
    {
        var clock = new FakeTimeProvider();
        var state = new CaptureLaneState(clock, Options.Create(new CameraAgentHostOptions()));
        state.Update([]);
        var cadence = TimeSpan.FromSeconds(20);
        Complete();
        Complete();
        state.BeginLiveExecution(cadence, CaptureCadenceMode.MinimumStartInterval);
        clock.Advance(TimeSpan.FromSeconds(110));
        state.EndLiveExecution(null);

        Complete();
        Complete();
        Assert.IsFalse(state.Snapshot.LiveCadenceWarning);
        Complete();
        Assert.IsTrue(state.Snapshot.LiveCadenceWarning);

        void Complete()
        {
            state.BeginLiveExecution(cadence, CaptureCadenceMode.MinimumStartInterval);
            clock.Advance(cadence);
            state.EndLiveExecution(cadence);
        }
    }

    [TestMethod]
    public async Task ActiveProjectedSceneHoldWarnsBeforeQueueExpiryAndRecoversOnRelease()
    {
        var clock = new FakeTimeProvider();
        using var lifecycle = new ProjectedSceneStageLifecycleCoordinator(clock);
        var state = new CaptureLaneState(clock, Options.Create(new CameraAgentHostOptions
        {
            ProcessingGraphs = new ProcessingGraphExecutionOptions { LiveMaximumQueueAgeSeconds = 40 }
        }), lifecycle);
        state.Update([]);
        var check = new CaptureLanesHealthCheck(state);

        using (await lifecycle.AcquireReconciliationLeaseAsync(CancellationToken.None).ConfigureAwait(false))
        {
            clock.Advance(TimeSpan.FromSeconds(19));
            Assert.AreEqual(HealthStatus.Healthy, (await check.CheckHealthAsync(new()).ConfigureAwait(false)).Status);
            clock.Advance(TimeSpan.FromSeconds(1));
            var stalled = await check.CheckHealthAsync(new()).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Degraded, stalled.Status);
            Assert.AreEqual("projected-scene-gate-pressure", stalled.Data["Reason"]);
            Assert.AreEqual(20d, stalled.Data["ProjectedSceneGateActiveHoldSeconds"]);
            Assert.AreEqual(0d, stalled.Data["ProjectedSceneGateSeconds"]);
            Assert.IsNull(state.LiveAdmissionRelease);

            state.Update([new CaptureLaneBacklog("standard", true, 1, 4, clock.GetUtcNow(), 0, 0, 1)]);
            var quarantine = await check.CheckHealthAsync(new()).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Unhealthy, quarantine.Status);
            Assert.AreEqual("required-quarantine", quarantine.Data["Reason"]);

            state.SetUnhealthy("lane-worker-failed", "standard");
            var failed = await check.CheckHealthAsync(new()).ConfigureAwait(false);
            Assert.AreEqual(HealthStatus.Unhealthy, failed.Status);
            Assert.AreEqual("lane-worker-failed", failed.Data["Reason"]);
            state.ClearUnhealthy("lane-worker-failed", "standard");
            state.Update([]);
        }

        var recovered = await check.CheckHealthAsync(new()).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Healthy, recovered.Status);
        Assert.AreEqual(0d, recovered.Data["ProjectedSceneGateActiveHoldSeconds"]);
        Assert.AreEqual(20d, recovered.Data["ProjectedSceneGateSeconds"]);
    }

    [TestMethod]
    public async Task RequiredQuarantineIsUnhealthyAndOptionalPressureIsDegraded()
    {
        var options = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = "raw",
            CaptureDistribution = new CaptureDistributionOptions
            {
                OptionalMaximumPendingCount = 2
            }
        });
        var state = new CaptureLaneState(TimeProvider.System, options);
        var check = new CaptureLanesHealthCheck(state);
        state.Update([new CaptureLaneBacklog("secondary", false, 2, 8, DateTimeOffset.UtcNow, 0, 0, 0)]);

        var degraded = await check.CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);

        Assert.AreEqual(HealthStatus.Degraded, degraded.Status);
        state.Update([new CaptureLaneBacklog("standard", true, 1, 4, DateTimeOffset.UtcNow, 0, 0, 1)]);
        var unhealthy = await check.CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.AreEqual("required-quarantine", unhealthy.Data["Reason"]);
        Assert.AreEqual(1, unhealthy.Data["RequiredQuarantinedLaneCount"]);
        Assert.AreEqual(0, unhealthy.Data["RequiredPressureLaneCount"]);
        Assert.AreEqual(1L, unhealthy.Data["RequiredProcessingQuarantineCount"]);
        CollectionAssert.AreEquivalent(
            ExpectedDataKeys,
            unhealthy.Data.Keys.ToArray());
        Assert.IsFalse(CaptureLanePressureMath.IsAtOrAbovePercentage(
            long.MaxValue / 2, long.MaxValue, 80));
        Assert.IsTrue(CaptureLanePressureMath.IsAtOrAbovePercentage(
            long.MaxValue - 1, long.MaxValue, 80));
        Assert.IsTrue(CaptureLanePressureMath.ExceedsAfterAdding(
            long.MaxValue - 1, 2, long.MaxValue));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RequiredPressureIsReportedEvenWhenAQuarantineExists(bool sameLane)
    {
        var state = new CaptureLaneState(TimeProvider.System, Options.Create(new CameraAgentHostOptions()));
        state.Update([
            new CaptureLaneBacklog("standard", true, 1, 4, DateTimeOffset.UtcNow, 0, 0, sameLane ? 1 : 0, PressureLevel: 2),
            new CaptureLaneBacklog("optional", false, 1, 4, DateTimeOffset.UtcNow, 0, 0, 1)
        ]);

        var result = await new CaptureLanesHealthCheck(state).CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);

        Assert.AreEqual(HealthStatus.Unhealthy, result.Status);
        Assert.AreEqual(1, result.Data["RequiredPressureLaneCount"]);
        Assert.AreEqual(sameLane ? 1 : 0, result.Data["RequiredQuarantinedLaneCount"]);
        Assert.AreEqual(sameLane ? 1L : 0L, result.Data["RequiredProcessingQuarantineCount"]);
    }

    [TestMethod]
    [DataRow("lane-worker-failed")]
    [DataRow("lane-claim-failed")]
    [DataRow("lane-state-unavailable")]
    [DataRow("ephemeral-worker-failed")]
    public async Task WorkerOrStateFailurePreservesItsCauseAlongsideQuarantineCounts(string reason)
    {
        var state = new CaptureLaneState(TimeProvider.System, Options.Create(new CameraAgentHostOptions()));
        state.Update([new CaptureLaneBacklog("standard", true, 1, 4, DateTimeOffset.UtcNow, 0, 0, 1)]);
        var lane = reason == "lane-state-unavailable" ? null : "standard";
        state.SetUnhealthy(reason, lane);
        state.Update([new CaptureLaneBacklog("standard", true, 1, 4, DateTimeOffset.UtcNow, 0, 0, 1)]);
        state.ClearUnhealthy(reason, "unrelated");

        var result = await new CaptureLanesHealthCheck(state).CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);

        Assert.AreEqual(HealthStatus.Unhealthy, result.Status);
        Assert.AreEqual(reason, result.Data["Reason"]);
        Assert.AreEqual(1L, result.Data["RequiredProcessingQuarantineCount"]);
        Assert.AreEqual(1, result.Data["OperationalFailureCount"]);

        state.ClearUnhealthy(reason, lane);
        var recovered = await new CaptureLanesHealthCheck(state).CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);
        Assert.AreEqual("required-quarantine", recovered.Data["Reason"]);
        Assert.AreEqual(0, recovered.Data["OperationalFailureCount"]);
    }

    [TestMethod]
    public async Task WorkerRecoveryDoesNotClearAnotherLanesFailure()
    {
        var state = new CaptureLaneState(TimeProvider.System, Options.Create(new CameraAgentHostOptions()));
        state.Update([new CaptureLaneBacklog("standard", true, 1, 4, DateTimeOffset.UtcNow, 0, 0, 1)]);
        state.SetUnhealthy("lane-worker-failed", "standard");
        state.SetUnhealthy("lane-worker-failed", "secondary");
        state.ClearUnhealthy("lane-worker-failed", "standard");

        var result = await new CaptureLanesHealthCheck(state).CheckHealthAsync(new HealthCheckContext()).ConfigureAwait(false);

        Assert.AreEqual("lane-worker-failed", result.Data["Reason"]);
        Assert.AreEqual(1, result.Data["OperationalFailureCount"]);
    }
}
