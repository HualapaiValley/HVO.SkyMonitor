using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Common.TimeLapses;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

public sealed partial class TransientWorkerRuntimeTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NightRetentionUsesRealDetectorAndProtectsUnfrozenAndFrozenTimeLapseSources(bool automaticTimeLapses)
    {
        var token = CancellationToken.None;
        var root = Directory.CreateTempSubdirectory("night-retention").FullName;
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 1, 0, TimeSpan.Zero);
            var clock = new SiloTestClock(epoch.AddMinutes(1));
            var location = DeploymentLocationSnapshot.Create("fixture", 1, "fixture", null, epoch.AddDays(-2), null,
                35.347, -113.878, 0, "America/Phoenix");
            var locations = new Mock<IDeploymentLocationStore>();
            locations.SetupGet(store => store.Active).Returns(location);
            locations.Setup(store => store.Resolve(location.ToProvenance(), It.IsAny<DateTimeOffset?>())).Returns(location);
            var configuration = CreateConfiguration() with { DeploymentLocation = location };
            var presetOptions = new TimeLapseOptions
            {
                Enabled = automaticTimeLapses,
                RigProfileSha256 = RigProjectionContextFactory.CreateProfileHashSha256(configuration.Rig)
            };
            using var provider = CreateProvider(root, timeProvider: clock, timeLapses: presetOptions, optionalMaximumPendingCount: 150,
                configureServices: services => services.AddSingleton(locations.Object));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            await StageVirtualFramesAsync(provider, configuration, epoch, firstDistinctByte: 0).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);

            var retention = provider.GetRequiredService<ICameraAgentSiloRetention>();
            await retention.SetPolicyAsync(new(false, [], [new("night",
                [new("raw", TimeSpan.FromDays(30), MaximumAgeWithoutDetection: TimeSpan.Zero)], SkyConditions: ["Night"])]),
                token).ConfigureAwait(false);
            var storage = provider.GetRequiredService<SiloInstalledStorage>();
            var runtime = provider.GetRequiredService<ITransientRuntimeManagement>();
            var capture = (await runtime.ReadRecentCaptureOutcomesAsync(5, token).ConfigureAwait(false))
                .Single(static outcome => outcome.CaptureSequence == 3);
            var admission = Assert.ContainsSingle(await storage.Index.ReadRevisionsAsync(capture.CaptureId.ToString("N"), token)
                .ConfigureAwait(false));
            var raw = (await storage.Catalog.ReopenAsync(admission.GroupId, admission.RevisionId, token).ConfigureAwait(false)).Items
                .Single(static item => item.Role.Kind == SiloIdentityKind.Member && item.Role.Revision != SiloArtifactStorage.RawEvidenceRevision);
            Assert.AreEqual(SiloDisposition.Available, raw.Disposition);
            var locator = raw.ServedFrom;
            Assert.IsNotNull(locator);
            Assert.AreNotEqual("expire-role", await DecisionAsync().ConfigureAwait(false));

            var detector = provider.GetRequiredService<TransientWorkerService>();
            for (var i = 0; i < 5; i++) Assert.IsTrue(await detector.ProcessFrameAsync(token).ConfigureAwait(false));
            Assert.AreEqual("held-reference", await DecisionAsync().ConfigureAwait(false), "The recent rolling input reserve must win.");
            clock.Advance(TimeSpan.FromMinutes(10));
            await StageVirtualFramesAsync(provider, configuration, epoch.AddSeconds(25), frameCount: 100, firstDistinctByte: 5)
                .ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            Assert.AreEqual(automaticTimeLapses ? "held-reference" : "expire-role", await DecisionAsync().ConfigureAwait(false));

            var policy = new LocalAutomationSourceWindowPolicy(LocalAutomationSourceWindowPolicy.CurrentVersion,
                LocalAutomationSourceWindowKind.CompletedCivilHour, LocalAutomationSourceSelection.AllActualSources, TimeSpan.FromMinutes(1));
            var calendar = ObservingDayCalendar.ForDeployment(location);
            var planner = new LocalAutomationWindowPlanner(new FixedObservingDayCalendarProvider(calendar));
            var window = planner.ResolveWindows(new DateOnly(2025, 1, 14), policy)
                .Single(candidate => epoch >= candidate.StartUtc && epoch < candidate.EndUtc);
            clock.Advance(window.EarliestFinalUtc - clock.GetUtcNow());
            var definition = new LocalAutomationDefinition("video", "Video", true, LocalAutomationTaskKind.TimeLapseGeneration,
                presetOptions.Target, LocalAutomationTriggerKind.SourceWindowClosed, 1, window.StartUtc, policy);
            var occurrence = LocalAutomationWindowPlanner.CreateOccurrence(new(definition, 1,
                LocalAutomationContract.ComputeRevisionSha256(definition), null, null), window);
            var videos = provider.GetRequiredService<SqliteTimeLapseStore>();
            await videos.EnqueueAsync(occurrence, presetOptions.Freeze(configuration), [], token).ConfigureAwait(false);
            Assert.AreEqual("held-reference", await DecisionAsync().ConfigureAwait(false));

            var job = await videos.ClaimAsync(token).ConfigureAwait(false);
            Assert.IsNotNull(job);
            var reader = provider.GetRequiredService<TimeLapseSourceReader>();
            var plan = await reader.FreezeAsync(job, token).ConfigureAwait(false);
            var source = plan.Sources.Single(item => item.Descriptor.Capture.CaptureId == capture.CaptureId);
            var restored = await reader.RestoreAsync(source, token).ConfigureAwait(false);
            Assert.AreEqual(source.Descriptor.Artifact.ChecksumSha256, PayloadChecksum.ComputeSha256(restored.Payload.Span));
            Assert.AreEqual("held-reference", await DecisionAsync().ConfigureAwait(false));

            await videos.CompleteAsync(job.JobId, CameraAgentTimeLapseState.Failed, "fixture-complete", null, token).ConfigureAwait(false);
            Assert.AreEqual(automaticTimeLapses ? "held-reference" : "expire-role", await DecisionAsync().ConfigureAwait(false));
            clock.Advance(TimeSpan.FromDays(11));
            Assert.AreEqual("expire-role", await DecisionAsync().ConfigureAwait(false));

            async Task<string> DecisionAsync() => (await retention.DryRunAsync(clock.GetUtcNow(), false, token).ConfigureAwait(false))
                .Single(item => item.Key == locator.Key && item.Version == locator.VersionId).Decision;
        }
        finally { Cleanup(root); }
    }
}
