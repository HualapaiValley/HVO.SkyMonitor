using System.Text.Json.Serialization;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CameraAgentSiloRolePolicy(string Role, TimeSpan? MaximumAge, bool ExpireUnderPressure, bool AllowLastCopyExpiry);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CameraAgentSiloCaptureVariantRetention(string Role, [property: JsonRequired] TimeSpan MaximumAge,
    string? MediaType = null, string? Variant = null, TimeSpan? MaximumAgeWithoutDetection = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CameraAgentSiloCaptureRetentionProfile(string Name,
    IReadOnlyList<CameraAgentSiloCaptureVariantRetention> Variants,
    IReadOnlyList<string>? WindowIds = null, IReadOnlyList<string>? SkyConditions = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CameraAgentSiloRetentionPolicy(bool ExpiryHeld, IReadOnlyList<CameraAgentSiloRolePolicy> Roles,
    IReadOnlyList<CameraAgentSiloCaptureRetentionProfile>? CaptureProfiles = null);

public sealed record CameraAgentSiloPin(string PinId, string Kind, string ArtifactId, string Revision, bool Active, string Reason);

public sealed record CameraAgentSiloRetentionCandidate(string Key, string Version, string Decision,
    IReadOnlyList<string> Roles, long LogicalBytes)
{
    public IReadOnlyList<string>? CaptureProfiles { get; init; }
    public string? SkipReason { get; init; }
}

public sealed record CameraAgentSiloPinStatus(string PinId, string Kind, string ArtifactId, string Revision);

public sealed record CameraAgentSiloRetentionSettings(CameraAgentSiloRetentionPolicy Policy,
    IReadOnlyList<CameraAgentSiloPinStatus> Pins, string? NextPin);

public sealed record CameraAgentSiloRetentionPreview(DateTimeOffset AsOfUtc, bool UnderPressure, CameraAgentSiloRetentionPolicy Policy);

public sealed record CameraAgentSiloStorageForecast(string? ActiveProfile, DateTimeOffset? CaptureUtc,
    long? ProjectedDailyBytes, TimeSpan ObservationPeriod);

public interface ICameraAgentSiloRetention
{
    bool Ready { get; }

    ValueTask<CameraAgentSiloRetentionSettings> ReadSettingsAsync(string? afterPin, CancellationToken cancellationToken);

    ValueTask<CameraAgentSiloStorageForecast> ReadStorageForecastAsync(CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<CameraAgentSiloRetentionCandidate>> PreviewAsync(
        CameraAgentSiloRetentionPreview request, CancellationToken cancellationToken);

    ValueTask SetPolicyAsync(CameraAgentSiloRetentionPolicy policy, CancellationToken cancellationToken);

    ValueTask SetPinAsync(CameraAgentSiloPin pin, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<CameraAgentSiloRetentionCandidate>> DryRunAsync(
        DateTimeOffset asOfUtc, bool underPressure, CancellationToken cancellationToken);
}
