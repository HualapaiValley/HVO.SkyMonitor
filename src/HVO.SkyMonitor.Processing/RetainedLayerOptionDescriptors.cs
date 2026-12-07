namespace HVO.SkyMonitor.Processing;

/// <summary>Typed configuration for the existing retained-fact layer producers at their exact versions.</summary>
public static class RetainedLayerOptionDescriptors
{
    public static ProcessingNodeOptionsDescriptor Cloud { get; } = new(
        "cloud-presentation-layer-options-v1",
        "CloudPresentationLayer",
        "cloud-presentation-v5-original-colours",
        "Cloud layer",
        "Style the existing retained cloud assessment. Dimensions, output variants and source bindings stay in pipeline JSON. Missing evidence keeps its current status. Save, validate and explicitly activate a new graph revision; retained products stay unchanged.",
        [
            ProcessingOptionDescriptor.Toggle("drawLabels", "drawLabels", "Show cloud labels",
                "Draw the existing assessment labels without changing the cloud mask or evidence status.", true),
            ProcessingOptionDescriptor.WholeNumber("lineThickness", "lineThickness", "Cloud line thickness",
                "Width of the existing cloud region outlines.", 1, 1, 8, "px")
        ]);
}
