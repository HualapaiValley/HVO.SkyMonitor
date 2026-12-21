using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Presentation;

/// <summary>
/// Derives a card's product, lineage, integration and pipeline facts from the exact capture and the selected
/// presentation. Shared by the card and the page's client-side search so the label a user reads is the label
/// they can search. Nothing is inferred from the stage alone: a causal claim requires retained multi-source
/// lineage, and integration is never invented when that lineage is absent.
/// </summary>
public static class ArchiveCardFacts
{
    public static string? CenteredLabel(CenteredViewArchiveBase? view, bool unavailable = false) => unavailable
        ? "Centered view unavailable"
        : view?.Base.Definition.Kind switch
        {
            CenteredViewKind.Stack => "Centered registered stack",
            CenteredViewKind.Single => "Centered single exposure",
            _ => null
        };

    public static CameraAgentPresentationSlot? SelectedSlot(CameraAgentCapturePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        return presentation.SelectedStage is { } selected
            ? presentation.Stages.SingleOrDefault(slot => slot.Stage == selected)
            : null;
    }

    public static CameraAgentGalleryArtifact? DisplayArtifact(
        CameraAgentGalleryCapture capture,
        CameraAgentCapturePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(presentation);
        var slot = SelectedSlot(presentation);
        var id = slot?.DisplayArtifactId ?? slot?.ArtifactId;
        return id is { } artifactId ? capture.Artifacts.FirstOrDefault(artifact => artifact.ArtifactId == artifactId) : null;
    }

    /// <summary>
    /// A presentation can name seven inputs (one image and six layer products), not seven sensor frames. Follow
    /// only image ancestry: the displayed Combined product or its Preview and AnnotatedPreview derivatives.
    /// A sibling Combined product is never proof of the displayed pixels' lineage.
    /// </summary>
    public static int ProvenSourceCount(CameraAgentGalleryCapture capture, CameraAgentCapturePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(presentation);
        var display = DisplayArtifact(capture, presentation);
        for (var depth = 0; depth < 5 && display is not null; depth++)
        {
            if (display.Role == FrameArtifactRole.Combined)
            {
                return display.SourceArtifactIds.Count;
            }
            if (display.Role is not (FrameArtifactRole.Preview or FrameArtifactRole.AnnotatedPreview)) break;
            var imageSources = display.SourceArtifactIds
                .Select(id => capture.Artifacts.FirstOrDefault(artifact => artifact.ArtifactId == id))
                .Where(static source => source is { Role: FrameArtifactRole.Combined or FrameArtifactRole.Preview or FrameArtifactRole.AnnotatedPreview or FrameArtifactRole.Calibrated or FrameArtifactRole.Raw })
                .ToArray();
            if (imageSources.Length != 1) break;
            display = imageSources[0];
        }
        return 0;
    }

    public static bool IsCausal(CameraAgentGalleryCapture capture, CameraAgentCapturePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(presentation);
        return SelectedSlot(presentation)?.Stage == CameraAgentPresentationStage.Combined ||
               ProvenSourceCount(capture, presentation) > 0;
    }

    public static string ProductLabel(CameraAgentGalleryCapture capture, CameraAgentCapturePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(presentation);
        var stage = SelectedSlot(presentation)?.Stage;
        return stage switch
        {
            CameraAgentPresentationStage.Calibrated => "Calibrated single frame",
            CameraAgentPresentationStage.Raw => "Raw evidence only",
            CameraAgentPresentationStage.Combined => "Unregistered live mean",
            CameraAgentPresentationStage.Annotated or CameraAgentPresentationStage.Preview =>
                IsCausal(capture, presentation) ? "Processed presentation" : "Processed single frame",
            _ => "No display product"
        };
    }

    public static string ProductClass(CameraAgentGalleryCapture capture, CameraAgentCapturePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(presentation);
        var stage = SelectedSlot(presentation)?.Stage;
        return stage switch
        {
            CameraAgentPresentationStage.Calibrated => "single",
            CameraAgentPresentationStage.Raw => "raw",
            CameraAgentPresentationStage.Annotated or CameraAgentPresentationStage.Preview =>
                IsCausal(capture, presentation) ? "causal" : "single",
            CameraAgentPresentationStage.Combined => "causal",
            _ => "single"
        };
    }
}

public sealed partial class ArchiveCard : SiteTimeComponent
{
    private string? _failedSource;

    [Parameter, EditorRequired] public CameraAgentGalleryCapture Capture { get; set; } = default!;
    [Parameter, EditorRequired] public CameraAgentCapturePresentation Presentation { get; set; } = default!;
    [Parameter, EditorRequired] public Uri DetailUrl { get; set; } = default!;
    [Parameter] public Uri? RunUrl { get; set; }
    [Parameter] public string RunUnavailableReason { get; set; } = "The pipeline run identity is not resolved for this card.";
    [Parameter] public IReadOnlyList<Guid> CandidateIds { get; set; } = [];

    [Parameter] public CenteredViewArchiveBase? Centered { get; set; }

    [Parameter] public bool CenteredUnavailable { get; set; }

    private string? PreviewSource => CenteredUnavailable ? null : Centered is { } view
        ? CenteredViewLinks.Preview(view.Base.BaseId, view.DefaultRevisionId)
        : SelectedSlot?.PreviewUrl?.OriginalString;

    private CameraAgentPresentationSlot? SelectedSlot => ArchiveCardFacts.SelectedSlot(Presentation);

    private bool PreviewFailed =>
        _failedSource is not null && PreviewSource == _failedSource;

    private string ImageAlt => $"{ArchiveCardFacts.CenteredLabel(Centered) ?? SelectedSlot?.Label} sky capture from {SiteTime.Format(Capture.ExposureStartedUtc)}";

    private string ImageLinkLabel => PreviewFailed
        ? $"Open capture {Capture.CaptureSequence} detail. Image preview unavailable."
        : PreviewSource is null
            ? $"Open capture {Capture.CaptureSequence} detail. {UnavailableTitle}."
            : $"Open capture {Capture.CaptureSequence} detail.";

    private string CaptureTime => SiteTime.Format(Capture.ExposureStartedUtc, "HH:mm:ss");

    private string ProductClass => CenteredUnavailable ? "unavailable" : Centered is { } view
        ? view.Base.Definition.Kind == CenteredViewKind.Stack ? "registered" : "single"
        : ArchiveCardFacts.ProductClass(Capture, Presentation);

    private string ProductLabel => ArchiveCardFacts.CenteredLabel(Centered, CenteredUnavailable) ?? ArchiveCardFacts.ProductLabel(Capture, Presentation);

    private int ProvenSourceCount => ArchiveCardFacts.ProvenSourceCount(Capture, Presentation);

    private bool IsCausal => ArchiveCardFacts.IsCausal(Capture, Presentation);

    private string ArtifactCountLabel => Capture.ArtifactsTruncated
        ? $"{Capture.Artifacts.Count}+ artifacts"
        : $"{Capture.Artifacts.Count} artifact{(Capture.Artifacts.Count == 1 ? string.Empty : "s")}";

    private string? Summary
    {
        get
        {
            if (PreviewFailed)
            {
                return "The preview bytes are unavailable; the capture facts below remain valid.";
            }
            if (CenteredUnavailable || Centered is not null) return null;
            if (SelectedSlot?.Stage == CameraAgentPresentationStage.Raw)
            {
                return "Raw evidence only; no displayable calibrated or combined derivative was retained.";
            }
            if (SelectedSlot?.Stage == CameraAgentPresentationStage.Calibrated)
            {
                return "Reference frame retained after calibration, before temporal combination.";
            }
            if (IsCausal)
            {
                return ProvenSourceCount > 0 ? "Causal mean; no geometric registration." : "Source lineage not retained.";
            }
            if (SelectedSlot is null)
            {
                return "No displayable derivative is retained for this capture.";
            }
            return null;
        }
    }

    private string SourceLabel => CenteredUnavailable ? "Unavailable" : Centered?.Base.Definition is { Kind: CenteredViewKind.Stack } stack
        ? $"{stack.Contributors.Count} frames / reference #{Capture.CaptureSequence}"
        : Centered is null && IsCausal
        ? ProvenSourceCount > 0
            ? $"{ProvenSourceCount} frames / endpoint #{Capture.CaptureSequence}"
            : "Source lineage not retained"
        : $"Reference #{Capture.CaptureSequence} only";

    private string IntegrationLabel
    {
        get
        {
            if (CenteredUnavailable) return "Unavailable";
            if (Centered?.Base.Definition is { } definition)
            {
                var seconds = definition.Contributors.Sum(static contributor =>
                    contributor.Exposure.Input.Raw.Controls.EffectiveExposure.TotalSeconds);
                return FormattableString.Invariant($"{seconds:0.###} s");
            }
            if (ArchiveCardFacts.DisplayArtifact(Capture, Presentation)?.TotalIntegration is { } integration &&
                integration > TimeSpan.Zero)
            {
                return FormattableString.Invariant($"{integration.TotalSeconds:0.#} s");
            }
            // Frame count proves lineage, not equal exposure: changing schedules can give each source
            // a different integration. Only the retained output's summed integration establishes that total.
            if (IsCausal)
            {
                return "Not recorded";
            }
            var exposure = Capture.Detail?.Controls?.EffectiveExposureMilliseconds;
            if (exposure is not { } milliseconds || !double.IsFinite(milliseconds) || milliseconds <= 0)
            {
                return "Not recorded";
            }
            return FormattableString.Invariant($"{milliseconds / 1000d:0.#} s");
        }
    }

    // DurableProcessingNodeStatus values are Pending, Running, Completed, Skipped, RetryableFailure, TerminalFailure.
    private string PipelineOutcome
    {
        get
        {
            if (Capture.ProcessingProjectionUnavailable)
            {
                return "warning";
            }
            if (Capture.ProcessingNodes.Count == 0)
            {
                return "pending";
            }
            if (Capture.ProcessingNodes.Any(static node => string.Equals(node.Status, "TerminalFailure", StringComparison.OrdinalIgnoreCase)))
            {
                return "failure";
            }
            if (Capture.ProcessingNodes.Any(static node => string.Equals(node.Status, "RetryableFailure", StringComparison.OrdinalIgnoreCase)))
            {
                return "warning";
            }
            if (Capture.ProcessingNodes.Any(static node => string.Equals(node.Status, "Running", StringComparison.OrdinalIgnoreCase)))
            {
                return "running";
            }
            if (Capture.ProcessingNodes.Any(static node => string.Equals(node.Status, "Pending", StringComparison.OrdinalIgnoreCase)))
            {
                return "pending";
            }
            if (Capture.ProcessingNodes.Any(static node => string.Equals(node.Status, "Skipped", StringComparison.OrdinalIgnoreCase)))
            {
                return "skipped";
            }
            return Capture.ProcessingNodes.All(static node => string.Equals(node.Status, "Completed", StringComparison.OrdinalIgnoreCase)) ? "success" : "pending";
        }
    }

    private string PipelineStatus => Capture.ProcessingProjectionUnavailable
        ? "Run evidence unavailable"
        : Capture.ProcessingNodes.Count == 0
            ? "No run recorded"
            : PipelineOutcome switch
            {
                "failure" => "Failed",
                "warning" => "Retrying",
                "running" => "In progress",
                "skipped" => "Skipped",
                "success" => "Succeeded",
                _ => "Not started"
            };

    private string UnavailableTitle
    {
        get
        {
            if (CenteredUnavailable) return "Centered view unavailable";
            var reasons = Presentation.Stages.Select(static slot => slot.Reason).ToArray();
            if (reasons.Contains("ProcessingFailed", StringComparer.Ordinal))
            {
                return "Processing could not create a displayable image";
            }
            if (reasons.Contains("PreviewBoundsExceeded", StringComparer.Ordinal))
            {
                return "The preview exceeds safe display limits";
            }
            if (reasons.Contains("ArtifactInvalid", StringComparer.Ordinal))
            {
                return "The produced artifact failed validation";
            }
            if (reasons.Contains("PolicyExpired", StringComparer.Ordinal))
            {
                return reasons.Contains("ArtifactUnavailable", StringComparer.Ordinal)
                    ? "Preview unavailable"
                    : "Preview expired by storage policy";
            }
            if (reasons.Contains("ProcessingSkipped", StringComparer.Ordinal))
            {
                return "Image processing was skipped";
            }
            if (Presentation.Stages.Any(static slot => slot.Availability == CameraAgentPresentationSlotAvailability.Unsupported))
            {
                return "This capture cannot be displayed in the browser";
            }
            return "Preview unavailable";
        }
    }

    protected override void OnParametersSet()
    {
        if (_failedSource is not null && _failedSource != PreviewSource)
        {
            _failedSource = null;
        }
    }

    private void MarkPreviewFailed(string source)
    {
        if (source == PreviewSource) _failedSource = source;
    }
}
