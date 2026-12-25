using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

internal enum RawIngressFaultPoint
{
    AfterMigrationTransactionBegan,
    BeforeMigrationCommit,
    BeforeInitializationLifecycleLock,
    BeforeIdentityReservation,
    AfterIdentityReservation,
    ValidationCompleted,
    PayloadPartiallyWritten,
    PayloadWritten,
    PayloadFlushed,
    PayloadPublished,
    PayloadDirectorySynced,
    SidecarWritten,
    SidecarFlushed,
    SidecarPublished,
    SidecarDirectorySynced,
    BeforeJournalCommit,
    AfterJournalTransactionBegan,
    AfterJournalRowInserted,
    BeforeJournalTransactionCommit,
    AfterJournalCommit,
    BeforeWakeUpNotification,
    BeforeAcceptanceLifecycleLock
}

internal interface IRawIngressFaultInjector
{
    bool IsEnabled(RawIngressFaultPoint point) => false;

    void Inject(RawIngressFaultPoint point);

    // Scheduling-only seams keep initialization races separate from publication fault inventory.
    ValueTask BeforeStartupSchemaReadAsync(SqliteConnection source, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    void AfterInitializationStateReset() { }

    void BeforeOperationsReadinessDecision() { }

    void BeforeCenteredDispatchCommit() { }

    // Silo reclaims staging after admission has already committed.
    void AfterSiloStagingReclaimed() { }

    void BeforeLaneStateRefresh() { }

    // Reconciliation reads a stored payload's bytes, to verify its checksum, only through the stream this opens.
    Stream OpenPayloadForVerification(string path) => RawIngressReconciler.OpenPayload(path);
}

internal interface IRawIngressRecoveryControl
{
    void InvalidateEvidence();
}

internal interface IRawIngressWakeupReporter
{
    void ReportWakeup(bool queued);
}

internal sealed class NullRawIngressFaultInjector : IRawIngressFaultInjector
{
    public bool IsEnabled(RawIngressFaultPoint point) => false;

    public void Inject(RawIngressFaultPoint point)
    {
    }
}
