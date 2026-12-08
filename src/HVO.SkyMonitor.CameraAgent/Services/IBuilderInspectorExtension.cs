using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Services;

public sealed record BuilderInspectorContext(string NodeId, string StepAlias, string? SourceRevisionId,
    ProcessingNodeOptionsForm? Options, bool ReadOnly, EventCallback Changed);

/// <summary>Contributes an optional inspector card for a selected visual pipeline module.</summary>
public interface IBuilderInspectorExtension
{
    RenderFragment? Render(BuilderInspectorContext context);
}
