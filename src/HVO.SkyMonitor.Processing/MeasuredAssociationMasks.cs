using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;

namespace HVO.SkyMonitor.Processing;

/// <summary>Independent evidence sampled only when the matcher has no nearby pixel evidence.</summary>
internal sealed class MeasuredAssociationMasks(
    MeasuredAssociationMaskEvidenceV1 evidence,
    CloudAssessmentMaskV1? cloud,
    HorizonObstructionSceneEligibility? horizon,
    int width,
    int height)
{
    internal MeasuredAssociationMaskEvidenceV1 Evidence { get; } = evidence;

    internal static MeasuredAssociationMasks? Create(
        ProcessingArtifact raw, ProjectedSceneV1 scene,
        ProcessingArtifact? cloudArtifact, HorizonObstructionSceneEligibility? horizon)
    {
        var width = scene.ImageTransform.OutputWidthPixels;
        var height = scene.ImageTransform.OutputHeightPixels;
        var mask = ReadCloudMask(raw, cloudArtifact, width, height);
        var qualifiedHorizon = horizon is { IsQualified: true } && horizon.SceneIdentitySha256 == scene.SceneIdentitySha256
            ? horizon : null;
        if (mask is null && qualifiedHorizon is null)
            return null;

        return new(new(MeasuredAssociationMaskEvidenceV1.CurrentAlgorithmVersion, mask is null ? null : cloudArtifact!.ArtifactId,
            mask is null ? null : cloudArtifact!.ContentIdentitySha256,
            qualifiedHorizon?.IdentitySha256), mask, qualifiedHorizon, width, height);
    }

    internal string? ReasonAt(PixelPoint pixel)
    {
        // A known physical obstruction takes precedence where both masks cover the same prediction.
        if (horizon?.IsObstructed(pixel) == true)
            return MeasuredStellarAssociationReasonCodes.HorizonObstructed;
        if (cloud is null || pixel.X < 0 || pixel.X >= width || pixel.Y < 0 || pixel.Y >= height)
            return null;

        // Invert the estimator's floor-divided tile edges, including unequal tile sizes.
        var column = (int)(((long)((int)pixel.X + 1) * cloud.Width - 1) / width);
        var row = (int)(((long)((int)pixel.Y + 1) * cloud.Height - 1) / height);
        var index = checked(row * cloud.Width + column);
        return (cloud.Bits.Span[index >> 3] & (1 << (index & 7))) != 0
            ? MeasuredStellarAssociationReasonCodes.CloudMasked : null;
    }

    private static CloudAssessmentMaskV1? ReadCloudMask(ProcessingArtifact raw, ProcessingArtifact? cloud,
        int width, int height)
    {
        if (cloud is not
            {
                Role: FrameArtifactRole.Metadata, ProductKind: ProcessingProductKind.Metadata,
                SchemaVersion: CloudAssessmentV1.CurrentSchemaVersion,
                MediaType: StructuredProcessingProductContracts.CloudAssessmentMediaType,
                RecipeDescriptor: { Name: BuiltInProcessingRecipes.CloudAssessment } descriptor,
                SourceArtifactIds: [var currentId, var clearId]
            } ||
            cloud.CaptureId != raw.CaptureId || currentId != raw.ArtifactId || cloud.Compatibility != raw.Compatibility ||
            CloudAssessmentJson.Parse(cloud.Payload).Assessment is not
            {
                Status: CloudAssessmentStatus.Quantified, Quality: CloudAssessmentQuality.Good,
                Mask: { } mask, ClearReference.ArtifactId: var referenceId
            } assessment ||
            referenceId != clearId ||
            assessment.Calibration != CloudAssessmentRecipe.CreateCalibration(raw.Layout!, raw.Compatibility) ||
            assessment.Current != new CloudAssessmentSourceV1(raw.ArtifactId, raw.Role, raw.Variant, raw.RecipeIdentitySha256) ||
            !ExposureMeasurementProducts.Same(assessment.AssessmentIdentitySha256, cloud.ContentIdentitySha256) ||
            !ExposureMeasurementProducts.Same(assessment.RecipeIdentitySha256, cloud.RecipeIdentitySha256) ||
            !ExposureMeasurementProducts.Same(ProcessingIdentity.CreateRecipeIdentity(descriptor).IdentitySha256, cloud.RecipeIdentitySha256) ||
            cloud.ArtifactId != ProcessingIdentity.CreateArtifactId(ProcessingIdentity.CreateOutputIdentity(
                cloud.Role, cloud.Variant, cloud.RecipeIdentitySha256, cloud.SourceArtifactIds)))
            return null;

        return assessment.Regions.All(region =>
            region.X == (long)region.Column * width / mask.Width &&
            region.Y == (long)region.Row * height / mask.Height &&
            (long)region.X + region.Width == (long)(region.Column + 1) * width / mask.Width &&
            (long)region.Y + region.Height == (long)(region.Row + 1) * height / mask.Height) ? mask : null;
    }
}
