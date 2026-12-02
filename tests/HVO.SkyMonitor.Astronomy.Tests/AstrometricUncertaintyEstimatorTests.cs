using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.Astronomy.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Astrometry")]
public sealed class AstrometricUncertaintyEstimatorTests
{
    private sealed record Solved(AstrometricCatalogData Catalog, AstrometricCalibration Calibration, AstrometricDetection[] Detections, AstrometricSolveResult Result);

    // The fixture adds uniform +-0.02 px centroid noise, whose standard deviation is 0.04 / sqrt(12).
    private static readonly double Sigma = .04 / Math.Sqrt(12);
    private static readonly FrameReadoutDescriptor FullFrame = new(512, 512, 0, 0, 512, 512, 1, 1, FrameBinningAlgorithm.IdentityV1, null, null);
    private static readonly Lazy<Solved> Accepted = new(() =>
    {
        var catalog = AstrometricTestFixture.Catalog(); var truth = AstrometricTestFixture.Truth(); var calibration = AstrometricTestFixture.Calibration(truth);
        var detections = AstrometricTestFixture.Centroids(catalog, truth, AstrometricTestFixture.Utc);
        var result = AstrometricSolver.Solve(AstrometricTestFixture.Frame(AstrometricTestFixture.Utc, seconds: 1), calibration, catalog, detections);
        Assert.IsTrue(result.Assessment.HasMeasuredMapping, result.Assessment.Reason); return new(catalog, calibration, detections, result);
    });

    [TestMethod]
    [DataRow(10000001L, false)]
    [DataRow(10000001L, true)]
    [DataRow(200000000L, false)]
    [DataRow(200000000L, true)]
    [DataRow(600000000L, false)]
    [DataRow(600000000L, true)]
    public void UnqualifiedExposure_WithholdsAllCovarianceEvenForAConsistentFit(long ticks, bool withCalibration)
    {
        // Midpoint centroids deliberately fit perfectly well: a residual gate alone cannot qualify an exposure.
        var f = WithExposure(ticks);
        var shared = withCalibration ? Shared(f.Calibration.Projection) : null;
        var covariances = Covariances(f, Sigma);
        var u = Estimate(f, covariances, shared: shared, readout: FullFrame);
        Assert.IsTrue(f.Result.Assessment.HasMeasuredMapping);
        Assert.IsNotNull(new AstrometricMapping(f.Calibration, f.Result.Assessment).PixelToSky(new(256, 256)));
        Assert.AreEqual("exposure-not-qualified", u.ReasonCode);
        Assert.AreNotEqual(new AstrometricUncertaintyOptions().IdentitySha256, u.OptionsIdentitySha256);
        Assert.AreEqual(new AstrometricUncertaintyOptions().IdentityForExposure(TimeSpan.FromTicks(ticks)), u.OptionsIdentitySha256);
        Assert.IsFalse(u.IsAvailable);
        Assert.IsNull(u.Estimate);
        Assert.IsNull(u.Validity.ChiSquare);
        Assert.IsNull(u.SharedCalibration.Sensitivity);
        foreach (var component in new[] { u.ConditionalFit, u.Systematic, u.SharedCalibration.Pose, u.Total })
        {
            Assert.AreEqual(AstrometricUncertaintyEstimator.Withheld, component.Status);
            Assert.AreEqual(u.ReasonCode, component.ReasonCode);
            Assert.IsNull(component.Covariance);
            Assert.IsNull(component.BoresightStandardErrorDegrees);
            Assert.IsNull(component.RollStandardErrorDegrees);
            Assert.IsNull(component.FocalScaleStandardError);
        }
        Assert.AreEqual(f.Result.Assessment.Frame.ExposureStartUtc, u.Conventions.ExposureStartUtc);
        Assert.AreEqual(f.Result.Assessment.Frame.ExposureEndUtc, u.Conventions.ExposureEndUtc);
        Assert.AreEqual(AstrometricTestFixture.Utc, u.Conventions.MidpointUtc);
        Assert.AreEqual(u.IdentitySha256, Estimate(f, covariances, shared: shared, readout: FullFrame).IdentitySha256);
        AstrometricUncertaintyEvidence.ValidateInputs(u, f.Result.Assessment, f.Calibration, f.Detections,
            covariances, f.Result.Associations, AstrometricClockFacts.NotSupplied, FullFrame, new(), new(), shared);
        if (shared is not null)
            Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEstimator.CrossCovariance(u, u, shared));
    }

    [TestMethod]
    [DataRow(9999999L)]
    [DataRow(10000000L)]
    public void QualifiedExposureBoundary_PreservesOneSecondNumerics(long ticks)
    {
        var f = WithExposure(ticks);
        var baseline = Estimate(Accepted.Value, Covariances(Accepted.Value, Sigma));
        var u = Estimate(f, Covariances(f, Sigma));
        Assert.IsTrue(u.IsAvailable, u.Reason);
        Assert.AreEqual(new AstrometricUncertaintyOptions().IdentitySha256, u.OptionsIdentitySha256);
        Assert.AreEqual(Numerics(baseline), Numerics(u));
        Console.WriteLine("NUMERICAL_BASELINE " + Numerics(u));
    }

    [TestMethod]
    public void QualificationResult_UsesProductionNumericsAndCannotBePublished()
    {
        var frame = Accepted.Value;
        var covariances = Covariances(frame, Sigma);
        var shared = Shared(frame.Calibration.Projection);
        var production = Estimate(frame, covariances, shared: shared, readout: FullFrame);
        var diagnostic = AstrometricUncertaintyEstimator.EstimateForLongExposureQualification(frame.Calibration, frame.Catalog,
            new(), frame.Result, frame.Detections, covariances, FullFrame, shared, new());

        Assert.IsTrue(production.IsAvailable, production.Reason);
        Assert.AreEqual(AstrometricUncertaintyEstimator.Available, production.SharedCalibration.Status);
        Assert.AreEqual(Numerics(production), Numerics(diagnostic));
        Assert.AreEqual(AstrometricUncertaintyEstimator.QualificationSchema, diagnostic.SchemaVersion);
        Assert.AreNotEqual(production.IdentitySha256, diagnostic.IdentitySha256);
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEvidence.Validate(diagnostic, frame.Result.Assessment));
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEstimator.CrossCovariance(diagnostic, production, shared));
        AstrometricUncertaintyEvidence.Validate(production, frame.Result.Assessment);
    }

    [TestMethod]
    [DataRow(10000001L)]
    [DataRow(200000000L)]
    [DataRow(600000000L)]
    public void RetainedEvidence_RejectsRehashedAvailableCovarianceAboveQualifiedExposure(long ticks)
    {
        var f = WithExposure(ticks);
        var shared = Shared(f.Calibration.Projection);
        var u = Estimate(Accepted.Value, Covariances(Accepted.Value, Sigma), shared: shared, readout: FullFrame);
        // Rebind a short-frame result with fully consistent lineage, as an old estimator could have released it.
        u = u with
        {
            AssessmentIdentitySha256 = f.Result.Assessment.IdentitySha256,
            Conventions = AstrometricUncertaintyEstimator.Conventions(f.Result.Assessment),
            IdentitySha256 = string.Empty
        };
        u = u with { IdentitySha256 = AstrometricIdentity.Hash(u) };
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEvidence.Validate(u, f.Result.Assessment));
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEstimator.CrossCovariance(u, u, shared));
    }

    [TestMethod]
    public void UnqualifiedExposure_PreservesInputValidationCancellationAndRejectedAssessmentReason()
    {
        var f = WithExposure(TimeSpan.TicksPerSecond * 20);
        Assert.Throws<ArgumentException>(() => Estimate(f, [new(f.Detections[0].Index, -1, 0, 1)]));
        Assert.Throws<ArgumentException>(() => Estimate(f, Covariances(f, Sigma), readout: FullFrame with { NativeWidth = 511 }));
        Assert.Throws<OperationCanceledException>(() => AstrometricUncertaintyEstimator.Estimate(f.Calibration, f.Catalog,
            new(), f.Result, f.Detections, Covariances(f, Sigma), AstrometricClockFacts.NotSupplied,
            cancellationToken: new CancellationToken(true)));
        var rejected = AstrometricSolver.Solve(f.Result.Assessment.Frame, f.Calibration, f.Catalog, f.Detections.Take(5).ToArray());
        var u = AstrometricUncertaintyEstimator.Estimate(f.Calibration, f.Catalog, new(), rejected,
            f.Detections.Take(5).ToArray(), [], AstrometricClockFacts.NotSupplied);
        Assert.AreEqual("assessment-not-accepted", u.ReasonCode);
    }

    private static Solved WithExposure(long ticks)
    {
        var f = Accepted.Value;
        var start = AstrometricTestFixture.Utc.AddTicks(-ticks / 2);
        var assessment = f.Result.Assessment with
        {
            Frame = f.Result.Assessment.Frame with
            { ExposureStartUtc = start, ExposureEndUtc = start.AddTicks(ticks) },
            IdentitySha256 = string.Empty
        };
        assessment = assessment with { IdentitySha256 = AstrometricIdentity.Hash(assessment) };
        return f with { Result = new(assessment, f.Result.Associations, f.Result.Metrics) };
    }

    private static string Numerics(AstrometricFrameUncertainty u) => System.Text.Json.JsonSerializer.Serialize(new
    { u.Estimate, u.Centroid, u.ConditionalFit, u.Systematic, u.SharedCalibration, u.Total, u.ClockComponent, u.Validity });

    [TestMethod]
    public void ExposurePolicyIdentity_PreservesLegacySettingsAndVersionsOnlyUnsupportedDurations()
    {
        var options = new AstrometricUncertaintyOptions();
        var legacy = AstrometricIdentity.Hash(new { schema = "astrometric-frame-uncertainty-v1", options = options with { } });
        Assert.AreEqual(legacy, options.IdentitySha256);
        Assert.AreEqual(legacy, options.IdentityForExposure(TimeSpan.Zero));
        Assert.AreEqual(legacy, options.IdentityForExposure(TimeSpan.FromSeconds(1)));
        Assert.AreNotEqual(legacy, options.IdentityForExposure(TimeSpan.FromTicks(TimeSpan.TicksPerSecond + 1)));
        Assert.AreEqual(options.IdentityForExposure(TimeSpan.FromSeconds(20)), options.IdentityForExposure(TimeSpan.FromSeconds(60)));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.IdentityForExposure(TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.IdentityForExposure(TimeSpan.FromDays(1).Add(TimeSpan.FromTicks(1))));
    }

    [TestMethod]
    public void AcceptedFrame_PublishesSeparateComponentsBoundToEveryIdentity()
    {
        var f = Accepted.Value; var u = Estimate(f, Covariances(f, Sigma));
        Assert.AreEqual(AstrometricUncertaintyEstimator.Available, u.Status, u.Reason); Assert.IsTrue(u.IsAvailable);
        Assert.AreEqual(AstrometricFrameUncertainty.CurrentSchemaVersion, u.SchemaVersion);
        Assert.AreEqual(f.Result.Assessment.IdentitySha256, u.AssessmentIdentitySha256); Assert.AreEqual(f.Calibration.IdentitySha256, u.CalibrationIdentitySha256);
        Assert.AreEqual(f.Catalog.IdentitySha256, u.CatalogIdentitySha256); Assert.AreEqual(f.Catalog.SelectionIdentitySha256, u.CatalogSelectionIdentitySha256);
        Assert.AreEqual(new AstrometricSolverOptions().IdentitySha256, u.SolverSettingsIdentitySha256);
        Assert.AreEqual(new AstrometricUncertaintyOptions().IdentitySha256, u.OptionsIdentitySha256);
        var frame = f.Result.Assessment.Frame;
        Assert.AreEqual(new AstrometricConventionIdentity(frame.ExposureStartUtc, frame.ExposureEndUtc, frame.MidpointUtc, "utc", "J2000.0",
            AstrometricConventions.CoordinateModel, "none-fixed-position-catalog-baseline", "topocentric-horizontal-enu-at-exposure-midpoint",
            AstrometricConventions.Refraction, AstrometricConventions.PixelCoordinates, "enu-rotation-vector-radians-then-log-focal-scale"), u.Conventions);

        Assert.AreEqual(f.Result.Associations.Count(a => !a.Verification), u.Centroid.FittingStars);
        Assert.AreEqual("consistent-with-residuals-unvalidated-probability", u.Centroid.Status);
        Assert.AreEqual(Sigma, u.Centroid.MedianMajorSigmaPixels!.Value, 1e-12);
        Assert.AreEqual("consistent", u.Validity.Status);
        Assert.IsLessThan(u.Validity.ChiSquareLimit!.Value, u.Validity.ChiSquare!.Value); Assert.IsLessThan(u.Validity.HeldOutChiSquareLimit!.Value, u.Validity.HeldOutChiSquare!.Value);
        Assert.IsLessThan(.001, u.Estimate!.OffsetFromAcceptedDegrees);

        Assert.AreEqual(AstrometricUncertaintyEstimator.Available, u.ConditionalFit.Status); Assert.HasCount(16, u.ConditionalFit.Covariance!);
        Assert.IsTrue(u.ConditionalFit.BoresightStandardErrorDegrees is > 0 and < .01 && u.ConditionalFit.RollStandardErrorDegrees is > 0 and < .01);
        Assert.AreEqual("declared-zero-budget", u.Systematic.ReasonCode); Assert.IsTrue(u.Systematic.Covariance!.All(v => v == 0));
        Assert.AreEqual("shared-calibration-covariance-not-supplied", u.SharedCalibration.ReasonCode);
        Assert.AreEqual(AstrometricUncertaintyEstimator.Withheld, u.Total.Status); Assert.IsNull(u.Total.Covariance);
        Assert.AreEqual("clock-facts-not-supplied", u.ClockComponent.ReasonCode);

        Assert.AreEqual(u.IdentitySha256, Estimate(f, Covariances(f, Sigma)).IdentitySha256, "Deterministic for identical inputs.");
        Assert.AreNotEqual(u.IdentitySha256, Estimate(f, Covariances(f, Sigma), options: new(SystematicPixelSigma: .001)).IdentitySha256);
        Assert.AreNotEqual(u.MeasurementInputIdentitySha256, Estimate(f, Covariances(f, Sigma * 1.01)).MeasurementInputIdentitySha256);
    }

    [TestMethod]
    public void SharedCalibration_CompletesTotalAndCrossCovarianceUsesOneSensitivity()
    {
        var f = Accepted.Value; var shared = Shared(f.Calibration.Projection);
        var u = Estimate(f, Covariances(f, Sigma), shared: shared, readout: FullFrame);
        Assert.AreEqual(AstrometricUncertaintyEstimator.Available, u.SharedCalibration.Status, u.SharedCalibration.ReasonCode);
        Assert.AreEqual(shared.IdentitySha256, u.SharedCalibration.CalibrationCovarianceIdentitySha256);
        Assert.AreEqual(AstrometricUncertaintyEstimator.Available, u.Total.Status);
        for (var i = 0; i < 16; i++)
            Assert.AreEqual(u.ConditionalFit.Covariance![i] + u.Systematic.Covariance![i] + u.SharedCalibration.Pose.Covariance![i], u.Total.Covariance![i], 1e-24);
        var cross = AstrometricUncertaintyEstimator.CrossCovariance(u, u, shared);
        for (var i = 0; i < 16; i++) Assert.AreEqual(u.SharedCalibration.Pose.Covariance![i], cross[i], 1e-12 * Math.Abs(u.SharedCalibration.Pose.Covariance[i]) + 1e-30);
        Assert.IsGreaterThan(u.ConditionalFit.FocalScaleStandardError!.Value, u.Total.FocalScaleStandardError!.Value);

        var other = Shared(f.Calibration.Projection, 2);
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEstimator.CrossCovariance(u, u, other));
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEstimator.CrossCovariance(u, Estimate(f, Covariances(f, Sigma)), shared));
    }

    [TestMethod]
    public void IncompatibleReuse_IsRejectedRatherThanPropagated()
    {
        var f = Accepted.Value; var covariances = Covariances(f, Sigma);
        var moved = Shared(f.Calibration.Projection with { PrincipalPointX = f.Calibration.Projection.PrincipalPointX + .5 });
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, shared: moved, readout: FullFrame));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, shared: Shared(f.Calibration.Projection)));
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEstimator.Estimate(f.Calibration, f.Catalog, new(MinimumFocalScale: .95), f.Result, f.Detections,
            covariances, AstrometricClockFacts.NotSupplied));
        Assert.Throws<ArgumentException>(() => Estimate(f, [.. covariances, new(f.Detections.Max(d => d.Index) + 1, 1, 0, 1)]));
        Assert.Throws<ArgumentException>(() => Estimate(f, [.. covariances.Skip(1), covariances[1]]));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, clock: new("kernel-adjtimex", AstrometricClockSynchronization.Synchronized, -1, null)));
        Assert.Throws<ArgumentException>(() => new AstrometricCalibrationCovariance(AstrometricTestFixture.Hash("s"), f.Calibration.Projection,
            new(OpticalCalibrationCovariance.ResidualScaledMarginal, [OpticalCalibrationCovariance.RadialK1, OpticalCalibrationCovariance.RadialK1], [1, 0, 0, 1])));
        Assert.Throws<ArgumentException>(() => new AstrometricCalibrationCovariance(AstrometricTestFixture.Hash("s"), f.Calibration.Projection,
            new(OpticalCalibrationCovariance.ResidualScaledMarginal, [OpticalCalibrationCovariance.PrincipalPointX, OpticalCalibrationCovariance.PrincipalPointY], [1, 2, 2, 1])));
    }

    [TestMethod]
    public void UnsupportedCases_WithholdEveryComponentWithActionableReasons()
    {
        var f = Accepted.Value;
        var missing = Estimate(f, []);
        Assert.AreEqual("centroid-covariance-missing", missing.ReasonCode); Assert.IsFalse(missing.IsAvailable);
        Assert.IsTrue(new[] { missing.ConditionalFit, missing.Systematic, missing.SharedCalibration.Pose, missing.Total }.All(c => c.Covariance is null && c.Status == AstrometricUncertaintyEstimator.Withheld));
        Assert.AreEqual("insufficient-fitting-stars", Estimate(f, Covariances(f, Sigma), options: new(MinimumFittingStars: 10000)).ReasonCode);

        // Claimed centroid covariance ten times too small: residuals expose it, so nothing is published.
        var optimistic = Estimate(f, Covariances(f, Sigma / 10));
        Assert.AreEqual("model-invalid-residual-excess", optimistic.ReasonCode); Assert.AreEqual("inconsistent-with-residuals", optimistic.Centroid.Status);
        Assert.IsNotNull(optimistic.Estimate); Assert.IsNull(optimistic.ConditionalFit.Covariance);
        // The same claim with a declared systematic floor of the actual size is consistent again.
        Assert.IsTrue(Estimate(f, Covariances(f, Sigma / 10), options: new(SystematicPixelSigma: Sigma)).IsAvailable);

        var rejected = AstrometricSolver.Solve(f.Result.Assessment.Frame, f.Calibration, f.Catalog, f.Detections.Take(5).ToArray());
        Assert.IsFalse(rejected.Assessment.HasMeasuredMapping);
        var notAccepted = AstrometricUncertaintyEstimator.Estimate(f.Calibration, f.Catalog, new(), rejected, f.Detections.Take(5).ToArray(), [], AstrometricClockFacts.NotSupplied);
        Assert.AreEqual("assessment-not-accepted", notAccepted.ReasonCode);
    }

    [TestMethod]
    public void HeldOutPredictionThatCannotRun_WithholdsInsteadOfPublishing()
    {
        var f = Accepted.Value;
        var verification = f.Result.Associations.Where(a => a.Verification).Select(a => a.DetectionIndex).ToHashSet();
        Assert.IsGreaterThanOrEqualTo(4, verification.Count);
        var missing = Estimate(f, [.. Covariances(f, Sigma).Where(c => !verification.Contains(c.DetectionIndex))]);
        Assert.AreEqual("held-out-covariance-missing", missing.ReasonCode); Assert.IsFalse(missing.IsAvailable); Assert.IsNull(missing.ConditionalFit.Covariance);
        var insufficient = Estimate(f, Covariances(f, Sigma), options: new(MinimumHeldOutStars: verification.Count + 1));
        Assert.AreEqual("insufficient-held-out-stars", insufficient.ReasonCode); Assert.IsFalse(insufficient.IsAvailable);
        Assert.IsTrue(Estimate(f, Covariances(f, Sigma), options: new(MinimumHeldOutStars: verification.Count)).IsAvailable);
    }

    [TestMethod]
    public void ReadoutDeclaration_IsValidatedAndBoundEvenWhenItLeavesTheProjectionUnchanged()
    {
        var f = Accepted.Value; var covariances = Covariances(f, Sigma);
        FrameReadoutDescriptor Binned(FrameBinningAlgorithm algorithm) => new(1024, 1024, 0, 0, 1024, 1024, 2, 2, algorithm, null, null);
        var estimates = new[]
        {
            Estimate(f, covariances), Estimate(f, covariances, readout: FullFrame), Estimate(f, covariances, readout: FullFrame with { CfaOriginX = 0, CfaOriginY = 0 }),
            Estimate(f, covariances, readout: Binned(FrameBinningAlgorithm.ChargeSumV1)), Estimate(f, covariances, readout: Binned(FrameBinningAlgorithm.DigitalSumV1))
        };
        Assert.IsNull(estimates[0].ReadoutIdentitySha256);
        Assert.IsTrue(estimates.All(u => u.IsAvailable));
        Assert.IsTrue(estimates.All(u => u.ConditionalFit.Covariance!.SequenceEqual(estimates[0].ConditionalFit.Covariance!)), "Geometry, and so the propagation, is unchanged.");
        Assert.AreEqual(4, estimates.Skip(1).Select(u => u.ReadoutIdentitySha256).Distinct().Count());
        Assert.AreEqual(5, estimates.Select(u => u.IdentitySha256).Distinct().Count());

        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, readout: FullFrame with { BinningAlgorithm = FrameBinningAlgorithm.ChargeSumV1 }));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, readout: Binned(FrameBinningAlgorithm.IdentityV1)));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, readout: FullFrame with { CfaOriginX = 0 }));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, readout: FullFrame with { CfaOriginX = 1, CfaOriginY = 0 }));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, readout: Binned(FrameBinningAlgorithm.ChargeSumV1) with { CfaOriginX = 0, CfaOriginY = 0 }));
        Assert.Throws<ArgumentException>(() => Estimate(f, covariances, readout: new(1024, 1024, 0, 0, 1024, 1024, 1, 1, FrameBinningAlgorithm.IdentityV1, null, null)));
    }

    [TestMethod]
    public void ClockFacts_BoundHorizontalPoseOnlyAndNeverEnterTheTotal()
    {
        var f = Accepted.Value; var covariances = Covariances(f, Sigma); var shared = Shared(f.Calibration.Projection);
        var none = Estimate(f, covariances, shared: shared, readout: FullFrame);
        var synchronized = Estimate(f, covariances, shared: shared, readout: FullFrame,
            clock: new("kernel-adjtimex", AstrometricClockSynchronization.Synchronized, .2, .05));
        Assert.AreEqual("bounded", synchronized.ClockComponent.Status);
        Assert.AreEqual(.2 * 360.98564736629 / 86400, synchronized.ClockComponent.MaximumHorizontalRotationDegrees!.Value, 1e-15);
        Assert.AreEqual(.05 * 360.98564736629 / 86400, synchronized.ClockComponent.EstimatedHorizontalRotationDegrees!.Value, 1e-15);
        Assert.IsFalse(synchronized.ClockComponent.AffectsEquatorialMapping);
        CollectionAssert.AreEqual(none.Total.Covariance!.ToArray(), synchronized.Total.Covariance!.ToArray());
        Assert.AreNotEqual(none.IdentitySha256, synchronized.IdentitySha256);
        foreach (var (state, code) in new[] { (AstrometricClockSynchronization.Unsynchronized, "clock-unsynchronized"), (AstrometricClockSynchronization.Unknown, "clock-synchronization-unknown") })
        {
            var u = Estimate(f, covariances, clock: new("kernel-adjtimex", state, .2, .05));
            Assert.AreEqual(code, u.ClockComponent.ReasonCode); Assert.IsNull(u.ClockComponent.MaximumHorizontalRotationDegrees); Assert.IsTrue(u.IsAvailable);
        }
        Assert.AreEqual("clock-maximum-error-unreported", Estimate(f, covariances, clock: new("kernel-adjtimex", AstrometricClockSynchronization.Synchronized, null, null)).ClockComponent.ReasonCode);
    }

    [TestMethod]
    public void RetainedEvidencePreservesNativePartialWithholdAndIndependentClockSemantics()
    {
        var f = Accepted.Value;
        var shared = Shared(f.Calibration.Projection);
        foreach (var covariance in new[] { Covariances(f, Sigma), Covariances(f, Sigma / 10), Array.Empty<AstrometricPixelCovariance>() })
            foreach (var session in new AstrometricCalibrationCovariance?[] { null, shared })
                foreach (var clock in new[] { AstrometricClockFacts.NotSupplied,
                    new AstrometricClockFacts("host", AstrometricClockSynchronization.Synchronized, .2, .05),
                    new AstrometricClockFacts("host", AstrometricClockSynchronization.Unsynchronized, .2, .05) })
                {
                    var value = Estimate(f, covariance, clock, session, FullFrame);
                    var before = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);
                    AstrometricUncertaintyEvidence.Validate(value, f.Result.Assessment);
                    AstrometricUncertaintyEvidence.ValidateInputs(value, f.Result.Assessment, f.Calibration,
                        f.Detections, covariance, f.Result.Associations, clock, FullFrame, new(), new(), session);
                    CollectionAssert.AreEqual(before, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value));
                }
    }

    [TestMethod]
    [DataRow(90d)]
    [DataRow(89.9999999d)]
    [DataRow(89.99999d)]
    [DataRow(89.99d)]
    [DataRow(89.9d)]
    [DataRow(89.5d)]
    public void RetainedPosePreservesTheFittedBoresightAtZenith(double altitude)
    {
        var tilt = double.DegreesToRadians(90 - altitude);
        var fitted = AstrometricRotation.Identity.Increment(0, 0, .7).Increment(-.6 * tilt, .8 * tilt, 0);
        var retained = AstrometricRotation.FromPose(fitted.ToPose());
        Assert.IsLessThan(1e-15, (fitted.Z - retained.Z).Length);
    }

    [TestMethod]
    [DataRow(90d, 24)]
    [DataRow(89.99999d, 4)]
    [DataRow(89.99d, 4)]
    [DataRow(89.9d, 4)]
    [DataRow(89.5d, 4)]
    public void NoisyAllSkyFitsPublishVerifiableUncertainty(double altitude, int realizations)
    {
        var utc = AstrometricTestFixture.Utc;
        var truth = AstrometricTestFixture.Truth() with { BoresightAltitudeDegrees = altitude, BoresightAzimuthDegrees = 0, RollDegrees = 0 };
        var calibration = AstrometricTestFixture.Calibration(truth);
        var catalog = AstrometricTestFixture.Catalog();
        var frame = AstrometricTestFixture.Frame(utc, seconds: 1);
        var shared = Shared(calibration.Projection);
        var options = new AstrometricUncertaintyOptions(SystematicPixelSigma: .01, CommonModePixelSigma: .005);
        AstrometricFrameAssessment? prior = null;
        for (var seed = 0; seed < realizations; seed++)
        {
            var detections = AstrometricTestFixture.Centroids(catalog, truth, utc, seed);
            var result = prior is null ? AstrometricSolver.Solve(frame, calibration, catalog, detections)
                : AstrometricSolver.Refine(frame, calibration, catalog, detections, prior);
            Assert.IsTrue(result.Assessment.HasMeasuredMapping, result.Assessment.Reason);
            prior = result.Assessment;
            var solved = new Solved(catalog, calibration, detections, result);
            var covariances = Covariances(solved, Sigma);
            var value = Estimate(solved, covariances, shared: shared, readout: FullFrame, options: options);
            Assert.AreEqual(AstrometricUncertaintyEstimator.Available, value.Total.Status, value.Reason);

            var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);
            var retained = System.Text.Json.JsonSerializer.Deserialize<AstrometricFrameUncertainty>(json)!;
            AstrometricUncertaintyEvidence.ValidateInputs(retained, result.Assessment, calibration, detections,
                covariances, result.Associations, AstrometricClockFacts.NotSupplied, FullFrame, new(), options, shared);
        }
    }

    [TestMethod]
    [DataRow(90d, 0d)]
    [DataRow(90d, 73d)]
    [DataRow(89.9999999d, 73d)]
    [DataRow(89.9999994d, 0d)]
    [DataRow(89.99999d, 73d)]
    [DataRow(89.9999d, 73d)]
    [DataRow(89.999d, 73d)]
    [DataRow(89.99d, -112d)]
    [DataRow(35d, 73d)]
    [DataRow(-89.999d, 73d)]
    [DataRow(-89.99999d, 73d)]
    [DataRow(-90d, 73d)]
    public void RetainedErrorsMatchTheBoresightAndRejectSmallRehashedMismatches(double altitude, double roll)
    {
        var f = Accepted.Value;
        var value = Estimate(f, Covariances(f, Sigma));
        var estimate = value.Estimate! with { BoresightAltitudeDegrees = altitude, BoresightAzimuthDegrees = 90, RollDegrees = roll };
        // Looking east gives Z = (cos alt, 0, sin alt). Roll variance is Zᵀ C Z and the perpendicular trace is the rest.
        double[] covariance = [4e-10, .2e-10, 1e-10, 0, .2e-10, 3e-10, -.3e-10, 0, 1e-10, -.3e-10, 2e-10, 0, 0, 0, 0, .25e-10];
        var (up, east) = Math.SinCos(double.DegreesToRadians(altitude));
        var rollVariance = 4e-10 * east * east + 2e-10 * east * up + 2e-10 * up * up;
        var boresightVariance = 9e-10 - rollVariance;
        var component = new AstrometricPoseCovarianceComponent("available", "available", covariance,
            double.RadiansToDegrees(Math.Sqrt(boresightVariance)), double.RadiansToDegrees(Math.Sqrt(rollVariance)), estimate.FocalScale * .5e-5);
        void Validate(AstrometricPoseCovarianceComponent candidate)
        {
            var evidence = value with { Estimate = estimate, ConditionalFit = candidate, IdentitySha256 = string.Empty };
            AstrometricUncertaintyEvidence.Validate(evidence with { IdentitySha256 = AstrometricIdentity.Hash(evidence) }, f.Result.Assessment);
        }

        Validate(component);
        const double mismatch = 1 + 4e-12;
        var changedCovariance = (double[])covariance.Clone();
        changedCovariance[10] *= mismatch * mismatch;
        foreach (var altered in new[]
        {
            component with { BoresightStandardErrorDegrees = component.BoresightStandardErrorDegrees * mismatch },
            component with { RollStandardErrorDegrees = component.RollStandardErrorDegrees * mismatch },
            component with { FocalScaleStandardError = component.FocalScaleStandardError * mismatch },
            component with { Covariance = changedCovariance },
            // Moving variance between pointing and roll preserves the trace while corrupting both summaries.
            component with { BoresightStandardErrorDegrees = double.RadiansToDegrees(Math.Sqrt(boresightVariance - 1e-20)),
                RollStandardErrorDegrees = double.RadiansToDegrees(Math.Sqrt(rollVariance + 1e-20)) }
        })
        {
            var exception = Assert.Throws<ArgumentException>(() => Validate(altered));
            Assert.AreEqual("component", exception.ParamName);
        }
    }

    [TestMethod]
    public void RetainedErrorsDoNotLeakRollVarianceIntoBoresight()
    {
        const double altitude = 89.9999994d;
        const double rollVariance = 1e-8;
        const double pointingVariance = 1e-22;
        var (up, east) = Math.SinCos(double.DegreesToRadians(altitude));
        // Diagonal variances in the boresight frame, expressed in the east/north/up frame.
        var eastUp = (rollVariance - pointingVariance) * east * up;
        double[] covariance =
        [
            pointingVariance * up * up + rollVariance * east * east, 0, eastUp, 0,
            0, pointingVariance, 0, 0,
            eastUp, 0, pointingVariance * east * east + rollVariance * up * up, 0,
            0, 0, 0, pointingVariance
        ];
        var f = Accepted.Value;
        var value = Estimate(f, Covariances(f, Sigma));
        var estimate = value.Estimate! with { BoresightAltitudeDegrees = altitude, BoresightAzimuthDegrees = 90, RollDegrees = 0 };
        var boresightError = double.RadiansToDegrees(Math.Sqrt(2 * pointingVariance));
        var rollError = double.RadiansToDegrees(Math.Sqrt(rollVariance));
        var component = AstrometricUncertaintyEstimator.Component(covariance, estimate);
        Assert.AreEqual(boresightError, component.BoresightStandardErrorDegrees!.Value, 1e-12 * boresightError);
        Assert.AreEqual(rollError, component.RollStandardErrorDegrees!.Value, 1e-12 * rollError);

        var retained = value with
        {
            Estimate = estimate,
            ConditionalFit = component with { BoresightStandardErrorDegrees = boresightError, RollStandardErrorDegrees = rollError },
            IdentitySha256 = string.Empty
        };
        AstrometricUncertaintyEvidence.Validate(retained with { IdentitySha256 = AstrometricIdentity.Hash(retained) }, f.Result.Assessment);
    }

    [TestMethod]
    // Standard errors retained by the v1 projection on 1ace8d4b1.
    [DataRow(89.999d, 0.000810228120129349, 0.005729585950438708)]
    [DataRow(-89.999d, 0.000810341257222142, 0.005729569950438709)]
    [DataRow(90d, 0.0008102846845413953, 0.005729577951308232)]
    [DataRow(-90d, 0.0008102846845413957, 0.005729577951308232)]
    public void RetainedV1ErrorsRemainValid(double altitude, double boresightError, double rollError)
    {
        var f = Accepted.Value;
        var value = Estimate(f, Covariances(f, Sigma));
        var estimate = value.Estimate! with { BoresightAltitudeDegrees = altitude, BoresightAzimuthDegrees = 90, RollDegrees = 73 };
        double[] covariance = [1e-10, 0, 8e-10, 0, 0, 1e-10, 0, 0, 8e-10, 0, 1e-8, 0, 0, 0, 0, 1e-10];
        var component = new AstrometricPoseCovarianceComponent("available", "available", covariance,
            boresightError, rollError, estimate.FocalScale * 1e-5);
        var retained = value with { Estimate = estimate, ConditionalFit = component, IdentitySha256 = string.Empty };
        AstrometricUncertaintyEvidence.Validate(retained with { IdentitySha256 = AstrometricIdentity.Hash(retained) }, f.Result.Assessment);
    }

    [TestMethod]
    [DataRow("dimension")]
    [DataRow("nonfinite")]
    [DataRow("asymmetric")]
    [DataRow("indefinite")]
    [DataRow("negative-variance")]
    [DataRow("wrong-standard-error")]
    [DataRow("wrong-total")]
    [DataRow("missing-contributor")]
    [DataRow("wrong-sensitivity")]
    public void RetainedEvidenceRejectsRehashedMalformedAvailableCovariance(string mutation)
    {
        var f = Accepted.Value;
        var value = Estimate(f, Covariances(f, Sigma), shared: Shared(f.Calibration.Projection), readout: FullFrame);
        var c = value.ConditionalFit.Covariance!.ToArray();
        switch (mutation)
        {
            case "dimension": c = new double[15]; break;
            case "nonfinite": c[0] = double.PositiveInfinity; break;
            case "asymmetric": c[1] += 1; break;
            case "indefinite": c[1] = c[4] = 2 * Math.Sqrt(c[0] * c[5]); break;
            case "negative-variance": c[0] = -c[0]; break;
        }
        value = value with { ConditionalFit = value.ConditionalFit with { Covariance = c } };
        if (mutation == "wrong-standard-error") value = value with
        { ConditionalFit = value.ConditionalFit with { RollStandardErrorDegrees = value.ConditionalFit.RollStandardErrorDegrees * 2 } };
        if (mutation == "wrong-total") value = value with
        {
            Total = value.Total with
            {
                Covariance = new double[16],
                BoresightStandardErrorDegrees = 0,
                RollStandardErrorDegrees = 0,
                FocalScaleStandardError = 0
            }
        };
        if (mutation == "missing-contributor") value = value with
        { Systematic = new("withheld", "missing", null, null, null, null) };
        if (mutation == "wrong-sensitivity") value = value with
        { SharedCalibration = value.SharedCalibration with { Sensitivity = [] } };
        if (mutation == "nonfinite")
        {
            Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEvidence.Validate(value, f.Result.Assessment));
            return;
        }
        value = value with { IdentitySha256 = string.Empty };
        value = value with { IdentitySha256 = AstrometricIdentity.Hash(value) };
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEvidence.Validate(value, f.Result.Assessment));
    }

    [TestMethod]
    [DataRow("zero")]
    [DataRow("singular")]
    public void RetainedConditionalCovarianceRejectsZeroAndSingularPrecision(string mutation)
    {
        var f = Accepted.Value;
        var value = Estimate(f, Covariances(f, Sigma));
        Assert.IsTrue(value.IsAvailable);
        var covariance = mutation == "zero" ? new double[16] : Enumerable.Repeat(1e-12, 16).ToArray();
        var estimate = value.Estimate!;
        value = value with
        {
            ConditionalFit = AstrometricUncertaintyEstimator.Component(covariance, estimate),
            IdentitySha256 = string.Empty
        };
        value = value with { IdentitySha256 = AstrometricIdentity.Hash(value) };
        Assert.Throws<ArgumentException>(() => AstrometricUncertaintyEvidence.Validate(value, f.Result.Assessment));
    }

    [TestMethod]
    [DataRow(0d)]
    [DataRow(.001d)]
    public void RetainedSystematicBudgetsAllowZeroAndCommonModeCovariance(double commonModeSigma)
    {
        var f = Accepted.Value;
        var options = new AstrometricUncertaintyOptions(CommonModePixelSigma: commonModeSigma);
        var covariance = Covariances(f, Sigma);
        var value = Estimate(f, covariance, options: options);
        Assert.IsTrue(value.IsAvailable, value.Reason);
        Assert.AreEqual(commonModeSigma == 0, value.Systematic.Covariance!.All(v => v == 0));
        AstrometricUncertaintyEvidence.ValidateInputs(value, f.Result.Assessment, f.Calibration,
            f.Detections, covariance, f.Result.Associations, AstrometricClockFacts.NotSupplied, null, new(), options);
    }

    private static AstrometricFrameUncertainty Estimate(Solved f, IReadOnlyList<AstrometricPixelCovariance> covariances, AstrometricClockFacts? clock = null,
        AstrometricCalibrationCovariance? shared = null, FrameReadoutDescriptor? readout = null, AstrometricUncertaintyOptions? options = null) =>
        AstrometricUncertaintyEstimator.Estimate(f.Calibration, f.Catalog, new(), f.Result, f.Detections, covariances, clock ?? AstrometricClockFacts.NotSupplied,
            readout, shared, options);

    private static AstrometricPixelCovariance[] Covariances(Solved f, double sigma) => [.. f.Detections.Select(d => new AstrometricPixelCovariance(d.Index, sigma * sigma, 0, sigma * sigma))];

    private static AstrometricCalibrationCovariance Shared(ProjectionContext native, double scale = 1) => new(AstrometricTestFixture.Hash("session"), native,
        new(OpticalCalibrationCovariance.ResidualScaledMarginal,
            [OpticalCalibrationCovariance.LogFocalScale, OpticalCalibrationCovariance.PrincipalPointX, OpticalCalibrationCovariance.PrincipalPointY],
            [scale * 4e-8, 0, 0, 0, scale * .0025, scale * .0005, 0, scale * .0005, scale * .0025]));
}
