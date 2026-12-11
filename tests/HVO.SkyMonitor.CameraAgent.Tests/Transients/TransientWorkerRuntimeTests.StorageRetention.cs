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
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Transients;

public sealed partial class TransientWorkerRuntimeTests
{
    [TestMethod]
    public async Task PendingAndFinalizedTransientWindowsKeepTheirRegularRetentionAge()
    {
        var token = CancellationToken.None;
        var root = Directory.CreateTempSubdirectory("transient-retention").FullName;
        try
        {
            var epoch = new DateTimeOffset(2025, 1, 15, 8, 1, 0, TimeSpan.Zero);
            var clock = new SiloTestClock(epoch.AddMinutes(1));
            var location = DeploymentLocationSnapshot.Create("fixture", 1, "fixture", null, epoch.AddDays(-2), null,
                35.347, -113.878, 0, "America/Phoenix");
            var locations = new Mock<IDeploymentLocationStore>();
            locations.SetupGet(store => store.Active).Returns(location);
            locations.Setup(store => store.Resolve(location.ToProvenance(), It.IsAny<DateTimeOffset?>())).Returns(location);
            var configuration = CreateConfiguration(CreateOneFrameScenario(epoch, offsetSeconds: 25)) with { DeploymentLocation = location };
            using var provider = CreateProvider(root, timeProvider: clock, optionalMaximumPendingCount: 150,
                configureServices: services => services.AddSingleton(locations.Object));
            provider.GetRequiredService<ICameraAgentConfigurationAccessor>().SetConfiguration(configuration);
            await StageVirtualFramesAsync(provider, configuration, epoch, frameCount: 11, firstDistinctByte: 0).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            var detector = provider.GetRequiredService<TransientWorkerService>();
            for (var i = 0; i < 11; i++) Assert.IsTrue(await detector.ProcessFrameAsync(token).ConfigureAwait(false));

            var runtime = provider.GetRequiredService<SqliteTransientRuntimeStore>();
            var outcomes = await runtime.ReadRecentCaptureOutcomesAsync(11, token).ConfigureAwait(false);
            var center = outcomes.Single(static outcome => outcome.CandidateCount > 0).CaptureSequence;
            Assert.AreEqual(6L, center);
            var neighbors = new[] { center - 2, center - 1, center + 1, center + 2 };
            var unrelated = center + 3;
            var captureIds = outcomes.ToDictionary(static outcome => outcome.CaptureSequence,
                static outcome => outcome.CaptureId.ToString("N"));
            foreach (var sequence in neighbors.Append(unrelated))
            {
                var outcome = outcomes.Single(item => item.CaptureSequence == sequence);
                Assert.AreEqual("completed", outcome.WorkState);
                Assert.AreEqual("completed", outcome.FrameState);
                Assert.AreEqual(TransientCandidateExtractionReasonCodes.NoCandidate, outcome.Reason);
            }
            using var database = new SqliteConnection($"Data Source={Path.Combine(root, "journal", "raw-ingress.db")}");
            await database.OpenAsync(token).ConfigureAwait(false);
            Assert.AreEqual("pending", await ScalarStringAsync(database, "SELECT state FROM transient_worker_candidates;").ConfigureAwait(false));

            clock.Advance(TimeSpan.FromMinutes(10));
            await StageVirtualFramesAsync(provider, configuration, epoch.AddSeconds(55), frameCount: 100, firstDistinctByte: 11)
                .ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);
            var retention = provider.GetRequiredService<ICameraAgentSiloRetention>();
            await retention.SetPolicyAsync(new(false, [], [new("night",
                [new("raw", TimeSpan.FromDays(30), MaximumAgeWithoutDetection: TimeSpan.Zero)], SkyConditions: ["Night"])]),
                token).ConfigureAwait(false);
            var storage = provider.GetRequiredService<SiloInstalledStorage>();
            var locators = new Dictionary<long, SiloExactLocator>();
            foreach (var sequence in neighbors.Append(unrelated))
            {
                var admission = Assert.ContainsSingle(await storage.Index.ReadRevisionsAsync(captureIds[sequence], token).ConfigureAwait(false));
                var capture = await storage.Catalog.ReopenAsync(admission.GroupId, admission.RevisionId, token).ConfigureAwait(false);
                var raw = capture.Items.Single(static item => item.Role.Kind == SiloIdentityKind.Member &&
                    item.Role.Revision != SiloArtifactStorage.RawEvidenceRevision);
                Assert.IsNotNull(raw.ServedFrom);
                locators.Add(sequence, raw.ServedFrom);
            }

            await AssertRetentionAsync([center + 1, center + 2]).ConfigureAwait(false);
            Assert.IsTrue(await detector.ProcessCandidateAsync(token).ConfigureAwait(false));
            Assert.AreEqual(1L, await ScalarAsync(database, """
                SELECT COUNT(*) FROM transient_candidates
                WHERE phase = 'finalized' AND source_hold_released = 1;
                """).ConfigureAwait(false));
            await AssertRetentionAsync(neighbors).ConfigureAwait(false);

            async Task AssertRetentionAsync(long[] protectedSequences)
            {
                var evidence = await runtime.ReadCompletedNoDetectionAsync(
                    protectedSequences.Append(unrelated).Select(sequence => captureIds[sequence]).ToArray(), token).ConfigureAwait(false);
                Assert.AreEqual(captureIds[unrelated], Assert.ContainsSingle(evidence));
                var plan = await retention.DryRunAsync(clock.GetUtcNow(), false, token).ConfigureAwait(false);
                foreach (var sequence in protectedSequences)
                    Assert.AreEqual("within-policy", Decision(sequence), $"Capture {sequence} should retain its regular age.");
                Assert.AreEqual("expire-role", Decision(unrelated));

                string Decision(long sequence) => plan.Single(item =>
                    item.Key == locators[sequence].Key && item.Version == locators[sequence].VersionId).Decision;
            }
        }
        finally { Cleanup(root); }
    }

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
            var captureConfiguration = new Mock<ICameraAgentConfigurationAccessor>();
            var captureReady = true;
            captureConfiguration.SetupGet(accessor => accessor.IsConfigured).Returns(() => captureReady);
            captureConfiguration.Setup(accessor => accessor.WaitForConfigurationAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(configuration);
            using var provider = CreateProvider(root, timeProvider: clock, timeLapses: presetOptions, optionalMaximumPendingCount: 150,
                configureServices: services => services.AddSingleton(locations.Object).AddSingleton(captureConfiguration.Object));
            await StageVirtualFramesAsync(provider, configuration, epoch, firstDistinctByte: 0).ConfigureAwait(false);
            await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, token).ConfigureAwait(false);

            var retention = provider.GetRequiredService<ICameraAgentSiloRetention>();
            var nightPolicy = new CameraAgentSiloRetentionPolicy(false, [], [new("night",
                [new("raw", TimeSpan.FromDays(30), MaximumAgeWithoutDetection: TimeSpan.Zero)], SkyConditions: ["Night"])]);
            await retention.SetPolicyAsync(nightPolicy, token).ConfigureAwait(false);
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
            captureReady = false;
            Assert.AreEqual("within-policy", await DecisionAsync().ConfigureAwait(false),
                "The initial sweep waits for capture configuration before trusting the shorter detection age.");
            captureReady = true;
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
            var held = Candidate(await retention.PreviewAsync(new(clock.GetUtcNow(), false, nightPolicy), token).ConfigureAwait(false));
            Assert.AreEqual("held-reference", held.Decision);
            Assert.AreEqual("time-lapse-hold", held.SkipReason);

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
            var future = clock.GetUtcNow().AddDays(11);
            Assert.AreEqual("expire-role", await DecisionAsync(future).ConfigureAwait(false));
            var eligible = Candidate(await retention.PreviewAsync(new(future, false, nightPolicy), token).ConfigureAwait(false));
            Assert.AreEqual("expire-role", eligible.Decision);
            Assert.IsNull(eligible.SkipReason);

            var regularAge = nightPolicy with
            {
                CaptureProfiles = [new("night",
                    [new("raw", TimeSpan.FromHours(1), MaximumAgeWithoutDetection: TimeSpan.Zero)], SkyConditions: ["Night"])]
            };
            await retention.SetPolicyAsync(regularAge, token).ConfigureAwait(false);
            Assert.AreEqual("expire-role", await DecisionAsync(clock.GetUtcNow().AddHours(2)).ConfigureAwait(false),
                "The automatic lookback cannot extend the regular age.");

            async Task<string> DecisionAsync(DateTimeOffset? asOfUtc = null) =>
                Candidate(await retention.DryRunAsync(asOfUtc ?? clock.GetUtcNow(), false, token).ConfigureAwait(false)).Decision;

            CameraAgentSiloRetentionCandidate Candidate(IReadOnlyList<CameraAgentSiloRetentionCandidate> plan) =>
                plan.Single(item => item.Key == locator.Key && item.Version == locator.VersionId);
        }
        finally { Cleanup(root); }
    }
}
