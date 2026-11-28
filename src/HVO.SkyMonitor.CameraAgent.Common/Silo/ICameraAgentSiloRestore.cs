using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

[JsonConverter(typeof(JsonStringEnumConverter<CameraAgentSiloRestorePurpose>))]
public enum CameraAgentSiloRestorePurpose { Display, Reprocess, All }

public sealed record CameraAgentSiloRestoreSelection(
    Guid? CaptureId = null, Guid? ArtifactId = null, string? BaseId = null, string? RevisionId = null,
    DateTimeOffset? FromUtc = null, DateTimeOffset? ToUtc = null, DateOnly? ObservingDate = null,
    CameraAgentSiloRestorePurpose Purpose = CameraAgentSiloRestorePurpose.All, IReadOnlyList<string>? Roles = null);

/// <summary>Persist the page cursor to retry a batch, or the next cursor after a complete batch.</summary>
public sealed record CameraAgentSiloRestoreCursor(string BindingId, string Selection, long Generation, long Sequence,
    long AfterTicks, string AfterGroup, string AfterRevision, DateTimeOffset? FromUtc, DateTimeOffset? ToUtc);

public sealed record CameraAgentSiloRestoreRequest(CameraAgentSiloRestoreSelection Selection,
    CameraAgentSiloRestoreCursor? Cursor = null, int PageSize = 16);

public sealed record CameraAgentSiloRestoreVersion(string StoreId, string Bucket, string Key, string VersionId,
    string Tier, string Source);

public sealed record CameraAgentSiloRestoreInput(string Kind, string Id, string Revision, string Sha256, string Role, bool Required);

public sealed record CameraAgentSiloRestoreObject(IReadOnlyList<CameraAgentSiloRestoreInput> Inputs, long? Bytes,
    string State, CameraAgentSiloRestoreVersion? Version, bool Reused = false);

public sealed record CameraAgentSiloRestorePublication(string GroupId, string RevisionId, string Kind, string State);

public sealed record CameraAgentSiloRestorePlan(CameraAgentSiloRestoreCursor Page, CameraAgentSiloRestoreCursor? Next,
    IReadOnlyList<CameraAgentSiloRestorePublication> Publications, IReadOnlyList<CameraAgentSiloRestoreObject> Objects,
    long OnlineBytes, string SelectionState, string SelectionSha256, string AvailabilitySha256);

public sealed record CameraAgentSiloRestoreBatch(CameraAgentSiloRestoreRequest Request, string SelectionSha256, string AvailabilitySha256);

public sealed record CameraAgentSiloRestoreResult(string State, string SelectionState, bool AvailabilityChanged,
    CameraAgentSiloRestoreCursor? Next, IReadOnlyList<CameraAgentSiloRestoreObject> Objects);

public sealed record CameraAgentSiloRestoreProgress(int CompletedObjects, int TotalObjects, long VerifiedBytes);

public sealed record CameraAgentSiloRestoreFile(CameraAgentSiloRestoreInput Input, long Bytes);

public sealed record CameraAgentSiloRestoreContent(string State, Stream? Content = null);

public interface ICameraAgentSiloRestore
{
    ValueTask<CameraAgentSiloRestorePlan> PlanAsync(CameraAgentSiloRestoreRequest request, CancellationToken cancellationToken);
    ValueTask<CameraAgentSiloRestoreResult> ExecuteAsync(CameraAgentSiloRestoreBatch batch, CancellationToken cancellationToken);
    ValueTask<CameraAgentSiloRestoreResult> ExecuteAsync(CameraAgentSiloRestoreBatch batch,
        Func<CameraAgentSiloRestoreProgress, ValueTask> reportProgress, CancellationToken cancellationToken);

    ValueTask<CameraAgentSiloRestoreContent> OpenAsync(CameraAgentSiloRestoreFile file, CancellationToken cancellationToken);
}
