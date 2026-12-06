using System.Collections.Immutable;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.Processing;

/// <summary>Explicit scene typography and point glyph. Scientific captions retain their own fixed appearance.</summary>
public sealed record ScenePresentationStyleV1(PresentationAnnotationStyleV1 Annotation,
    string LabelFont = "MonoBold", string CardinalFont = "MonoBold", string PointGlyph = "Circle")
{
    public PresentationFontFaceV3 LabelFace => Face(LabelFont);
    public PresentationFontFaceV3 CardinalFace => Face(CardinalFont);
    public string IdentitySha256 => CaptureContractJson.ComputeCanonicalJsonSha256(CaptureContractJson.SerializeToElement(new
    {
        version = SceneStylePresentation.ProducerVersion,
        fonts = PresentationRichText.FontSetIdentity,
        Annotation,
        LabelFont,
        CardinalFont,
        PointGlyph
    }));

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Annotation);
        _ = LabelFace;
        _ = CardinalFace;
        if (PointGlyph is not ("Circle" or "Crosshair"))
            throw new ArgumentException("Only Circle and Crosshair point glyphs are supported.", nameof(PointGlyph));
    }

    private static PresentationFontFaceV3 Face(string value) => value switch
    {
        "MonoRegular" => PresentationFontFaceV3.MonoRegular,
        "MonoBold" => PresentationFontFaceV3.MonoBold,
        "PlexRegular" => PresentationFontFaceV3.PlexRegular,
        _ => throw new ArgumentException("Only pinned Mono regular/bold and Plex regular are supported; no synthetic bold or fallback.", nameof(value))
    };
}

/// <summary>Scene style producer and its exact option descriptors.</summary>
public static class SceneStylePresentation
{
    public const string StepAlias = "SceneStylePresentationLayerV1";
    internal const string PreviousProducerVersion = "projected-scene-presentation-v14-explicit-style";
    public const string ProducerVersion = "projected-scene-presentation-v15-explicit-style";
    public static ProcessingNodeOptionsDescriptor DescriptorV14 { get; } = new(
        "scene-style-presentation-options-v1", StepAlias, PreviousProducerVersion, "Scene overlay style",
        "Choose packaged fonts, RGB colours and a point glyph. Mono8 uses the red channel; display composition promotes monochrome bases to RGB. Qualification captions and measured/expected semantics remain fixed.", Options());
    public static ProcessingNodeOptionsDescriptor Descriptor { get; } = new(
        "scene-style-presentation-options-v1", StepAlias, ProducerVersion, "Scene overlay style",
        "Choose packaged fonts, RGB colours and a point glyph. Mono8 uses the red channel; display composition promotes monochrome bases to RGB. Qualification captions and measured/expected semantics remain fixed.", Options());

    public static PresentationSceneLayerPayloadsV2 Create(ProjectedSceneV1 scene, ScenePresentationStyleV1 style,
        bool includeMarkers = true, bool includeLabels = true, bool includeConstellations = true,
        bool includeImageCircle = true, bool includeCardinalDirections = true,
        MeasuredStellarAssociationsV1? associations = null, bool expectedPositionDiagnostics = true,
        HorizonObstructionSceneEligibility? horizon = null, bool includeDeepSky = true,
        PresentationDeepSkyStyleV1? deepSkyStyle = null, bool allowCompatibleExposureAssociations = false)
    {
        ArgumentNullException.ThrowIfNull(style);
        style.Validate();
        return PresentationLayerProducers.FromProjectedSceneGroupsCore(scene, style.Annotation, includeMarkers, includeLabels,
            includeConstellations, includeImageCircle, includeCardinalDirections, associations, expectedPositionDiagnostics, style, horizon, includeDeepSky, deepSkyStyle, allowCompatibleExposureAssociations);
    }

    private static ImmutableArray<ProcessingOptionDescriptor> Options()
    {
        ImmutableArray<ProcessingOptionDescriptor> options =
        [
            ProcessingOptionDescriptor.Toggle("drawMarkers", "drawMarkers", "Show markers",
                "Draw markers and resolved solar-system outlines at the existing scene positions.", true),
            ProcessingOptionDescriptor.WholeNumber("markerRadius", "markerRadius", "Marker radius",
                "The radius of point markers; resolved bodies retain their existing outline rules.", 6, 0, 32, "px"),
            ProcessingOptionDescriptor.Toggle("drawLabels", "drawLabels", "Show labels",
                "Draw eligible labels using the existing measured/expected qualification rules.", true),
            ProcessingOptionDescriptor.WholeNumber("labelScale", "labelScale", "Label scale",
                "The existing label size multiplier.", 2, 1, 8, "×"),
            ProcessingOptionDescriptor.WholeNumber("maximumLabelCharacters", "maximumLabelCharacters", "Maximum label length",
                "The total label character budget; zero hides object labels. Expected markers stay complete or the label is suppressed.", 24, 0, 64, "characters"),
            ProcessingOptionDescriptor.RealNumber("maximumLabelMagnitude", "maximumLabelMagnitude", "Maximum label magnitude",
                "Select named stellar markers and labels through this magnitude; solar-system bodies keep their existing rules.", 2.5, -30, 30, "mag"),
            ProcessingOptionDescriptor.Toggle("drawConstellationLines", "drawConstellationLines", "Show constellation lines",
                "Draw the retained constellation selection with its existing colour and thickness.", true),
            ProcessingOptionDescriptor.TextCollection("constellationIds", "constellationIds", "Constellation IDs",
                "Draw only these retained scene constellation figures. An empty list draws all retained figures. IDs outside the installed display choices are retained; duplicates and source order are allowed.", 256, 16),
            ProcessingOptionDescriptor.Color(
                "constellationLineColor",
                "constellationLineRed",
                "constellationLineGreen",
                "constellationLineBlue",
                "Constellation line colour",
                "The colour of the constellation figure lines.",
                new PresentationColor(96, 160, 255)),
            ProcessingOptionDescriptor.WholeNumber(
                "constellationLineThickness",
                "constellationLineThickness",
                "Constellation line thickness",
                "The width of the constellation figure lines.",
                2,
                1,
                8,
                "px"),
            ProcessingOptionDescriptor.Toggle("drawImageCircle", "drawImageCircle", "Show image circle",
                "Draw the existing projection image circle when the scene supplies one.", true),
            ProcessingOptionDescriptor.Toggle("drawCardinalDirections", "drawCardinalDirections", "Show cardinal directions",
                "Draw the available N, E, S and W landmarks using the existing layout.", true),
            ProcessingOptionDescriptor.WholeNumber("cardinalScale", "cardinalScale", "Cardinal scale",
                "The existing cardinal-direction size multiplier.", 2, 1, 8, "×"),
            ProcessingOptionDescriptor.Toggle("expectedPositionDiagnostics", "expectedPositionDiagnostics", "Show expected star names",
                "Label catalog positions with (expected) when measured associations are unavailable. Turning this off keeps only qualified measured star and point-source planet labels.", true),
            .. DeepSkyOptionDescriptors.Presentation
        ];
        foreach (var (prefix, label, color) in new (string, string, PresentationColor)[]
        {
            ("marker", "Marker colour", new(144, 144, 144)), ("label", "Label colour", new(255, 255, 255)),
            ("cardinal", "Cardinal colour", new(255, 255, 255)), ("imageCircle", "Image circle colour", new(96, 96, 96))
        })
            options = options.Add(ProcessingOptionDescriptor.Color(prefix + "Color", prefix + "Red", prefix + "Green", prefix + "Blue",
                label, "RGB channels 0–255. Monochrome exports use red. Required scientific captions keep their fixed palette.", color));
        foreach (var prefix in new[] { "label", "cardinal" })
            options = options.Add(ProcessingOptionDescriptor.Font(prefix + "Font", prefix + "Font", prefix + " font",
                "Checksum-pinned Mono regular/bold or Plex regular. Face and emphasis are selected together; Plex bold is unavailable.",
                "MonoBold", ["MonoRegular", "MonoBold", "PlexRegular"]));
        return options.Add(ProcessingOptionDescriptor.Glyph("pointGlyph", "pointGlyph", "Point marker glyph",
            "Circle or crosshair at the existing projected position. This never makes a position measured.", "Circle", ["Circle", "Crosshair"]));
    }

    /// <summary>All readers require the exact scene-style producer and renderer for the new payload representation.</summary>
    public static bool MatchesRetainedLayer(PresentationLayerPayloadV1 payload, PresentationLayerV1 layer)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(layer);
        return payload.SchemaVersion != PresentationLayerPayloadV1.SceneStyleSchemaVersion ||
            layer.RendererVersion == PresentationLayerCompositor.SceneStyleAlgorithmVersion &&
            (layer.StyleVersion == ProducerVersion || layer.StyleVersion == PreviousProducerVersion);
    }
}
