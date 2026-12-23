using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

public enum RawIngressOutcome
{
    Committed,
    Existing
}

public sealed record RawCaptureReceipt(
    RawIngressOutcome Outcome,
    ArtifactManifestV2 Manifest,
    string CommittedManifestSha256)
{
    internal RawCaptureReceipt(RawIngressOutcome outcome, ArtifactManifestV2 manifest, StoredFrameReference staged, string committedManifestSha256)
        : this(outcome, manifest, committedManifestSha256) => StoredFrame = staged;

    internal StoredFrameReference StoredFrame { get; init; } = null!;
}

public interface IRawCaptureIngress
{
    ValueTask InitializeAsync(CancellationToken cancellationToken);

    // Startup can expose operator recovery only after validating the journal. False keeps capture closed.
    internal async ValueTask<bool> InitializeForOperationsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal async ValueTask InitializeForReadAsync(CancellationToken cancellationToken)
        => _ = await InitializeForOperationsAsync(cancellationToken).ConfigureAwait(false);

    ValueTask<RawCaptureReceipt?> AcceptAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken);

    internal ValueTask<RawCaptureGraphBinding?> PrepareGraphBindingAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
        => ValueTask.FromResult<RawCaptureGraphBinding?>(null);

    internal ValueTask<RawCaptureReceipt?> AcceptAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        RawCaptureGraphBinding? binding,
        CancellationToken cancellationToken)
        => AcceptAsync(configuration, submission, cancellationToken);

    internal ValueTask<RawCapturePublicationState> GetPublicationStateAsync(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        CancellationToken cancellationToken)
        => ValueTask.FromResult(RawCapturePublicationState.Unknown);

    internal ValueTask BindRecoveredLiveExecutionsAsync(
        CameraModuleConfig configuration,
        CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}

internal static class RawIngressReadStartup
{
    internal static ValueTask JoinReadStartupAsync(this IRawCaptureIngress? ingress, CancellationToken cancellationToken)
        => ingress?.InitializeForReadAsync(cancellationToken) ?? ValueTask.CompletedTask;
}

internal sealed record RawCaptureGraphBinding(ProcessingGraphRevisionSnapshot Revision, bool AlreadyPublished);

internal enum RawCapturePublicationState
{
    Unknown,
    DefinitelyNotCommitted,
    Committed
}

internal interface IProjectedSceneStageOwnerProvider
{
    ValueTask<IReadOnlySet<string>> GetOwnedStageKeysAsync(CancellationToken cancellationToken);
}

internal sealed record RawCaptureIdentity(
    string AgentId,
    long CaptureSequence,
    Guid CaptureId,
    Guid ArtifactId);

internal sealed record RawIngressPaths(
    string PayloadRelativePath,
    string SidecarRelativePath,
    string PayloadAbsolutePath,
    string SidecarAbsolutePath);

internal sealed record RawIngressJournalEntry(
    string AgentId,
    long CaptureSequence,
    Guid CaptureId,
    Guid ArtifactId,
    string DescriptorSha256,
    string ManifestSha256,
    string PayloadSha256,
    long PayloadLength,
    string PayloadRelativePath,
    string SidecarRelativePath,
    byte[] ManifestJson,
    DateTimeOffset ExposureStartedUtc,
    DateTimeOffset DurableIngressUtc,
    string State = "committed",
    bool RetentionHold = true,
    GalleryEvidenceOrigin EvidenceOrigin = GalleryEvidenceOrigin.Unknown,
    bool EvidenceWrittenOff = false)
{
    public CenteredExposureBindingV1? CenteredExposure { get; init; }

    internal long AdmissionRevalidationCount { get; init; }
}

internal sealed record RawIngressReconciliationSummary(
    int Inspected,
    int Recovered,
    int Cleaned,
    int Quarantined,
    int MissingEvidence,
    long QuarantineBytes,
    int ProjectedSceneStageBacklog = 0,
    int MaintenanceDeferred = 0);

internal sealed record RawIngressPlannedQuarantine(
    string EvidenceKey,
    string SourceRelativePath,
    string? CompanionRelativePath,
    string QuarantineRelativePath,
    string Reason,
    long ObservedBytes,
    Guid? CaptureId = null);
