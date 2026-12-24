using Bunit;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Components.Pages;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

public sealed partial class CurrentSkyPageTests
{
    [TestMethod]
    [DataRow(OrbitalTrackPresentation.LayerKind)]
    [DataRow("predicted-satellites")]
    public void SatellitePresentationRecognizesBothRetainedLayerNamesWithoutInventingMissingSourceFacts(string kind)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        context.JSInterop.SetupModule("./Components/Pages/CurrentSkyPage.razor.js")
            .Setup<string>("bindLayerToggles", _ => true).SetResult("valid");
        service.CurrentImageHandler = _ => ValueTask.FromResult(
            OperatorUiResult<CameraAgentCurrentImagePresentation>.Success(WithStructuredBase()));
        service.PresentationHandler = (id, _) =>
        {
            var retained = Layered(id, new string('D', 64));
            return ValueTask.FromResult(OperatorUiResult<CameraAgentLayeredPresentation>.Success(retained with
            {
                Layers = [retained.Layers[0] with { Kind = kind }]
            }));
        };
        var cut = context.Render<CurrentSkyPage>();
        var panel = cut.WaitForElement(".scene-panel .satellite-capture-facts");
        StringAssert.Contains(panel.TextContent, "Prediction intervalUnknown", StringComparison.Ordinal);
        StringAssert.Contains(panel.TextContent, "Optical visibilityUnknown", StringComparison.Ordinal);
        Assert.DoesNotContain("No compatible prediction retained", cut.Find(".scene-panel").TextContent);
    }

    [TestMethod]
    public void SatellitePresentationUsesTheContributorsShutterAndCalibrationForPartialAndEmptyPredictions()
    {
        using var context = OperatorUiTestData.CreateContext();
        var (service, clock) = ConfigurePolling(context);
        var reference = CenteredExposure(103, OperatorUiTestData.Now.AddSeconds(-30));
        var other = CenteredExposure(105, OperatorUiTestData.Now.AddSeconds(-10));
        other = other with
        {
            Input = other.Input with
            {
                Geometry = other.Input.Geometry with
                {
                    RigIdentitySha256 = new string('F', 64),
                    OpticalCalibrationVersion = "contributor-optics-v2"
                }
            }
        };
        var status = new CaptureSatelliteStatusV1(CaptureSatelliteProducts.StatusSchema, new string('D', 64),
            "Partial", "SelectionWithheld", 1, "ConfiguredRig", new(other.ExposureStartedUtc, other.ExposureEndedUtc),
            new("ISS", OrbitalPopulationCompleteness.Partial, ["requested objects only"]),
            OperatorUiTestData.Now.AddDays(-3), 72, "Bundled", "Unknown", true, "Stale");
        var compatibility = new PresentationCompatibilityDescriptor(640, 480, new string('B', 64), new string('C', 64));
        var predicted = ReadyLayer("predicted-satellites", other.Capture.CaptureId, 2, compatibility,
            enabledByDefault: false, scope: CenteredViewLayerScope.Contributor) with
        {
            Satellite = status,
            Readiness = CenteredViewReadiness.Partial
        };
        var empty = new CenteredViewLayer(new("predicted-satellites", CenteredViewLayerScope.Contributor, reference.Capture.CaptureId),
            1, EvidencePin("empty"), OperatorUiTestData.Now, CenteredViewReadiness.AssessedEmpty, "NoExposureSegments", null)
        {
            Satellite = status with
            {
                Exposure = new(reference.ExposureStartedUtc, reference.ExposureEndedUtc),
                TrackCount = 0,
                Status = "Complete",
                Reason = "NoExposureSegments",
                Renderable = false
            }
        };
        var view = CenteredStack(reference, [reference, other], 3, [empty, predicted], compatibility);
        service.CenteredCurrentSkyHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            CenteredSkyView(view, other, CenteredViewLiveState.Ready, clock.GetUtcNow())));
        var cut = context.Render<CurrentSkyPage>();
        var row = cut.WaitForElement(".centered-layer-controls [data-layer-readiness=Partial]");
        StringAssert.Contains(row.TextContent, "population Partial", StringComparison.Ordinal);
        StringAssert.Contains(row.TextContent, "freshness Stale", StringComparison.Ordinal);
        var facts = row.NextElementSibling!.TextContent;
        StringAssert.Contains(facts, "11:59:50 UTC", StringComparison.Ordinal);
        StringAssert.Contains(facts, "11:59:52 UTC", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Requested source populationISS", StringComparison.Ordinal);
        StringAssert.Contains(facts, status.InputIdentitySha256, StringComparison.Ordinal);
        StringAssert.Contains(facts, new string('F', 64), StringComparison.Ordinal);
        StringAssert.Contains(facts, "contributor-optics-v2", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Satellite sunlight / shadowUnknown", StringComparison.Ordinal);
        StringAssert.Contains(facts, "Optical visibilityUnknown", StringComparison.Ordinal);
        var noSegment = cut.Find(".centered-layer-controls [data-layer-readiness=NoSegment]");
        Assert.IsTrue(noSegment.QuerySelector("input")!.HasAttribute("disabled"));
        StringAssert.Contains(noSegment.NextElementSibling!.TextContent, "11:59:30 UTC", StringComparison.Ordinal);
        StringAssert.Contains(noSegment.NextElementSibling.TextContent, "Geometric horizonUnknown", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("centered.satellite-raw-manifest-unavailable", "no committed raw manifest for this exposure")]
    [DataRow("centered.satellite-raw-manifest-mismatch", "retained raw manifest differs from the contributor’s capture")]
    [DataRow("centered.satellite-camera-run-mismatch", "retained shutter belongs to another camera or run")]
    [DataRow("centered.satellite-named-shutter-unavailable", "observed shutter unavailable for this named virtual exposure")]
    [DataRow("centered.satellite-interval-not-utc", "prediction interval uses a non-UTC offset")]
    [DataRow("centered.satellite-exposure-mismatch", "prediction interval differs from the retained shutter interval")]
    public void SatellitePresentationExplainsWhyTheContributorOverlayIsIncompatible(string reason, string message)
    {
        using var context = OperatorUiTestData.CreateContext();
        var (service, clock) = ConfigurePolling(context);
        var reference = CenteredExposure(103, OperatorUiTestData.Now.AddSeconds(-30));
        var other = CenteredExposure(105, OperatorUiTestData.Now.AddSeconds(-10));
        var compatibility = new PresentationCompatibilityDescriptor(640, 480, new string('B', 64), new string('C', 64));
        var rejected = new CenteredViewLayer(new(OrbitalTrackPresentation.CenteredLayerKind, CenteredViewLayerScope.Contributor,
            other.Capture.CaptureId), 1, EvidencePin("rejected"), OperatorUiTestData.Now, CenteredViewReadiness.Incompatible, reason, null);
        var view = CenteredStack(reference, [reference, other], 3, [rejected], compatibility);
        service.CenteredCurrentSkyHandler = (_, _) => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            CenteredSkyView(view, other, CenteredViewLiveState.Ready, clock.GetUtcNow())));

        var cut = context.Render<CurrentSkyPage>();
        var row = cut.WaitForElement(".centered-layer-controls [data-layer-kind=predicted-satellites][data-layer-readiness=Incompatible]");
        Assert.AreEqual($"Incompatible · {message}", row.QuerySelector("small")!.TextContent);
        Assert.IsTrue(row.QuerySelector("input")!.HasAttribute("disabled"));
    }

    [TestMethod]
    [DataRow("Available")]
    [DataRow("Unavailable")]
    [DataRow("Malformed")]
    [DataRow("OtherCapture")]
    public void SatellitePresentationDescribesCloudOnlyForTheDisplayedExposure(string source)
    {
        using var context = OperatorUiTestData.CreateContext();
        var service = Configure(context);
        var facts = CameraAgentCurrentSkyFactsProjector.Project(OperatorUiTestData.Capture(), ObservingDayCalendar.Utc);
        facts = source switch
        {
            "OtherCapture" => facts with { CaptureId = Guid.Parse("00000000-0000-0000-0000-000000000099") },
            "Available" => facts,
            _ => facts with { Cloud = new(source, null, null, null, null) }
        };
        service.CurrentSkyHandler = _ => ValueTask.FromResult(OperatorUiResult<CameraAgentCurrentSkyView>.Success(
            new(OperatorUiTestData.CurrentImage(), facts, null)));
        var cut = context.Render<CurrentSkyPage>();
        var cloud = cut.FindAll("dt").Single(term => term.TextContent == "Cloud").NextElementSibling!.TextContent;
        if (source == "Available")
        {
            StringAssert.Contains(cloud, "25% cover", StringComparison.Ordinal);
            StringAssert.Contains(cloud, "Image assessment for capture #42", StringComparison.Ordinal);
            StringAssert.Contains(cloud, "2026-07-23 11:59:55 UTC", StringComparison.Ordinal);
            StringAssert.Contains(cloud, "Quality Degraded", StringComparison.Ordinal);
            StringAssert.Contains(cloud, "90%", StringComparison.Ordinal);
        }
        else
        {
            StringAssert.Contains(cloud, "Unknown", StringComparison.Ordinal);
            Assert.DoesNotContain("25%", cloud);
            Assert.AreEqual(source == "Malformed", cloud.Contains("Invalid retained assessment", StringComparison.Ordinal));
        }
    }
}
