using System.ComponentModel.DataAnnotations;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.NightlyProducts;

public sealed record NightlyProductSourceChoice(
    string NodeId, string GraphRevisionId, string OutputVariant, string RecipeIdentitySha256, string RigProfileSha256);

public sealed record NightlyProductSourceCatalogueState(
    string? GraphRevisionId, string? RigProfileSha256, IReadOnlyList<NightlyProductSourceChoice> Sources);

/// <summary>Projects eligible producers from the active graph, including before the first capture is published.</summary>
public sealed class NightlyProductSourceCatalogue(
    IProcessingGraphOperations graphs, ICameraAgentConfigurationAccessor configuration, ICaptureProcessingPipelineFactory factory)
{
    /// <summary>Selects the standard installer preview, or the sole eligible preview in a custom graph.</summary>
    public static NightlyProductSourceChoice? SelectInstallerSource(IReadOnlyList<NightlyProductSourceChoice> sources) =>
        sources.SingleOrDefault(static source => string.Equals(source.NodeId, "NightlyPreview", StringComparison.OrdinalIgnoreCase))
        ?? (sources is [var soleSource] ? soleSource : null);

    public async ValueTask<NightlyProductSourceCatalogueState> ReadAsync(CancellationToken cancellationToken)
    {
        if (!configuration.IsConfigured)
            return new(null, null, []);

        var profile = await configuration.WaitForConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var registry = await graphs.GetRegistryAsync(cancellationToken).ConfigureAwait(false);
        return await ReadActiveSourcesAsync(profile, registry.ActiveRevisionId, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<NightlyProductSourceCatalogueState> ReadActiveSourcesAsync(
        CameraModuleConfig profile, string activeRevisionId, CancellationToken cancellationToken)
    {
        var revision = await graphs.ReadRevisionDefinitionAsync(activeRevisionId, cancellationToken).ConfigureAwait(false);
        var rigIdentity = RigProjectionContextFactory.CreateProfileHashSha256(profile.Rig);
        if (revision is null)
            return new(activeRevisionId, rigIdentity, []);

        var plan = factory.PreviewRetainedPlan(profile with { Pipeline = revision.Pipeline });
        return new(activeRevisionId, rigIdentity, Project(plan, profile.Rig, activeRevisionId, rigIdentity));
    }

    /// <summary>Checks a draft against the same published still-source contract as the active graph.</summary>
    public async ValueTask<IReadOnlyList<NightlyProductSourceChoice>?> ReadDraftSourcesAsync(
        CapturePipelineConfig pipeline, CancellationToken cancellationToken)
    {
        if (!configuration.IsConfigured)
            return null;

        var profile = await configuration.WaitForConfigurationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var candidate = IProcessingGraphOperations.PrepareAuthoredDraft(profile with { Pipeline = pipeline });
            var plan = factory.PreviewPlan(candidate);
            return Project(plan, profile.Rig, string.Empty, RigProjectionContextFactory.CreateProfileHashSha256(profile.Rig));
        }
        catch (Exception exception) when (exception is InvalidOperationException or ValidationException or ArgumentException)
        {
            // Graph validation reports compilation errors. An uncompiled draft has no verified source catalogue.
            return null;
        }
    }

    internal static IReadOnlyList<NightlyProductSourceChoice> Project(
        CaptureProcessingPlanPreview plan, CameraRigConfig rig, string revisionId, string rigIdentity)
    {
        var nodes = plan.EffectiveNodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        var format = rig.Readout?.PixelFormat ?? rig.Sensor.PixelFormat;
        if (format is not (CameraPixelFormat.Mono8 or CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16 or CameraPixelFormat.Rgb24))
            return [];

        var phase = format == CameraPixelFormat.BayerRggb16
            ? BayerRggb16Demosaicer.ResolvePattern(rig.Readout is { } profile ? SensorReadoutResolver.Resolve(rig.Sensor, profile).Layout : null)
            : (BayerPattern?)null;
        var preview = new FixedPreviewRecipe();
        var choices = new List<NightlyProductSourceChoice>();
        foreach (var node in plan.EffectiveNodes)
        {
            if (!node.Enabled || node.RecipeName != BuiltInProcessingRecipes.FixedPreview ||
                node.OutputRole != FrameArtifactRole.Preview || node.OutputVariant is not { } variant ||
                node.Publication?.Persistence != CaptureProcessingPersistenceMode.DurableLocal ||
                node.Options is not { } options || node.Dependencies is not [var input])
                continue;

            var transfer = options.EnumerateObject()
                .FirstOrDefault(property => string.Equals(property.Name, "fixedTransfer", StringComparison.OrdinalIgnoreCase)).Value;
            if (transfer.ValueKind != System.Text.Json.JsonValueKind.Object)
                continue;

            var selector = string.Equals(input, "$raw", StringComparison.OrdinalIgnoreCase)
                ? ProcessingInputSelector.Raw("source")
                : nodes.GetValueOrDefault(input) switch
                {
                    { Enabled: true, OutputRole: FrameArtifactRole.Calibrated, OutputVariant: { } source } => ProcessingInputSelector.Calibrated(source),
                    { Enabled: true, OutputRole: FrameArtifactRole.Combined, OutputVariant: { } source } => ProcessingInputSelector.Combined(source),
                    _ => null
                };
            if (selector is null)
                continue;

            var recipe = preview.DescribeExecution(transfer, selector, phase);
            choices.Add(new(node.Id, revisionId, variant, recipe.IdentitySha256, rigIdentity));
        }
        return choices.OrderBy(static source => source.NodeId, StringComparer.Ordinal).ToArray();
    }
}
