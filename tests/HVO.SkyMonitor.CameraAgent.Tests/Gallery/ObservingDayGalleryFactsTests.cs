using System.Security.Cryptography;
using System.Text;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Gallery;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Gallery")]
public sealed class ObservingDayGalleryFactsTests
{
    [TestMethod]
    public async Task DayReadsQuantifiedCloudFromItsExactRetainedArtifact()
    {
        using var fixture = await CameraAgentArtifactServiceTests.ArtifactFixture.CreateAsync().ConfigureAwait(false);
        var raw = await AddCloudSampleAsync(fixture, 900_000).ConfigureAwait(false);
        var archive = (ICameraAgentArchive)fixture.Gallery;
        var exposure = raw.Descriptor.Timing.ExposureStartedUtc;
        var day = archive.ObservingDays.SelectVersion(ObservingDayCalendar.LegacyNoonVersion).Resolve(exposure);
        var facts = await archive.GetObservingDayAsync(day.Date, day.CalendarVersion, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(facts);
        var sample = facts.QualitySamples.Single();
        Assert.AreEqual(exposure.ToUnixTimeMilliseconds(), sample.ExposureUtc.ToUnixTimeMilliseconds());
        Assert.IsNotNull(sample.Cloud);
        Assert.AreEqual("Quantified", sample.Cloud.Status);
        Assert.AreEqual(0, sample.Cloud.CoverageMillionths);
        Assert.IsNull(sample.Usable);
        var next = await archive.GetObservingDayAsync(day.Date.AddDays(1), day.CalendarVersion, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(next);
        Assert.IsEmpty(next.QualitySamples);
    }

    [TestMethod]
    public async Task ThirtyThirdMeasuredCaptureTruncatesQualityHistoryToTheNewestThirtyTwo()
    {
        using var fixture = await CameraAgentArtifactServiceTests.ArtifactFixture.CreateAsync().ConfigureAwait(false);
        var archive = (ICameraAgentArchive)fixture.Gallery;
        var first = await AddCloudSampleAsync(fixture, 900_000).ConfigureAwait(false);
        var day = archive.ObservingDays.SelectVersion(ObservingDayCalendar.LegacyNoonVersion)
            .Resolve(first.Descriptor.Timing.ExposureStartedUtc);
        for (var index = 1; index < 32; index++)
        {
            await AddCloudSampleAsync(fixture, 900_000 + index).ConfigureAwait(false);
        }
        var full = await archive.GetObservingDayAsync(day.Date, day.CalendarVersion, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(full);
        Assert.HasCount(32, full.QualitySamples);
        Assert.IsFalse(full.QualitySamplesTruncated);

        await AddCloudSampleAsync(fixture, 900_032).ConfigureAwait(false);
        var partial = await archive.GetObservingDayAsync(day.Date, day.CalendarVersion, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(partial);
        Assert.AreEqual(33L, partial.Day.CaptureCount);
        Assert.IsTrue(partial.QualitySamplesTruncated);
        CollectionAssert.AreEqual(Enumerable.Range(900_001, 32).Reverse().ToArray(),
            partial.QualitySamples.Select(sample => sample.Cloud!.ConfidenceMillionths!.Value).ToArray());
    }

    private static async Task<ArtifactManifestV2> AddCloudSampleAsync(CameraAgentArtifactServiceTests.ArtifactFixture fixture, int confidence)
    {
        var raw = (await fixture.AddRawAsync().ConfigureAwait(false)).Manifest;
        var input = raw.Descriptor.Artifact;
        var recipe = ProcessingIdentity.CreateRecipeIdentity(input.Recipe).IdentitySha256;
        var assessment = new CloudAssessmentV1(CloudAssessmentV1.CurrentSchemaVersion, CloudAssessmentStatus.Quantified,
            CloudAssessmentQuality.Degraded, [CloudAssessmentReasonCodes.EnvironmentMissing], 0, confidence,
            new(1, 1, 850_000, 1, 0, 4, 0), [new(0, 0, 0, 0, 2, 2, 4, 4, 0, 1_000_000, false)], null,
            new(input.ArtifactId, FrameArtifactRole.Raw, input.Variant, recipe),
            new(Guid.NewGuid(), FrameArtifactRole.Calibrated, "clear", recipe),
            new(0, ushort.MaxValue, ushort.MaxValue, "calibration", "mask", "sensor", "processing"),
            new(CloudAssessmentEnvironmentV1.CurrentSchemaVersion, CaptureSolarRegime.Night,
                EnvironmentalObservationMatchStatus.Missing, null, null, false), recipe, [new("cloud", "v1")]);
        var payload = CloudAssessmentJson.Serialize(assessment);
        await fixture.AddOutputAsync(raw, FrameArtifactRole.Metadata, mediaType: "application/json",
            width: payload.Length, height: 1, payload: payload, recipeName: BuiltInProcessingRecipes.CloudAssessment)
            .ConfigureAwait(false);

        return raw;
    }

    [TestMethod]
    public async Task IntegrationCountsOnlyPositiveRecordedDurationsAndKeepsUnmeasuredExposures()
    {
        var root = Directory.CreateTempSubdirectory("observing-day-facts-");
        try
        {
            var options = Options.Create(new CameraAgentHostOptions { RawIngressRoot = root.FullName, RawIngressReserveBytes = 0 });
            var journal = new SqliteRawCaptureJournal(Path.Combine(root.FullName, "journal", "raw-ingress.db"), 1);
            await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            using var store = new SqliteCaptureProcessingStore(options);
            await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var archive = new SqliteCameraAgentGallery(options, store);
            var date = new DateOnly(2026, 7, 21);
            var day = archive.ObservingDays.SelectVersion(ObservingDayCalendar.LegacyNoonVersion).Resolve(date);
            foreach (var (offset, json) in new (TimeSpan, string)[]
            {
                (TimeSpan.Zero, """{"descriptor":{"controls":{"effectiveExposure":"00:00:02.5"}}}"""),
                (TimeSpan.FromMinutes(1), "{}"),
                (TimeSpan.FromMinutes(2), """{"descriptor":{"controls":{"effectiveExposure":"bad"}}}"""),
                (TimeSpan.FromMinutes(3), """{"descriptor":{"controls":{"effectiveExposure":"00:00:00"}}}"""),
                (TimeSpan.FromMinutes(4), """{"descriptor":{"controls":{"effectiveExposure":1}}}"""),
                (TimeSpan.FromMinutes(5), "malformed legacy manifest"),
                (day.Duration, """{"descriptor":{"controls":{"effectiveExposure":"00:00:30"}}}""")
            })
            {
                var identity = await journal.ReserveIdentityAsync("day-facts", Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);
                var bytes = Encoding.UTF8.GetBytes(json);
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                var at = day.StartUtc + offset;
                await journal.CommitAsync(new(identity.AgentId, identity.CaptureSequence, identity.CaptureId,
                    identity.ArtifactId, hash, hash, hash, 2, $"raw/{identity.ArtifactId:N}.bin",
                    $"raw/{identity.ArtifactId:N}.json", bytes, at, at), CancellationToken.None).ConfigureAwait(false);
            }
            var facts = await archive.GetObservingDayAsync(date, day.CalendarVersion, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(facts);
            Assert.AreEqual(6L, facts.Day.CaptureCount);
            Assert.HasCount(6, facts.ExposureInstantsUtc);
            Assert.AreEqual(1, facts.KnownDurationCount);
            Assert.AreEqual(TimeSpan.FromSeconds(2.5), facts.TotalIntegration);
            Assert.IsEmpty(facts.QualitySamples);
        }
        finally { root.Delete(recursive: true); }
    }
}
