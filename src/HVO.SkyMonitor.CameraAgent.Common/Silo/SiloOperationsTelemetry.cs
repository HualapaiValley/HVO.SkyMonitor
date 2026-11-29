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
    private static readonly Counter<long> RestoreBatches = Meter.CreateCounter<long>("camera_agent.silo.restore.batches", "{batch}");

    internal static void RecordHeadroom(long bytes) => Headroom.Record(bytes);

    internal static void RecordRetention(string state) => RetentionTransitions.Add(1,
        new KeyValuePair<string, object?>("state", state));

    internal static void RecordArchive(string state) => ArchiveTransitions.Add(1,
        new KeyValuePair<string, object?>("state", state));

    internal static void RecordRestore(string outcome) => RestoreBatches.Add(1,
        new KeyValuePair<string, object?>("outcome", outcome));
}
