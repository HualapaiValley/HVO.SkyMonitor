using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.CameraAgent.Common.Gallery;

public enum GalleryEvidenceOrigin
{
    Unknown,
    Simulated,
    DeveloperFixture
}

public sealed record CameraAgentGalleryQuery(
    int? PageSize = null,
    string? Cursor = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    long? MinimumSequence = null,
    long? MaximumSequence = null,
    string? RawState = null,
    GalleryEvidenceOrigin? EvidenceOrigin = null,
    FrameArtifactRole? ProcessingRole = null,
    string? Recipe = null,
    string? ProcessingStatus = null);

public sealed record CameraAgentGalleryPage(
    IReadOnlyList<CameraAgentGalleryCapture> Items,
    string? NextCursor);

public sealed record CameraAgentGalleryCapture(
    Guid CaptureId,
    string AgentId,
    string? RigId,
    long CaptureSequence,
    DateTimeOffset ExposureStartedUtc,
    DateTimeOffset DurableIngressUtc,
    string RawState,
    GalleryEvidenceOrigin EvidenceOrigin,
    IReadOnlyList<CameraAgentGalleryArtifact> Artifacts,
    IReadOnlyList<CameraAgentGalleryProcessingNode> ProcessingNodes,
    CameraAgentGalleryCaptureDetail? Detail = null,
    bool ProcessingNodesTruncated = false,
    bool ArtifactsTruncated = false,
    bool ProcessingProjectionUnavailable = false,
    string CanonicalSceneAvailability = "Unavailable");

public sealed record CameraAgentGalleryCaptureDetail(
    string EvidenceAvailability,
    string? ManifestSchemaVersion,
    CameraAgentGalleryLayout? Layout,
    CameraAgentGalleryTiming? Timing,
    CameraAgentGalleryControls? Controls,
    bool? RawRetentionHold,
    IReadOnlyList<CameraAgentGalleryArtifactState> ArtifactStates,
    IReadOnlyList<CameraAgentGalleryProcessingNodeDetail> ProcessingNodes,
    CameraAgentGalleryCloudAssessment CloudAssessment,
    ProfileIdentityDescriptor? ProcessingProfile = null,
    CameraAgentCaptureProfileFacts? CaptureProfile = null,
    CameraAgentCaptureLocationFacts? Location = null)
{
    public CameraAgentCaptureScheduleFacts? Schedule { get; init; }
}

// Small read-only projection of verified capture-time schedule admission, never current settings.
public sealed record CameraAgentCaptureScheduleFacts(
    string RevisionId,
    string RevisionSha256,
    string SetpointProfileId,
    string Reason,
    DateTimeOffset DecisionUtc);

// Local owner-facing facts resolved from the exact manifest provenance and protected deployment history.
public sealed record CameraAgentCaptureLocationFacts(
    string Availability,
    double? LatitudeDegrees = null,
    double? LongitudeDegrees = null,
    double? ElevationMeters = null,
    string? TimeZoneId = null,
    long? DeploymentVersion = null);

// A deliberately small projection of the verified capture-time envelope. Module
// options, device identity and precise location are never part of this UI contract.
public sealed record CameraAgentCaptureProfileFacts(
    double? PixelSizeMicrons,
    double? FocalLengthMillimeters,
    double? FieldOfViewDegrees,
    string ProjectionModel,
    TimeSpan EffectiveInterval,
    CaptureCadenceMode? CadenceMode)
{
    public string? RigProfileSha256 { get; init; }
    public string? OpticalCalibrationVersion { get; init; }
}

public sealed record CameraAgentGalleryLayout(
    int Width,
    int Height,
    int StrideBytes,
    string PixelFormat,
    string ByteOrder,
    int SampleDepthBits,
    int ContainerDepthBits,
    string Packing,
    string CfaPattern,
    double? BlackLevel,
    double? WhiteLevel,
    long ByteLength);

public sealed record CameraAgentGalleryTiming(
    DateTimeOffset RequestedStartUtc,
    DateTimeOffset ExposureStartedUtc,
    DateTimeOffset ExposureEndedUtc,
    DateTimeOffset ReadoutCompletedUtc,
    DateTimeOffset DurableIngressUtc,
    DateTimeOffset? SetpointAppliedUtc);

public sealed record CameraAgentGalleryControls(
    double RequestedExposureMilliseconds,
    double EffectiveExposureMilliseconds,
    double RequestedGain,
    double EffectiveGain,
    double? RequestedOffset,
    double? EffectiveOffset,
    double? TemperatureSetpointC,
    double? EffectiveTemperatureC);

public sealed record CameraAgentGalleryArtifactState(
    Guid ArtifactId,
    string RetentionState);

public sealed record CameraAgentGalleryProcessingNodeDetail(
    string NodeId,
    IReadOnlyList<string> Dependencies,
    int Attempt,
    DateTimeOffset CompletedUtc,
    string? FailureCategory,
    string? ProcessingProfileIdentitySha256 = null,
    DateTimeOffset? StartedUtc = null,
    double? DurationMilliseconds = null,
    string? Outcome = null,
    IReadOnlyList<CameraAgentGalleryProcessingNodeInput>? Inputs = null,
    bool InputsTruncated = false);

public sealed record CameraAgentGalleryProcessingNodeInput(
    int Ordinal,
    string Kind,
    string? Name,
    Guid? ArtifactId,
    FrameArtifactRole? Role,
    string? Variant,
    string? RecipeIdentitySha256,
    string? SchemaVersion,
    string? IdentitySha256,
    bool Selected);

public sealed record CameraAgentGalleryCloudAssessment(
    string Availability,
    string? Status,
    string? Quality,
    int? CoverageMillionths,
    int? ConfidenceMillionths,
    IReadOnlyList<string> ReasonCodes,
    bool? MaskPresent,
    int? MaskWidth,
    int? MaskHeight,
    string? MaskChecksumSha256);

public sealed record CameraAgentGalleryArtifact(
    Guid ArtifactId,
    FrameArtifactRole Role,
    string? SourceId,
    string? Variant,
    DateTimeOffset? CreatedUtc,
    string? MediaType,
    string ChecksumSha256,
    long? ByteLength,
    CameraAgentGalleryRecipe? Recipe,
    IReadOnlyList<Guid> SourceArtifactIds,
    string? ProcessingNodeId,
    IReadOnlyList<CameraAgentGalleryAlgorithm>? Algorithms = null,
    string? ProductKind = null,
    string? ProductSchemaVersion = null,
    string? ContentIdentitySha256 = null,
    string Availability = "Available",
    string? AvailabilityReason = null,
    int? EncodedWidth = null,
    int? EncodedHeight = null,
    CameraPixelFormat? PixelFormat = null,
    bool PreviewReconstructionSupported = false)
{
    // The in-process card consumes the already validated output. Keep the gallery wire contract unchanged.
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan? TotalIntegration { get; init; }
}

public sealed record CameraAgentGalleryAlgorithm(string Name, string Version);

public sealed record CameraAgentGalleryRecipe(
    string Name,
    string SemanticVersion,
    string ImplementationVersion,
    string OptionsSha256,
    string IdentitySha256);

public sealed record CameraAgentGalleryProcessingNode(
    string NodeId,
    bool Required,
    string Status,
    string? RecipeName,
    FrameArtifactRole? OutputRole,
    string? OutputVariant,
    IReadOnlyList<Guid> ArtifactIds);

public interface ICameraAgentGallery
{
    ValueTask<CameraAgentGalleryPage> GetPageAsync(
        CameraAgentGalleryQuery query,
        CancellationToken cancellationToken);

    ValueTask<CameraAgentGalleryCapture?> GetCaptureAsync(
        Guid captureId,
        CancellationToken cancellationToken);

    /// <summary>Reads raw source identity and manifest facts without traversing processing products.</summary>
    ValueTask<CameraAgentGalleryCapture?> GetSourceCaptureAsync(Guid captureId, CancellationToken cancellationToken)
        => GetCaptureAsync(captureId, cancellationToken);
}

public sealed class CameraAgentGalleryQueryException : Exception
{
    public CameraAgentGalleryQueryException()
    {
    }

    public CameraAgentGalleryQueryException(string message)
        : base(message)
    {
    }

    public CameraAgentGalleryQueryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

// Archive read models added for the Current Sky and Archive workflows. They
// are separate from ICameraAgentGallery so existing gallery consumers and
// test doubles keep their narrow surface.
public sealed record CameraAgentGalleryCalendarQuery(
    DateOnly FromDate,
    DateOnly ToDate,
    CameraAgentGalleryQuery? Filters = null,
    string? CalendarVersion = null);

public sealed record CameraAgentGalleryCalendar(
    string TimeZoneId,
    bool TimeZoneFallback,
    IReadOnlyList<CameraAgentGalleryCalendarDay> Days,
    string CalendarVersion = ObservingDayCalendar.LegacyNoonVersion);

/// <summary>
/// One observing night's retained facts. <c>RepresentativeCaptureId</c> is the newest capture of the
/// night that has a published displayable preview, so a calendar cell can show the night without
/// walking its captures; it is null when no such capture exists. Counts are of retained captures and
/// durable local candidates only (#988).
/// </summary>
public sealed record CameraAgentGalleryCalendarDay(
    ObservingDay Day,
    long CaptureCount,
    long CandidateCount,
    DateTimeOffset? FirstExposureUtc,
    DateTimeOffset? LastExposureUtc,
    Guid? RepresentativeCaptureId = null,
    DateTimeOffset? RepresentativeExposureUtc = null);

/// <summary>
/// The durable facts of one observing night for the day page: the calendar day, every committed
/// capture's exposure instant in exposure order, and the total effective integration of those
/// captures. Exposure instants are read as a bare column so a full night is one index walk, not a
/// hydrated page sequence. Products, schedule coverage and automation runs are composed by the UI
/// service from their own stores so this read model stays a gallery projection.
/// </summary>
public sealed record CameraAgentObservingDayDetail(
    CameraAgentGalleryCalendarDay Day,
    IReadOnlyList<DateTimeOffset> ExposureInstantsUtc,
    TimeSpan TotalIntegration)
{
    public const int QualitySampleLimit = 32;
    public int? KnownDurationCount { get; init; }
    public IReadOnlyList<ObservingDayQualitySample> QualitySamples { get; init; } = [];
    public bool QualitySamplesTruncated { get; init; }
}

/// <summary>Independent measurements at a retained exposure instant. Usability refers to source detection.</summary>
public sealed record ObservingDayQualitySample(DateTimeOffset ExposureUtc, bool? Usable = null,
    CameraAgentGalleryCloudAssessment? Cloud = null);

// Neighbours follow the gallery order under the same filters: the newer
// capture precedes and the older capture follows the current one.
public sealed record CameraAgentGalleryNeighbours(
    Guid CaptureId,
    Guid? NewerCaptureId,
    Guid? OlderCaptureId);

public interface ICameraAgentArchive
{
    ObservingDayCalendar ObservingDays { get; }

    ValueTask<CameraAgentGalleryCalendar> GetCalendarAsync(
        CameraAgentGalleryCalendarQuery query,
        CancellationToken cancellationToken);

    ValueTask<CameraAgentGalleryNeighbours?> GetNeighboursAsync(
        Guid captureId,
        CameraAgentGalleryQuery filters,
        CancellationToken cancellationToken);

    /// <summary>Reads one observing night; null when the date resolves outside the calendar.</summary>
    ValueTask<CameraAgentObservingDayDetail?> GetObservingDayAsync(
        DateOnly observingDate,
        CancellationToken cancellationToken);

    /// <summary>Reads an explicit supported historical/calendar interpretation without rewriting source evidence.</summary>
    ValueTask<CameraAgentObservingDayDetail?> GetObservingDayAsync(
        DateOnly observingDate,
        string calendarVersion,
        CancellationToken cancellationToken)
        => calendarVersion == ObservingDays.CalendarVersion
            ? GetObservingDayAsync(observingDate, cancellationToken)
            : ValueTask.FromException<CameraAgentObservingDayDetail?>(
                new NotSupportedException("This archive does not expose the requested calendar interpretation."));

    ValueTask<CameraAgentProductPage> GetProductPageAsync(
        CameraAgentProductQuery query,
        CancellationToken cancellationToken);

    ValueTask<CameraAgentProductDetail?> GetProductAsync(
        Guid artifactId,
        CancellationToken cancellationToken);
}

// Products are the processing outputs CameraAgent actually retains for a
// capture: calibrated, combined, preview, annotated, metadata products, and
// saved layered materializations. Unsupported product types are absent. An
// unset availability lists available products; missing and quarantined
// outputs are an explicit filter.
public sealed record CameraAgentProductQuery(
    int? PageSize = null,
    string? Cursor = null,
    FrameArtifactRole? Role = null,
    string? ProductKind = null,
    string? Recipe = null,
    string? Availability = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

public sealed record CameraAgentProductPage(
    IReadOnlyList<CameraAgentProduct> Items,
    string? NextCursor,
    int SkippedCount = 0);

public sealed record CameraAgentProduct(
    Guid ArtifactId,
    string OutputIdentitySha256,
    Guid CaptureId,
    long CaptureSequence,
    string AgentId,
    string NodeId,
    FrameArtifactRole Role,
    string? Variant,
    DateTimeOffset CommittedUtc,
    DateTimeOffset? CreatedUtc,
    string? MediaType,
    string ChecksumSha256,
    long? ByteLength,
    CameraAgentGalleryRecipe Recipe,
    IReadOnlyList<CameraAgentGalleryAlgorithm> Algorithms,
    string? ProductKind,
    string? ProductSchemaVersion,
    string? ContentIdentitySha256,
    string Availability,
    string? AvailabilityReason,
    TimeSpan TotalIntegration,
    int SourceCount,
    int? EncodedWidth,
    int? EncodedHeight,
    string ExecutionClass,
    bool IsMaterialization);

public sealed record CameraAgentProductSource(
    int Ordinal,
    Guid ArtifactId,
    FrameArtifactRole? Role,
    Guid? CaptureId,
    long? CaptureSequence);

public sealed record CameraAgentProductNode(
    string NodeId,
    string Status,
    int Attempt,
    DateTimeOffset? StartedUtc,
    DateTimeOffset CompletedUtc,
    long? DurationMilliseconds,
    string? Outcome);

public sealed record CameraAgentProductPredecessor(
    Guid ArtifactId,
    string OutputIdentitySha256,
    DateTimeOffset CommittedUtc,
    string Availability)
{
    public string? AvailabilityReason { get; init; }
}

public sealed record CameraAgentProductDetail(
    CameraAgentProduct Product,
    DateTimeOffset CaptureExposureStartedUtc,
    ObservingDay ObservingDay,
    string? RigId,
    IReadOnlyList<CameraAgentProductSource> Sources,
    bool SourcesTruncated,
    CameraAgentProductNode? Node,
    IReadOnlyList<CameraAgentProductPredecessor> Predecessors);
