using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Storage;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

internal sealed record SiloRetentionAttempt(
    string Id,
    SiloExactLocator Target,
    IReadOnlyList<SiloExpiryIntentRecord> Intents,
    IReadOnlyList<SiloReserveSurvivorRecord> Survivors,
    SiloPhysicalHeadroom Before,
    bool Issued = false,
    SiloExpiryOutcome? Outcome = null,
    DateTimeOffset? ObservedUtc = null,
    string? Evidence = null,
    SiloPhysicalAllocation? Allocation = null,
    bool DispositionCommitted = false,
    SiloPhysicalHeadroom? AfterDelete = null,
    long? ReclaimUpperBoundBytes = null);

internal sealed record SiloReclaimObservation(SiloPhysicalHeadroom BeforeDelete, DateTimeOffset ObservedUtc,
    SiloPhysicalAllocation? Allocation = null);

internal sealed record SiloPendingSurvivorRelease(string AttemptId, IReadOnlyList<SiloReserveSurvivorRecord> Survivors,
    bool RequiresVerification);

internal sealed record SiloRetentionState(
    IReadOnlyList<SiloObjectLease> Leases, SiloRetentionAttempt? Attempt = null, SiloReclaimObservation? ReclaimPending = null,
    SiloReclaimLedger? Reclaim = null, IReadOnlyList<SiloPendingSurvivorRelease>? PendingSurvivorReleases = null,
    string? LastSettledAttemptId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<SiloPendingSurvivorRelease> SurvivorReleases => PendingSurvivorReleases ?? [];

    internal SiloReclaimLedger? ReclaimLedger => Reclaim ?? (ReclaimPending is { } legacy
        ? new([new("legacy", legacy.Allocation)], legacy.BeforeDelete, legacy.ObservedUtc)
        : null);

    private const string Name = "retention-v1.json";
    private const int MaxBytes = 4 * 1024 * 1024;

    internal static SiloRetentionState Read(PhysicalRoot root, bool verifyAttempt = false)
    {
        var path = root.Resolve(Name);
        if (!File.Exists(path)) return new([]);
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        if (length > MaxBytes)
            throw new InvalidDataException("Silo retention state exceeds its bound.");
        try
        {
            if (verifyAttempt)
            {
                var bytes = new byte[checked((int)length)];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1)
                    throw new InvalidDataException("Silo retention state changed while it was read.");
                var state = JsonSerializer.Deserialize<SiloRetentionState>(bytes, SiloJson.Options)
                    ?? throw new InvalidDataException("Silo retention state is empty.");
                if (state.Attempt is not null)
                    RetainedIntegrityLedger.RequireVerifiedFileContents(Path.GetDirectoryName(root.Path)!, path, bytes);
                return state;
            }
            return JsonSerializer.Deserialize<SiloRetentionState>(stream, SiloJson.Options)
                ?? throw new InvalidDataException("Silo retention state is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Silo retention state is invalid.", exception);
        }
    }

    internal async ValueTask WriteAsync(PhysicalRoot root, CancellationToken cancellationToken)
    {
        var bytes = SiloJson.Serialize(this);
        if (bytes.Length > MaxBytes)
            throw new InvalidDataException("Silo retention state exceeds its bound.");
        await RetainedFileMutations.PublishVerifiedAsync(root, Name, PublishMode.Replace, bytes, cancellationToken).ConfigureAwait(false);
    }
}
