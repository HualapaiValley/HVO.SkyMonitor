using System.Diagnostics.Metrics;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal static class SiloOperationsTelemetry
{
    private static readonly Meter Meter = new(CaptureProcessingTelemetry.MeterName);
    private static readonly Histogram<long> Headroom = Meter.CreateHistogram<long>("camera_agent.silo.headroom", "By");
    private static readonly Counter<long> RetentionTransitions = Meter.CreateCounter<long>(
        "camera_agent.silo.retention.transitions", "{transition}");
    private static readonly Counter<long> ArchiveTransitions = Meter.CreateCounter<long>(
        "camera_agent.silo.archive.transitions", "{transition}");
    private static long _archivePrefixLag;
    private static double _oldestDueReceiptAge;
    private static readonly ObservableGauge<long> ArchivePrefixLag = Meter.CreateObservableGauge(
        "camera_agent.silo.archive.prefix.lag", () => Volatile.Read(ref _archivePrefixLag), "{segment}",
        "Committed journal segments beyond the verified archive prefix at the last worker poll.");
    private static readonly ObservableGauge<double> OldestDueReceipt = Meter.CreateObservableGauge(
        "camera_agent.silo.archive.receipt.oldest_due.age", () => Volatile.Read(ref _oldestDueReceiptAge), "s",
        "Age since publication of the oldest unsettled receipt eligible at the last worker poll, or zero.");
    private static readonly Counter<long> ExactVersionMisses = Meter.CreateCounter<long>(
        "camera_agent.silo.archive.exact_version.misses", "{miss}");
    private static readonly Histogram<double> ArchiveReadDuration = Meter.CreateHistogram<double>(
        "camera_agent.silo.archive.read.duration", "s");
    private static readonly Histogram<double> PublicationLockWait = Meter.CreateHistogram<double>(
        "camera_agent.silo.archive.publication_lock.wait.duration", "s");
    private static readonly Counter<long> RestoreBatches = Meter.CreateCounter<long>("camera_agent.silo.restore.batches", "{batch}");

    internal static void RecordHeadroom(long bytes) => Headroom.Record(bytes);

    internal static void RecordRetention(string state) => RetentionTransitions.Add(1,
        new KeyValuePair<string, object?>("state", state));

    internal static void RecordArchive(string state) => ArchiveTransitions.Add(1,
        new KeyValuePair<string, object?>("state", state));

    internal static bool MeasureArchivePrefixLag => ArchivePrefixLag.Enabled;

    internal static bool MeasureOldestDueReceipt => OldestDueReceipt.Enabled;

    internal static void SetArchivePrefixLag(long segments) => Volatile.Write(ref _archivePrefixLag, segments);

    internal static void SetOldestDueReceiptAge(TimeSpan age) => Volatile.Write(ref _oldestDueReceiptAge, Math.Max(0, age.TotalSeconds));

    internal static void RecordExactVersionMiss(string kind) => ExactVersionMisses.Add(1,
        new KeyValuePair<string, object?>("kind", kind));

    internal static ArchiveReadTimer MeasureArchiveRead(TimeProvider clock, string kind) =>
        ArchiveReadDuration.Enabled ? new(clock, kind) : default;

    internal static long? StartPublicationLockWait(TimeProvider clock) => PublicationLockWait.Enabled ? clock.GetTimestamp() : null;

    internal static void RecordPublicationLockWait(TimeProvider clock, long? started)
    {
        if (started is { } timestamp)
            PublicationLockWait.Record(clock.GetElapsedTime(timestamp).TotalSeconds);
    }

    internal static void RecordRestore(string outcome) => RestoreBatches.Add(1,
        new KeyValuePair<string, object?>("outcome", outcome));

    internal readonly struct ArchiveReadTimer(TimeProvider? clock, string kind) : IDisposable
    {
        private readonly long _started = clock?.GetTimestamp() ?? 0;

        public void Dispose()
        {
            if (clock is not null)
                ArchiveReadDuration.Record(clock.GetElapsedTime(_started).TotalSeconds, new KeyValuePair<string, object?>("kind", kind));
        }
    }
}
