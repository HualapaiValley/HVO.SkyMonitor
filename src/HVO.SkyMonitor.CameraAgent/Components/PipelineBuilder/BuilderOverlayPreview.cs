namespace HVO.SkyMonitor.CameraAgent.Components.PipelineBuilder;

internal sealed record BuilderOverlayPreview(string Kind, IReadOnlyDictionary<string, string> Controls,
    IReadOnlyList<Services.FrameFactsSampleCorner> Corners, bool Enabled)
{
    public static bool Supports(string alias) => alias is "SceneStylePresentationLayerV1" or "FrameFactsPresentationLayerV1" or
        "CloudPresentationLayer" or "CaptureSatelliteLayer" or "WeatherCloudOverlay" or "PredictedSmallBodyLayer";

    public static BuilderOverlayPreview? For(BuilderNode node)
    {
        if (!Supports(node.Module.Alias))
            return null;
        var form = node.Row.OptionsForm;
        var controls = form?.Descriptor.Options
            .Where(static option => option.Kind is Processing.ProcessingOptionKind.Toggle or Processing.ProcessingOptionKind.WholeNumber
                or Processing.ProcessingOptionKind.RealNumber or Processing.ProcessingOptionKind.Color or
                Processing.ProcessingOptionKind.Font or Processing.ProcessingOptionKind.Glyph)
            .ToDictionary(static option => option.Key, option => form.Get(option.Key), StringComparer.Ordinal) ?? [];
        var corners = node.Module.Alias == "FrameFactsPresentationLayerV1" && form is not null
            ? Services.FrameFactsEditorPreview.SampleCorners(form) : [];
        return new(node.Module.Alias, controls, corners, node.Row.Enabled);
    }
}
