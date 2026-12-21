using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.Processing;

/// <summary>Existing capture analysis controls, without replacing retained scientific inputs.</summary>
public static class CaptureAnalysisOptionDescriptors
{
    public const string CenteredAstrometryAlias = "ExposureMeasuredAstrometry";
    public static ProcessingNodeOptionsDescriptor Prediction { get; } = new(
        "astrometry-prediction-options-v1", "AstrometryPrediction", "canonical-projected-scene-v1",
        "Astrometry catalog prediction",
        "Project catalog stars from the captured rig and site for the optional measured branch.",
        [
            ProcessingOptionDescriptor.RealNumber("maximumMagnitude", "maximumMagnitude", "Maximum star magnitude",
                "Include catalog stars through this magnitude.", 5, -30, 30, "mag"),
            ProcessingOptionDescriptor.WholeNumber("maximumResults", "maximumResults", "Maximum star results",
                "Limit catalog stars after projection.", 2000, 1, ProjectedSceneJson.MaximumObjectCount, "stars")
        ]);

    public static ProcessingNodeOptionsDescriptor StellarAssociations { get; } = new(
        "measured-stellar-association-options-v1", "MeasuredStellarAssociations", MeasuredStellarAssociationRecipe.CurrentImplementationVersion,
        "Measured stellar associations",
        "Measure raw stars against this capture's retained projected scene. Association thresholds and label policy are preserved. Saving creates a draft; validate and activate it separately.",
        [
            ProcessingOptionDescriptor.Toggle("enabled", "enabled", "Enable measured stellar associations",
                "Run this node. Enabled dependents still require their measured inputs.", true),
            ProcessingOptionDescriptor.Toggle("useAstrometryPrediction", "useAstrometryPrediction", "Use independent catalog prediction",
                "Select this when the input is the AstrometryPrediction node.", false),
            ProcessingOptionDescriptor.Text("outputVariant", "outputVariant", "Measured association output variant",
                "Metadata output route. Update variant-specific dependent inputs separately.", "measured-stellar-associations-v1", 128, isIdentifier: true)
        ]);

    public static ProcessingNodeOptionsDescriptor StellarAssociationsV1 { get; } = new(
        "measured-stellar-association-options-v1", "MeasuredStellarAssociations", MeasuredStellarAssociationRecipe.V1ImplementationVersion,
        StellarAssociations.Title, StellarAssociations.Help, StellarAssociations.Options);

    public static ProcessingNodeOptionsDescriptor Astrometry { get; } = new(
        "measured-astrometry-options-v1", "MeasuredAstrometry", "measured-astrometry-v1", "Measured astrometry",
        "Configure the existing sampled background assessment. The retained catalog, clock, previous accepted assessment and solver settings are preserved. This does not change rig calibration or qualify measured positions.",
        [
            ProcessingOptionDescriptor.Toggle("useAstrometryPrediction", "useAstrometryPrediction", "Use independent catalog prediction",
                "Select this when this node and the associations both depend on AstrometryPrediction.", false),
            ProcessingOptionDescriptor.Text("outputVariant", "outputVariant", "Astrometry output variant",
                "Assessment metadata output route. Its retained context uses this variant plus -context.", "measured-astrometry-v1", 96, isIdentifier: true),
            ProcessingOptionDescriptor.WholeNumber("captureStride", "captureStride", "Capture stride",
                "Assess one admitted capture in this many. The existing minimum of 60 bounds live work; replay retains its original assessment.", 60, 60, 1_000_000, "captures")
        ]);

    public static ProcessingNodeOptionsDescriptor CenteredStellarAssociations { get; } = new(
        "exposure-stellar-association-options-v1", ExposureAssociationProducts.StepAlias, ExposureAssociationProducts.ImplementationVersion,
        "Exposure stellar associations",
        "Associate retained exposure centroids with the capture's independent catalog prediction. Association thresholds and label policy are preserved.",
        StellarAssociations.Options.Where(static option => option.Key != "useAstrometryPrediction"));

    public static ProcessingNodeOptionsDescriptor CenteredStellarAssociationsV1 { get; } = new(
        "exposure-stellar-association-options-v1", ExposureAssociationProducts.StepAlias, ExposureAssociationProducts.V1ImplementationVersion,
        CenteredStellarAssociations.Title, CenteredStellarAssociations.Help, CenteredStellarAssociations.Options);

    public static ProcessingNodeOptionsDescriptor CenteredAstrometry { get; } = new(
        "exposure-measured-astrometry-options-v1", CenteredAstrometryAlias, MeasuredAstrometryRecipe.AlgorithmVersion,
        "Exposure measured astrometry",
        "Configure sampled assessments of retained exposure centroids. The retained catalog, clock and solver settings are preserved.",
        [
            .. Astrometry.Options.Where(static option => option.Key == "outputVariant"),
            ProcessingOptionDescriptor.WholeNumber("captureStride", "captureStride", "Capture stride",
                "Use 1 to assess every centered exposure for plate-pair registration.", 60, 1, 1_000_000, "captures")
        ]);
}
