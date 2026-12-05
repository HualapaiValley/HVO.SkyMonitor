using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using static HVO.SkyMonitor.CameraAgent.Tests.Transients.SqliteTransientCandidateJournalTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Transients")]
[DoNotParallelize]
public sealed class TransientLanePressureTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimeCountExemptsOnlyTwoOptionalHistoryFrames(bool required)
    {
        using var fixture = await Fixture.CreateAsync(new CaptureDistributionOptions
        { RequiredMaximumPendingCount = 1, OptionalMaximumPendingCount = 1 }, required).ConfigureAwait(false);
        var runtime = fixture.CreateRuntimeStore();
        for (var sequence = 1; sequence <= 3; sequence++)
        {
            await KeepHistoryAsync(fixture, runtime, sequence).ConfigureAwait(false);
            var waiting = required ? sequence : Math.Max(0, sequence - 2);
            var custody = await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false);
            Assert.AreEqual((long)sequence, custody.ActiveCount);
            Assert.AreEqual(sequence * 100L, custody.HeldSourceBytes);
            Assert.AreEqual(waiting == 0 ? 0 : 2, custody.PressureLevel);
            var operations = await fixture.ReadTransientLaneSnapshotAsync().ConfigureAwait(false);
            Assert.AreEqual((long)waiting, operations.PendingCount);
            Assert.AreEqual(sequence * 100L, operations.PendingBytes);
            Assert.AreEqual(sequence <= 2 ? null : custody.OldestCreatedUtc, operations.OldestPendingUtc);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimeAgeChecksWaitingWorkInsteadOfRecentHistory(bool required)
    {
        using var fixture = await Fixture.CreateAsync(required: required).ConfigureAwait(false);
        var runtime = fixture.CreateRuntimeStore();
        await KeepHistoryAsync(fixture, runtime, 1).ConfigureAwait(false);
        await KeepHistoryAsync(fixture, runtime, 2).ConfigureAwait(false);
        var custody = await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false);
        Assert.IsNotNull(custody.OldestCreatedUtc);
        using var later = fixture.CreateRuntimeStoreAt(custody.OldestCreatedUtc.Value.AddMinutes(custody.MaximumOldestAgeMinutes + 60));
        await later.RetireBeforeAsync("agent", 0, default).ConfigureAwait(false);
        var afterIdle = await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false);
        Assert.AreEqual(0, afterIdle.PressureLevel);
        Assert.AreEqual(custody.OldestCreatedUtc, afterIdle.OldestCreatedUtc);
        Assert.AreEqual(200L, afterIdle.HeldSourceBytes);

        await StageAndCompleteDispatchAsync(fixture, 3).ConfigureAwait(false);
        await later.RetireBeforeAsync("agent", 0, default).ConfigureAwait(false);
        Assert.AreEqual(2, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel,
            "The same elapsed time must still trigger pressure for a waiting stage.");
    }

    [TestMethod]
    public async Task RetainedBytesStillFillTheCapAndBlockANewCandidateSource()
    {
        using var fixture = await Fixture.CreateAsync(new CaptureDistributionOptions { OptionalMaximumPendingBytes = 200 }).ConfigureAwait(false);
        var runtime = fixture.CreateRuntimeStore();
        await KeepHistoryAsync(fixture, runtime, 1).ConfigureAwait(false);
        Assert.AreEqual(0, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel);
        await KeepHistoryAsync(fixture, runtime, 2).ConfigureAwait(false);
        Assert.AreEqual(2, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel);
        var source = await fixture.AddRawSourceAsync(3, 100).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(() => fixture.Journal.ReserveAsync(
            Fixture.CreateReservation(source), default).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task RuntimePressureIncludesDispatchesNotYetStaged()
    {
        using var fixture = await Fixture.CreateAsync(new CaptureDistributionOptions { OptionalMaximumPendingCount = 2 }).ConfigureAwait(false);
        var runtime = fixture.CreateRuntimeStore();
        await KeepHistoryAsync(fixture, runtime, 1).ConfigureAwait(false);
        _ = await fixture.CreateLaneContextAsync(2, 100).ConfigureAwait(false);
        _ = await fixture.CreateLaneContextAsync(3, 100).ConfigureAwait(false);
        await runtime.RetireBeforeAsync("agent", 0, default).ConfigureAwait(false);
        var custody = await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false);
        Assert.AreEqual(1L, custody.ActiveCount);
        Assert.AreEqual(2, custody.PressureLevel);
        var operations = await fixture.ReadTransientLaneSnapshotAsync().ConfigureAwait(false);
        Assert.AreEqual(2L, operations.PendingCount);
        Assert.AreEqual(300L, operations.PendingBytes);
    }

    [TestMethod]
    public async Task StagedCaptureWithActiveDispatchCountsOnce()
    {
        using var fixture = await Fixture.CreateAsync(new CaptureDistributionOptions { OptionalMaximumPendingCount = 2 }).ConfigureAwait(false);
        var context = await fixture.CreateLaneContextAsync(1, 100).ConfigureAwait(false);
        await fixture.Journal.StageCaptureAsync(context, default).ConfigureAwait(false);

        var custody = await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false);
        Assert.AreEqual(0, custody.PressureLevel, "One leased dispatch and its staged capture must stay below the two-item limit.");
        var operations = await fixture.ReadTransientLaneSnapshotAsync().ConfigureAwait(false);
        Assert.AreEqual(1L, operations.LeasedCount);
        Assert.AreEqual(1L, operations.PendingCount);
        Assert.AreEqual(100L, operations.PendingBytes);
    }

    [TestMethod]
    public async Task ReservationReplacesOnlyAStageChargedToPressure()
    {
        using var fixture = await Fixture.CreateAsync(new CaptureDistributionOptions { OptionalMaximumPendingCount = 1 }).ConfigureAwait(false);
        using var runtime = fixture.CreateRuntimeStore();
        await KeepHistoryAsync(fixture, runtime, 1).ConfigureAwait(false);
        await StageAndCompleteDispatchAsync(fixture, 2).ConfigureAwait(false);
        var frames = await runtime.LoadWindowAsync("agent", 2, [-1, 0], default).ConfigureAwait(false);

        var historyReservation = Fixture.CreateReservation(frames[-1].Source);
        await Assert.ThrowsExactlyAsync<TransientCandidateJournalCapacityException>(
            () => fixture.Journal.ReserveAsync(historyReservation, default).AsTask()).ConfigureAwait(false);
        Assert.AreEqual(0L, await fixture.ScalarLongAsync("SELECT COUNT(*) FROM transient_candidates;").ConfigureAwait(false));

        var waitingReservation = Fixture.CreateReservation(frames[0].Source);
        var reserved = await fixture.Journal.ReserveAsync(waitingReservation, default).ConfigureAwait(false);
        Assert.AreEqual(TransientCandidateReservationDisposition.Created, reserved.Disposition);
        Assert.AreEqual(1L, await fixture.ScalarLongAsync(
            "SELECT COUNT(*) FROM transient_capture_work WHERE state = 'candidate_persisted';").ConfigureAwait(false));
    }

    [TestMethod]
    public async Task OptionalHardLatchClearsOnStartupWhenOnlyIdleHistoryRemainsBelowByteCap()
    {
        // Two 100-byte history frames = 200 bytes (>= 80% of 240 = 192 bytes, < 240 byte ceiling).
        using var fixture = await Fixture.CreateAsync(new CaptureDistributionOptions
        {
            OptionalMaximumPendingCount = 8,
            OptionalMaximumPendingBytes = 240,
            PressureRecoveryPercent = 80
        }).ConfigureAwait(false);
        using var runtime = fixture.CreateRuntimeStore();
        await KeepHistoryAsync(fixture, runtime, 1).ConfigureAwait(false);
        await KeepHistoryAsync(fixture, runtime, 2).ConfigureAwait(false);

        // Simulate a persisted hard-pressure latch left on disk from an earlier burst/tightening.
        await fixture.ExecuteAsync("UPDATE capture_lane_definitions SET pressure_state = 2 WHERE lane_name = 'transient';")
            .ConfigureAwait(false);
        Assert.AreEqual(2, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel);

        // Reopening the runtime store must heal the stale hard latch to warning (1) when zero active work remains.
        using var restarted = fixture.CreateRuntimeStore();
        await restarted.InitializeAsync(default).ConfigureAwait(false);
        Assert.AreEqual(1, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel);

        // When an active waiting stage exists (count > 0), the hard latch at >= 80% must remain latched.
        await StageAndCompleteDispatchAsync(fixture, 3).ConfigureAwait(false);
        await fixture.ExecuteAsync("UPDATE capture_lane_definitions SET pressure_state = 2 WHERE lane_name = 'transient';")
            .ConfigureAwait(false);
        using var reopenedWithPending = fixture.CreateRuntimeStore();
        await reopenedWithPending.InitializeAsync(default).ConfigureAwait(false);
        Assert.AreEqual(2, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel);
    }

    private static async Task StageAndCompleteDispatchAsync(Fixture fixture, int sequence)
    {
        var context = await fixture.CreateLaneContextAsync(sequence, 100).ConfigureAwait(false);
        await fixture.Journal.StageCaptureAsync(context, default).ConfigureAwait(false);
        await fixture.ExecuteAsync("UPDATE capture_lane_work SET state = 'completed', lease_token = NULL, lease_owner = NULL, lease_expires_unix_ms = NULL WHERE state = 'leased';").ConfigureAwait(false);
    }

    private static async Task KeepHistoryAsync(Fixture fixture, SqliteTransientRuntimeStore runtime, int sequence)
    {
        await StageAndCompleteDispatchAsync(fixture, sequence).ConfigureAwait(false);
        await runtime.InitializeAsync(default).ConfigureAwait(false);
        var work = await runtime.ReadNextAsync(default).ConfigureAwait(false);
        Assert.IsNotNull(work);
        Assert.AreEqual((long)sequence, work.CaptureSequence);
        await runtime.MarkCausalCompletionAsync(work.RawCaptureRowId, "processed", true, default).ConfigureAwait(false);
    }
}
