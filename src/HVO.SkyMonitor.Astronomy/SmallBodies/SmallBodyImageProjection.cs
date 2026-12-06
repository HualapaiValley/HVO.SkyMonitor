using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Astronomy.SmallBodies;

/// <summary>A projector bound to its configured rig or validated measured frame.</summary>
public sealed class SmallBodyImageProjection
{
    private readonly IImageProjector _projector;
    private readonly ProjectedSceneImageTransformV1? _nativeTransform;
    private readonly AstrometricFrameContext? _frame;

    private SmallBodyImageProjection(IImageProjector projector, ProjectedSceneImageTransformV1? transform,
        AstrometricFrameContext? frame)
    {
        _projector = projector;
        _nativeTransform = transform;
        _frame = frame;
    }

    public static SmallBodyImageProjection Configured(CameraRigConfig rig) =>
        new(ProjectorFactory.Create(RigProjectionContextFactory.Create(rig)), null, null);

    public static SmallBodyImageProjection Measured(OrbitalGeometryFacts evidence, AstrometricCalibration calibration,
        AstrometricFrameAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        evidence.ValidateMeasuredEvidence(calibration, assessment);
        var projector = ProjectorFactory.Create(AstrometricMapping.Projection(calibration, assessment));
        var transform = evidence.ProjectionCoordinates == OrbitalProjectionCoordinates.NativeSensor
            ? evidence.ImageTransform : null;
        return new(projector, transform, assessment.Frame);
    }

    internal void ValidateExposureTime(OrbitalTimeData data) =>
        data.ValidatePropagationInterval(_frame!.MidpointUtc, new(_frame.ExposureStartUtc, _frame.ExposureEndUtc));

    internal bool IsMeasured => _frame is not null;

    internal bool MatchesFrame(ObserverLocation observer, DateTimeOffset utc) =>
        _frame is not null && _frame.Observer == observer && _frame.MidpointUtc == utc;

    internal (PixelPoint? Pixel, SmallBodyLabelReason? Reason) Project(AltAzPoint geometric, AltAzPoint? refracted,
        HorizonObstructionEvaluator? horizon)
    {
        var reason = GeometricReason(geometric, horizon);
        if (reason is not null)
            return (null, reason);
        var pixel = _projector.Project(IsMeasured ? geometric : refracted ?? geometric);
        if (pixel is null)
            return (null, SmallBodyLabelReason.OutsideSensorBounds);
        if (_nativeTransform is not { } transform)
            return (pixel, null);
        return ProjectedSceneImageTransform.ContainsCrop(transform, pixel.Value)
            ? (ProjectedSceneImageTransform.Apply(transform, pixel.Value), null)
            : (null, SmallBodyLabelReason.OutsideSensorBounds);
    }

    internal static SmallBodyLabelReason? GeometricReason(AltAzPoint geometric, HorizonObstructionEvaluator? horizon)
    {
        if (geometric.AltitudeDegrees < 0)
            return SmallBodyLabelReason.BelowHorizon;
        return horizon?.Evaluate(geometric) switch
        {
            HorizonObstructionEligibility.Obstructed => SmallBodyLabelReason.HorizonObstructed,
            HorizonObstructionEligibility.Unknown or HorizonObstructionEligibility.Incompatible or HorizonObstructionEligibility.OutsideDomain
                => SmallBodyLabelReason.UnknownTerrain,
            _ => null
        };
    }
}
