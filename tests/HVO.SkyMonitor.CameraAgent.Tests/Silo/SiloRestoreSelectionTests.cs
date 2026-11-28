using FluentAssertions;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Calibration;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using static HVO.SkyMonitor.CameraAgent.Tests.Silo.SiloRestoreTests;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloRestoreSelectionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CaptureSelectsOnlyItsOwnRegistrationGroupAcrossOverlappingFiveSlotWindows()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var raws = Enumerable.Range(1, 9).Select(i => Draft(silo, i, SiloHarness.Start.AddSeconds(i * 20))).ToArray();
        foreach (var raw in raws)
            await silo.PublishAsync(raw).ConfigureAwait(false);

        for (var i = 0; i < 5; i++)
        {
            var registration = Product(silo, raws[i + 2], "registration-" + i, "registered-linear",
                raws.Skip(i).Take(5).Select(static raw => Dependency(raw.Members[0], SiloDependencyKind.Compute)).ToArray());
            registration = registration with
            {
                Members = [registration.Members[0] with { Producer = CenteredWindowCoordinator.RegistrationProducer }]
            };
            await silo.PublishAsync(registration).ConfigureAwait(false);
        }
        var reference = raws[4];
        var legacy = Product(silo, reference, "legacy-product", "preview", [Dependency(reference.Members[0], SiloDependencyKind.Compute)]);
        await silo.PublishAsync(legacy with { Provenance = legacy.Provenance with { Capture = null } }).ConfigureAwait(false);

        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var request = new CameraAgentSiloRestoreRequest(new(CaptureId: Guid.Parse(reference.GroupId)));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        plan.Publications.Select(static publication => publication.GroupId)
            .Should().BeEquivalentTo([reference.GroupId, "registration-2", legacy.GroupId]);
        plan.Objects.SelectMany(static item => item.Inputs).Where(static input => input.Role == "raw").Select(static input => input.Id)
            .Should().BeEquivalentTo(raws.Skip(2).Take(5).Select(static raw => raw.Members[0].ArtifactId));
        Assert.AreEqual("complete", (await restore.ExecuteAsync(Batch(request, plan), token).ConfigureAwait(false)).State);
    }

    [TestMethod]
    public async Task RawRoleKeepsItsEvidenceAndExcludesUnmatchedProductViewAndArchiveRoots()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var first = SiloDrafts.View(silo.Payloads, "role-test", null, 1, [], [], publishPreview: true);
        var view = SiloDrafts.View(silo.Payloads, "role-test", first.RevisionId, 2, [], [], publishPreview: false);
        var capture = Draft(silo, 1, first.FromUtc) with { GroupId = Guid.Parse(first.View!.ReferenceCaptureId).ToString("N") };
        var raw = capture.Members[0];
        var evidence = SiloDrafts.Member(silo.Payloads, raw.ArtifactId, "raw-evidence", SiloRetentionClass.Metadata, "application/json",
            "{\"kind\":\"raw\"}"u8.ToArray(), required: false, revision: SiloArtifactStorage.RawEvidenceRevision);
        capture = capture with { Members = [.. capture.Members, evidence] };
        var product = Product(silo, capture, "local-products", "calibrated", [Dependency(raw, SiloDependencyKind.Compute)]);
        var archive = product with
        {
            GroupId = "local-archive",
            GroupKind = "centered-archive",
            Members = [],
            Dependencies = [Dependency(product.Members[0], SiloDependencyKind.Reopen)],
            Provenance = new([], RetentionCaptureId: capture.GroupId)
        };
        foreach (var publication in new[] { capture, product, first, view, archive })
            Assert.AreEqual(SiloStagedState.Visible, (await silo.PublishAsync(publication).ConfigureAwait(false)).State);

        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var captureSelection = new CameraAgentSiloRestoreSelection(CaptureId: Guid.Parse(capture.GroupId), Roles: ["raw"]);
        var windowSelection = new CameraAgentSiloRestoreSelection(FromUtc: capture.FromUtc.AddMinutes(-1), ToUtc: capture.ToUtc.AddMinutes(1),
            Roles: ["raw"]);
        var unfiltered = await restore.PlanAsync(new(captureSelection with { Roles = null }), token).ConfigureAwait(false);
        Assert.HasCount(5, unfiltered.Publications);
        foreach (var selection in new[] { captureSelection, windowSelection })
        {
            var request = new CameraAgentSiloRestoreRequest(selection);
            var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
            Assert.AreEqual(capture.GroupId, plan.Publications.Single().GroupId);
            plan.Objects.SelectMany(static item => item.Inputs).Select(static input => input.Role)
                .Should().BeEquivalentTo(["manifest", "raw", "raw-evidence"]);
            Assert.IsTrue(plan.Objects.SelectMany(static item => item.Inputs).All(static input => input.Required));
            var restored = await restore.ExecuteAsync(Batch(request, plan), token).ConfigureAwait(false);
            Assert.AreEqual("complete", restored.State);
            Assert.HasCount(3, restored.Objects);
        }
    }

    [TestMethod]
    public async Task CalibrationMasterBindingsIncludeTheirExactEvidenceDuringComputeRestore()
    {
        var token = TestContext.CancellationToken;
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var capture = Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(capture).ConfigureAwait(false);
        var masters = new List<SiloDraftMember>();
        var sidecars = new List<SiloDraftMember>();
        for (var i = 0; i < 4; i++)
        {
            var id = Guid.NewGuid().ToString("D");
            var frame = SiloDrafts.Member(silo.Payloads, id, "calibration-frame", SiloRetentionClass.Full,
                "application/octet-stream", SiloDrafts.Bytes("master-" + i, 64));
            var sidecar = SiloDrafts.Member(silo.Payloads, id, "calibration-evidence", SiloRetentionClass.Metadata, "application/json",
                System.Text.Encoding.UTF8.GetBytes($$"""{"master":{{i}}}"""), revision: CalibrationArtifactPublisher.SiloEvidenceRevision);
            await silo.PublishAsync(new("calibration", "calibration-" + i, "1", capture.PublishedUtc, capture.FromUtc, capture.ToUtc,
                [frame, sidecar], [], new([]))).ConfigureAwait(false);
            masters.Add(frame);
            sidecars.Add(sidecar);
        }

        var bindings = await silo.Index.ReadComputeBindingsAsync(masters.Select(static member => member.ArtifactId).ToArray(), token)
            .ConfigureAwait(false);
        bindings.Should().BeEquivalentTo(masters.Select(static master => Dependency(master, SiloDependencyKind.Compute)));
        var product = Product(silo, capture, "calibrated-products", "calibrated", bindings);
        var linear = product.Members[0];
        await silo.PublishAsync(product with
        {
            Provenance = product.Provenance with
            {
                ComputeInputs = [new(linear.ArtifactId, linear.ArtifactRevision, masters.Select(static master => master.ArtifactId).ToArray())]
            }
        }).ConfigureAwait(false);

        using var cache = Cache(silo);
        using var restore = Restore(silo, cache);
        var request = new CameraAgentSiloRestoreRequest(new(ArtifactId: Guid.Parse(linear.ArtifactId),
            Purpose: CameraAgentSiloRestorePurpose.Reprocess));
        var plan = await restore.PlanAsync(request, token).ConfigureAwait(false);
        plan.Objects.Should().OnlyContain(static item => item.State == "transfer-ready");
        plan.Objects.SelectMany(static item => item.Inputs).Where(static input => input.Role.StartsWith("calibration-", StringComparison.Ordinal))
            .Select(static input => (input.Id, input.Revision, input.Sha256))
            .Should().BeEquivalentTo(masters.Concat(sidecars).Select(static member => (member.ArtifactId, member.ArtifactRevision, member.Sha256)));
        Assert.AreEqual("complete", (await restore.ExecuteAsync(Batch(request, plan), token).ConfigureAwait(false)).State);
    }

    private static SiloManifestDependency Dependency(SiloDraftMember member, SiloDependencyKind kind) =>
        new(member.ArtifactId, member.ArtifactRevision, member.Sha256, kind, true);

    private static SiloGroupDraft Product(SiloHarness silo, SiloGroupDraft capture, string group, string role,
        IReadOnlyList<SiloManifestDependency> dependencies) =>
        new("processing-products", group, "1", capture.PublishedUtc, capture.FromUtc, capture.ToUtc,
            [SiloDrafts.Member(silo.Payloads, Guid.NewGuid().ToString("D"), role, SiloRetentionClass.Full, "application/octet-stream",
                SiloDrafts.Bytes(group, 128))],
            dependencies, new([], Capture: SiloJson.SerializeToElement(new { captureId = Guid.Parse(capture.GroupId) })));
}
