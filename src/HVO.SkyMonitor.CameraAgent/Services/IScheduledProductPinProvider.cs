using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;
using HVO.SkyMonitor.CameraAgent.Common.Options;

namespace HVO.SkyMonitor.CameraAgent.Services;

/// <summary>Reads the active graph's automation usage and checks draft still sources against the same contract.</summary>
internal interface IScheduledProductPinProvider
{
    ValueTask<CameraAgentAutomationGraphUsage> ReadGraphUsageAsync(CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<NightlyProductSourceChoice>?> ReadDraftSourcesAsync(
        CapturePipelineConfig pipeline, CancellationToken cancellationToken);
}

internal sealed record ScheduledStillSource(
    CameraAgentAutomationNodeUsage Usage, NightlyProductOptions Preset, bool PendingRestart)
{
    public static bool Matches(NightlyProductOptions preset, NightlyProductSourceChoice source)
        => source.NodeId == preset.SourceNodeId &&
           (preset.SourceOutputVariant is null || source.OutputVariant == preset.SourceOutputVariant) &&
           string.Equals(source.RecipeIdentitySha256, preset.SourceRecipeIdentitySha256, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(source.RigProfileSha256, preset.RigProfileSha256, StringComparison.OrdinalIgnoreCase);
}
