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
            Assert.AreEqual(waiting == 0, operations.OldestPendingUtc is null);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimeAgeChecksRetainedHistoryUnderDefaultLimits(bool required)
    {
        using var fixture = await Fixture.CreateAsync(required: required).ConfigureAwait(false);
        var runtime = fixture.CreateRuntimeStore();
        await KeepHistoryAsync(fixture, runtime, 1).ConfigureAwait(false);
        await KeepHistoryAsync(fixture, runtime, 2).ConfigureAwait(false);
        var custody = await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false);
        var later = fixture.CreateRuntimeStoreAt(custody.OldestCreatedUtc!.Value.AddMinutes(custody.MaximumOldestAgeMinutes + 60));
        await later.RetireBeforeAsync("agent", 0, default).ConfigureAwait(false);
        Assert.AreEqual(required ? 2 : 0, (await fixture.Journal.ReadBacklogAsync(default).ConfigureAwait(false)).PressureLevel);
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

    private static async Task KeepHistoryAsync(Fixture fixture, SqliteTransientRuntimeStore runtime, int sequence)
    {
        var context = await fixture.CreateLaneContextAsync(sequence, 100).ConfigureAwait(false);
        await fixture.Journal.StageCaptureAsync(context, default).ConfigureAwait(false);
        await fixture.ExecuteAsync("UPDATE capture_lane_work SET state = 'completed', lease_token = NULL, lease_owner = NULL, lease_expires_unix_ms = NULL WHERE state = 'leased';").ConfigureAwait(false);
        await runtime.InitializeAsync(default).ConfigureAwait(false);
        var work = await runtime.ReadNextAsync(default).ConfigureAwait(false);
        Assert.IsNotNull(work);
        Assert.AreEqual((long)sequence, work.CaptureSequence);
        await runtime.MarkCausalCompletionAsync(work.RawCaptureRowId, "processed", true, default).ConfigureAwait(false);
    }
}
