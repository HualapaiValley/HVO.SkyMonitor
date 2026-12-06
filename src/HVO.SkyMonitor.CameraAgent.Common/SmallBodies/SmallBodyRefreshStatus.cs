using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.Astronomy.SmallBodies;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

public enum SmallBodyRefreshOutcome
{
    Disabled, Offline, Unconfigured, Busy, NotDue, Halted, Activated, AllFailed, ObserverMismatch, StorageUnavailable, Interrupted, Ready
}

public sealed record SmallBodyProviderHalt(DateTimeOffset SinceUtc, int? HttpStatus, string Reason);
public sealed record SmallBodyCandidateQuarantine(DateTimeOffset ObservedUtc, string RawSha256, string Reason);
public sealed record SmallBodyObjectSummary(string SpkId, string? DisplayName, string? OrbitId, DateTimeOffset? SeriesRetrievedUtc,
    bool CarriedForward, DateTimeOffset? ValidUntilUtc, SmallBodyFreshness? Freshness, string? LastErrorReason);
public sealed record SmallBodyAutomationStatus(string DefinitionId, string TaskKind, string Target, string? RevisionHash, string? LastRunKey);

public sealed record SmallBodyRefreshStatus(bool Enabled, bool NetworkEnabled, int WatchlistCount, string? CurrentManifestSha256,
    string? CurrentPayloadSha256, bool ObserverBindingMatchesCurrentSite, DateTimeOffset? LastAttemptUtc,
    DateTimeOffset? LastRetrievalSuccessUtc, DateTimeOffset? LastActivationUtc, DateTimeOffset? NextDueUtc,
    DateTimeOffset? NextPermittedAttemptUtc, SmallBodyAutomationStatus Automation, SmallBodyProviderHalt? ProviderHalt,
    SmallBodyCandidateQuarantine? CandidateQuarantine, ImmutableArray<SmallBodyObjectSummary> PerObjectSummary,
    string Reason, string? RecoveryAction)
{
    public string SchemaVersion { get; } = "hvo-small-body-refresh-status-v1";
    public SmallBodySnapshotMetadata? ActiveSnapshot { get; init; }
    public SmallBodySnapshotUnavailableReason? SnapshotUnavailableReason { get; init; }
    public int? ScheduleIntervalSeconds { get; init; }
    public bool ScheduleEnabled { get; init; }
}

public sealed record SmallBodySnapshotMetadata(string Attribution, string TermsReference, DateTimeOffset RetrievedUtc,
    DateTimeOffset ValidFromUtc, DateTimeOffset ValidUntilUtc, string HorizonsApiVersion, string SbdbApiVersion,
    string LookupApiVersion, string ParserVersion, string NormalizerVersion);

public sealed record SmallBodyWatchlist(string RevisionSha256, ImmutableArray<SmallBodyWatchTarget> Targets);

internal sealed record SmallBodyRefreshState
{
    [JsonRequired]
    public DateTimeOffset? LastAttemptUtc { get; init; }
    public DateTimeOffset? LastRetrievalSuccessUtc { get; init; }
    [JsonRequired]
    public DateTimeOffset? NextPermittedUtc { get; init; }
    public SmallBodyRefreshOutcome Outcome { get; init; } = SmallBodyRefreshOutcome.Unconfigured;
    [JsonRequired]
    public bool InProgress { get; init; }
    [JsonRequired]
    public int ConsecutiveRateLimits { get; init; }
    [JsonRequired]
    public int ConsecutiveFormatFailures { get; init; }
    public string? PendingManifestSha256 { get; init; }
    public string? LastRunKey { get; init; }
    public string? RevisionHash { get; init; }
    [JsonRequired]
    public SmallBodyProviderHalt? Halt { get; init; }
    public SmallBodyCandidateQuarantine? Quarantine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<SmallBodyWatchTarget>? WatchlistOverride { get; init; }
    public ImmutableArray<SmallBodyRefreshFailure> Failures { get; init; } = [];

    internal DateTimeOffset? GetNextDueUtc(TimeSpan interval)
    {
        DateTimeOffset? due = LastAttemptUtc is { } last ? SmallBodyOptions.AddDelay(last, interval) : null;
        return due > NextPermittedUtc ? due : NextPermittedUtc ?? due;
    }
}
