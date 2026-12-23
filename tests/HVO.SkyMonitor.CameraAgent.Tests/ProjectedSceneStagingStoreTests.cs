using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace HVO.SkyMonitor.CameraAgent.Tests;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Modules.VirtualSky")]
[DoNotParallelize]
public sealed partial class ProjectedSceneStagingStoreTests
{
    [TestMethod]
    public async Task StageAsync_RestartPreservesCanonicalGeometryAndIdentity()
    {
        var root = CreateRoot();
        try
        {
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            var sceneId = new string('A', 64);
            var stageKey = new string('1', 64);
            string identity;
            PixelPoint stagedPixel;
            using (var first = CreateStore(root))
            {
                await first.StageAsync(stageKey, sceneId, scene, CancellationToken.None).ConfigureAwait(false);
                var staged = await first.ReadAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(staged);
                identity = staged.StageIdentitySha256;
                stagedPixel = staged.Objects[0].Pixel;
                Assert.AreEqual(scene.Objects[0].Pixel.X, stagedPixel.X, 1e-12);
                Assert.AreEqual(scene.Objects[0].Pixel.Y, stagedPixel.Y, 1e-12);
            }

            using var restarted = CreateStore(root);
            var recovered = await restarted.ReadAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(recovered);
            Assert.AreEqual(identity, recovered.StageIdentitySha256);
            Assert.AreEqual(stagedPixel, recovered.Objects[0].Pixel);
            await AssertPreviousCanonicalStageAsync(root, recovered).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task StageAsync_ResolvedFootprintsSurviveRestartAndBindAsProjectedSceneV2()
    {
        var root = CreateRoot();
        try
        {
            var resolved = await CreateSceneAsync(FixtureUtc, 10, resolvedSun: true).ConfigureAwait(false);
            var plain = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            Assert.HasCount(1, resolved.ResolvedFootprints);
            var source = new ProjectedSceneSource(Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Guid.Parse("22222222-2222-2222-2222-222222222222"), new string('B', 64));
            string identity;
            using (var first = CreateStore(root))
            {
                await first.StageAsync(new string('1', 64), new string('A', 64), resolved, CancellationToken.None)
                    .ConfigureAwait(false);
                await first.StageAsync(new string('2', 64), new string('A', 64), plain, CancellationToken.None)
                    .ConfigureAwait(false);
                identity = (await first.ReadAsync(new string('1', 64), CancellationToken.None).ConfigureAwait(false))!
                    .StageIdentitySha256;
            }

            using var restarted = CreateStore(root);
            var staged = await restarted.ReadAsync(new string('1', 64), CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(staged);
            Assert.AreEqual(identity, staged.StageIdentitySha256);
            // The stage keeps the canonical (rounded) footprints that a directly created projected scene carries.
            var expected = JsonSerializer.Serialize(ProjectedSceneJson.Create(ProjectedSceneKind.Predicted, resolved,
                ProjectedSceneImageTransformV1.Identity(resolved.Request.Projection.WidthPixels,
                    resolved.Request.Projection.HeightPixels),
                source, resolved.Request.ProjectionVersion, resolved.Request.ProjectionVersion).ResolvedFootprints);
            Assert.AreEqual(expected, JsonSerializer.Serialize(staged.ResolvedFootprints));
            var bound = staged.Bind(source, ProjectedSceneKind.Predicted);
            Assert.AreEqual(ProjectedSceneV1.ResolvedFootprintSchemaVersion, bound.SchemaVersion);
            Assert.AreEqual(expected, JsonSerializer.Serialize(bound.ResolvedFootprints));
            await AssertPreviousCanonicalStageAsync(root, staged).ConfigureAwait(false);

            // A stage without resolved footprints keeps binding the released v1 scene.
            var plainStaged = await restarted.ReadAsync(new string('2', 64), CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(plainStaged);
            Assert.IsNull(plainStaged.ResolvedFootprints);
            var plainBound = plainStaged.Bind(source, ProjectedSceneKind.Predicted);
            Assert.AreEqual(ProjectedSceneV1.CurrentSchemaVersion, plainBound.SchemaVersion);
            Assert.IsNull(plainBound.ResolvedFootprints);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StageAsync_LayoutAndDeepSkyMatchPreviousCanonicalBytes(bool includeDeepSky)
    {
        var root = CreateRoot();
        try
        {
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            if (includeDeepSky)
            {
                var observer = scene.Request.Observer;
                var ra = AstronomyTime.LocalMeanSiderealDegrees(FixtureUtc, observer.LongitudeDegrees) / 15;
                var galaxy = new DeepSkyObject("NGC0224", "NGC 224", "M31", "G", ra, observer.LatitudeDegrees,
                    "And", 60, 30, 35, 4.29, 3.44, null, null, 31, null, null, "Andromeda Galaxy");
                var semantics = new DeepSkySemantics("OpenNGC", "fixture", new string('a', 40), new Uri("https://example.invalid/deep-sky"),
                    "CC BY-SA 4.0", "equatorial-j2000-icrs-aligned", "J2000.0", "arcminute",
                    "degrees-north-through-east-0-inclusive-to-180-exclusive", "1-widest-2-standard-3-narrowest",
                    "b-mag-per-square-arcsecond-within-25-mag-isophote");
                var catalog = new DeepSkyCatalog(semantics, [galaxy],
                    [new("M31", galaxy.Id, DeepSkyAliasKinds.Messier), new(galaxy.Designation, galaxy.Id, DeepSkyAliasKinds.Designation)], [], []);
                scene = scene.WithCuratedDeepSky(catalog, new ProjectedSceneDeepSkySelection(128, 32, 0, 1, 0.1));
            }

            var layout = new FrameLayoutDescriptor(64, 64, 128, CameraPixelFormat.BayerRggb16,
                FrameByteOrder.LittleEndian, 16, 16, FrameSamplePacking.ByteAligned, ColorFilterArrayPattern.Rggb,
                0, ushort.MaxValue, 8192)
            {
                Readout = new(68, 68, 2, 2, 64, 64, 1, 1, FrameBinningAlgorithm.IdentityV1, 0, 0)
            };
            var source = new ProjectedSceneSource(Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Guid.Parse("22222222-2222-2222-2222-222222222222"), new string('A', 64));
            var projected = ProjectedSceneJson.Create(ProjectedSceneKind.Predicted, scene,
                ProjectedSceneImageTransformV1.Identity(layout.Width, layout.Height), source,
                scene.Request.ProjectionVersion, scene.Request.ProjectionVersion);
            var facts = new CaptureProjectedSceneStageFacts(new string('C', 64), layout, ProjectedSceneKind.Predicted,
                projected.SceneIdentitySha256);
            var stageKey = new string('3', 64);
            using var store = CreateStore(root);
            await store.StageAsync(stageKey, new string('A', 64), scene, facts, CancellationToken.None).ConfigureAwait(false);
            var staged = await store.ReadAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(staged);
            Assert.AreEqual(layout, staged.Layout);
            Assert.AreEqual(projected.SceneIdentitySha256, staged.StageSceneIdentitySha256);
            if (includeDeepSky)
            {
                Assert.HasCount(1, staged.DeepSky!.Objects);
                Assert.AreEqual(ProjectedSceneV1.DeepSkySchemaVersion, staged.Bind(source, facts.IntendedKind).SchemaVersion);
            }
            else
            {
                Assert.IsNull(staged.DeepSky);
            }
            await AssertPreviousCanonicalStageAsync(root, staged).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task StageAsync_ExactDuplicateIsIdempotentAndConflictIsRejected()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumFileCount: 1);
            var sceneId = new string('B', 64);
            var stageKey = new string('2', 64);
            var original = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            await store.StageAsync(stageKey, sceneId, original, CancellationToken.None).ConfigureAwait(false);
            await store.StageAsync(stageKey, sceneId, original, CancellationToken.None).ConfigureAwait(false);

            var changed = await CreateSceneAsync(FixtureUtc.AddSeconds(1), 10).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await store.StageAsync(stageKey, sceneId, changed, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeleteAsync_RemovesOnlyExplicitlyCommittedStage()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var firstId = new string('C', 64);
            var secondId = new string('D', 64);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            var sceneId = new string('A', 64);
            await store.StageAsync(firstId, sceneId, scene, CancellationToken.None).ConfigureAwait(false);
            await store.StageAsync(secondId, sceneId, scene, CancellationToken.None).ConfigureAwait(false);

            await store.DeleteAsync(firstId, CancellationToken.None).ConfigureAwait(false);

            Assert.IsNull(await store.ReadAsync(firstId, CancellationToken.None).ConfigureAwait(false));
            Assert.IsNotNull(await store.ReadAsync(secondId, CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CompletedMarker_IsIdempotentAndReconciliationDeletesItDespiteRawOwnership()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var stageKey = new string('6', 64);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            await store.StageAsync(stageKey, new string('7', 64), scene, CancellationToken.None).ConfigureAwait(false);

            await store.MarkCompletedAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
            await store.MarkCompletedAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
            var completedPath = Path.Combine(root, "staging", "projected-scenes", $"{stageKey}.completed.json");
            Assert.IsTrue(File.Exists(completedPath));

            await store.ReconcileAsync(new HashSet<string>([stageKey], StringComparer.Ordinal), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsFalse(File.Exists(completedPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }


    [TestMethod]
    public async Task StageAsync_EnforcesFileCountBound()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumFileCount: 1);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            await store.StageAsync(new string('E', 64), new string('A', 64), scene, CancellationToken.None).ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await store.StageAsync(new string('F', 64), new string('A', 64), scene, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadAsync_RejectsOversizedFileBeforePayloadRead()
    {
        var root = CreateRoot();
        try
        {
            var stageKey = new string('7', 64);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{stageKey}.json");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(ProjectedSceneJson.MaximumPayloadBytes + 1L);
            }
            using var store = CreateStore(root);

            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await store.ReadAsync(stageKey, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadAndDeleteAsync_DisappearedStageIsUnavailableAndIdempotent()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var stageKey = new string('8', 64);

            Assert.IsNull(await store.ReadAsync(stageKey, CancellationToken.None).ConfigureAwait(false));
            await store.DeleteAsync(stageKey, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_RetainsOwnedAndPrunesCanonicalUnownedAndTemporaryStages()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            var owned = new string('9', 64);
            var unowned = new string('A', 64);
            var sceneId = new string('B', 64);
            await store.StageAsync(owned, sceneId, scene, CancellationToken.None).ConfigureAwait(false);
            await store.StageAsync(unowned, sceneId, scene, CancellationToken.None).ConfigureAwait(false);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            await File.WriteAllBytesAsync(Path.Combine(directory, ".orphan.tmp"), [1]).ConfigureAwait(false);

            await store.ReconcileAsync(new HashSet<string>([owned], StringComparer.Ordinal), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsNotNull(await store.ReadAsync(owned, CancellationToken.None).ConfigureAwait(false));
            Assert.IsNull(await store.ReadAsync(unowned, CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(File.Exists(Path.Combine(directory, ".orphan.tmp")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_PreservesUnrecognizedStageAndMarkerSchemas()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var active = Path.Combine(directory, new string('A', 64) + ".json");
            var completed = Path.Combine(directory, new string('B', 64) + ".completed.json");
            var nested = new string('[', 70) + "0" + new string(']', 70) + "}";
            var stage = """{"schemaVersion":"projected-scene-stage-v2","futureShape":""" + nested;
            var marker = """{"schema":"projected-scene-cleanup-marker-v2","futureShape":""" + nested;
            await File.WriteAllTextAsync(active, stage).ConfigureAwait(false);
            await File.WriteAllTextAsync(completed, marker).ConfigureAwait(false);

            await store.MarkCompletedAsync(new string('A', 64), CancellationToken.None).ConfigureAwait(false);
            await store.DeleteCompletedAsync(new string('B', 64), CancellationToken.None).ConfigureAwait(false);
            var result = await store.ReconcileAsync(new HashSet<string>(StringComparer.Ordinal), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(new ProjectedSceneStageReconciliationResult(2, 0, 0), result);
            Assert.AreEqual(stage, await File.ReadAllTextAsync(active).ConfigureAwait(false));
            Assert.AreEqual(marker, await File.ReadAllTextAsync(completed).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("canonical")]
    [DataRow("late")]
    [DataRow("split-name")]
    [DataRow("split-value")]
    [DataRow("depth-limit")]
    [DataRow("long-token")]
    [DataRow("oversized")]
    public async Task Cleanup_PreservesLateFutureSchemaInActiveAndCompletedFiles(string shape)
    {
        var root = CreateRoot();
        var token = CancellationToken.None;
        try
        {
            using var store = CreateStore(root);
            var key = new string('A', 64);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var active = Path.Combine(directory, key + ".json");
            var completed = Path.Combine(directory, key + ".completed.json");
            string stage, marker;
            if (shape == "canonical")
            {
                var scene = await CreateSceneAsync(FixtureUtc, 10, starCount: 215).ConfigureAwait(false);
                Assert.HasCount(215, scene.Objects);
                await store.StageAsync(key, new string('B', 64), scene, token).ConfigureAwait(false);
                await store.Lifecycle.ResolvePendingAsync(key).ConfigureAwait(false);
                var canonical = await File.ReadAllTextAsync(active, token).ConfigureAwait(false);
                var offset = canonical.IndexOf(StagedProjectedSceneDocument.CurrentSchemaVersion, StringComparison.Ordinal);
                Assert.IsGreaterThan(140_000, offset);
                var objects = canonical.IndexOf("\"objects\"", StringComparison.Ordinal);
                Assert.IsTrue(objects >= 0 && objects < offset);
                Console.WriteLine($"Canonical 215-object stage length {canonical.Length}, schema offset {offset}.");
                stage = marker = canonical.Replace(StagedProjectedSceneDocument.CurrentSchemaVersion,
                    "projected-scene-stage-v2", StringComparison.Ordinal);
            }
            else
            {
                var length = shape switch
                {
                    "split-name" or "split-value" or "depth-limit" => 10,
                    "late" => 16_400,
                    "long-token" => 100_000,
                    _ => ProjectedSceneJson.MaximumPayloadBytes
                };
                var depth = shape == "depth-limit" ? 600 : 70;
                var prefix = "{\"data\":\"" + new string('a', length) + "\",\"nested\":" +
                    new string('[', depth) + "0" + new string(']', depth) + ",";
                if (shape == "split-name") prefix = prefix.PadRight(16 * 1024 - 4);
                if (shape == "split-value") prefix = prefix.PadRight(16 * 1024 - 20);
                stage = prefix + "\"schemaVersion\":\"projected-scene-stage-v2\"}";
                marker = prefix + "\"schema\":\"projected-scene-cleanup-marker-v2\"}";
            }
            await File.WriteAllTextAsync(active, stage, token).ConfigureAwait(false);
            await store.MarkCompletedAsync(key, token).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(active));
            Assert.IsFalse(File.Exists(completed));
            await File.WriteAllTextAsync(completed, marker, token).ConfigureAwait(false);
            await store.DeleteCompletedAsync(key, token).ConfigureAwait(false);
            Assert.IsTrue(File.Exists(completed));

            var result = await store.ReconcileAsync(new HashSet<string>(), token).ConfigureAwait(false);
            Assert.AreEqual(new ProjectedSceneStageReconciliationResult(2, 0, 0), result);
            Assert.AreEqual(stage, await File.ReadAllTextAsync(active, token).ConfigureAwait(false));
            Assert.AreEqual(marker, await File.ReadAllTextAsync(completed, token).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Cleanup_NestedSchemaDoesNotProtectUnownedDebris()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var active = Path.Combine(directory, new string('A', 64) + ".json");
            var completed = Path.Combine(directory, new string('B', 64) + ".completed.json");
            await File.WriteAllTextAsync(active, """{"data":{"schemaVersion":"projected-scene-stage-v2"}}""").ConfigureAwait(false);
            await File.WriteAllTextAsync(completed, """{"data":[{"schema":"projected-scene-cleanup-marker-v2"}]}""").ConfigureAwait(false);
            var result = await store.ReconcileAsync(new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(new ProjectedSceneStageReconciliationResult(2, 2, 0), result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(".json", false)]
    [DataRow(".completed.json", false)]
    [DataRow(".json", true)]
    [DataRow(".completed.json", true)]
    public async Task ReconcileAsync_ReclaimsOversizedDebrisAndRestoresStageAdmission(string suffix, bool truncatedJson)
    {
        var root = CreateRoot();
        try
        {
            using var store = new ProjectedSceneStagingStore(
                Options.Create(new CameraAgentHostOptions
                {
                    RawIngressRoot = root,
                    ProjectedSceneStaging = new ProjectedSceneStagingOptions { MaximumTotalBytes = ProjectedSceneJson.MaximumPayloadBytes }
                }));
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var debris = Path.Combine(directory, new string('A', 64) + suffix);
            using (var file = File.Create(debris))
            {
                if (truncatedJson) file.Write("""{"schemaVersion":"debris","invalid":"""u8);
                file.SetLength(ProjectedSceneJson.MaximumPayloadBytes + 1L);
            }
            var scene = await CreateSceneAsync(DateTimeOffset.UnixEpoch, 10).ConfigureAwait(false);
            var stageKey = new string('B', 64);
            var sceneId = new string('C', 64);
            var token = CancellationToken.None;
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await store.StageAsync(stageKey, sceneId, scene, token).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.AreEqual(1, (await store.ReconcileAsync(new HashSet<string>(), token).ConfigureAwait(false)).Deleted);

            Assert.IsFalse(File.Exists(debris));
            await store.StageAsync(stageKey, sceneId, scene, token).ConfigureAwait(false);
            Assert.IsNotNull(await store.ReadAsync(stageKey, token).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_OverBoundDeletesInvalidAndAdvancesCursor()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumReconciliationEntries: 1);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var invalid = Path.Combine(directory, $"{new string('1', 64)}.json");
            await File.WriteAllTextAsync(invalid, "not-json").ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(directory, ".second.tmp"), [1]).ConfigureAwait(false);

            var first = await store.ReconcileAsync(
                new HashSet<string>(StringComparer.Ordinal), CancellationToken.None).ConfigureAwait(false);
            var second = await store.ReconcileAsync(
                new HashSet<string>(StringComparer.Ordinal), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(File.Exists(invalid));
            Assert.IsFalse(File.Exists(Path.Combine(directory, ".second.tmp")));
            Assert.IsTrue(first.BacklogCount > 0);
            Assert.AreEqual(0, second.BacklogCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_InvalidPrefixDoesNotBlockValidOrphanCleanup()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumReconciliationEntries: 4);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            var validKey = new string('F', 64);
            await store.StageAsync(validKey, new string('E', 64), scene, CancellationToken.None).ConfigureAwait(false);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            var invalid = Path.Combine(directory, $"{new string('0', 64)}.json");
            await File.WriteAllTextAsync(invalid, "invalid").ConfigureAwait(false);

            await store.ReconcileAsync(new HashSet<string>(StringComparer.Ordinal), CancellationToken.None)
                .ConfigureAwait(false);
            await store.ReconcileAsync(new HashSet<string>(StringComparer.Ordinal), CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsFalse(File.Exists(invalid));
            Assert.IsNull(await store.ReadAsync(validKey, CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_ManyOwnedEntriesCompleteCycleWithoutPerpetualBacklog()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumReconciliationEntries: 2);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);
            var owned = Enumerable.Range(0, 5)
                .Select(index => index.ToString("X64", System.Globalization.CultureInfo.InvariantCulture))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in owned)
                await store.StageAsync(key, new string('A', 64), scene, CancellationToken.None).ConfigureAwait(false);

            ProjectedSceneStageReconciliationResult result;
            var passes = 0;
            do
            {
                result = await store.ReconcileAsync(owned, CancellationToken.None).ConfigureAwait(false);
                passes++;
            } while (result.BacklogCount > 0 && passes < 10);

            Assert.AreEqual(0, result.BacklogCount);
            Assert.AreEqual(3, passes);
            Assert.AreEqual(5, Directory.EnumerateFiles(Path.Combine(root, "staging", "projected-scenes"), "*.json").Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_ManyInvalidEntriesAreDeletedWithoutPerpetualBacklog()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumReconciliationEntries: 2);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            for (var index = 0; index < 5; index++)
                await File.WriteAllTextAsync(Path.Combine(directory,
                    $"{index.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)}.json"), "invalid")
                    .ConfigureAwait(false);

            ProjectedSceneStageReconciliationResult result;
            do
            {
                result = await store.ReconcileAsync(new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);
            } while (result.BacklogCount > 0);

            Assert.AreEqual(0, result.BacklogCount);
            Assert.AreEqual(0, Directory.EnumerateFiles(directory, "*.json").Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_InvalidKeyReleasesHardCapacity()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumFileCount: 1);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var invalid = Path.Combine(directory, "invalid.json");
            await File.WriteAllTextAsync(invalid, "invalid").ConfigureAwait(false);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await store.StageAsync(new string('A', 64), new string('B', 64), scene, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);

            await store.ReconcileAsync(new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);
            await store.StageAsync(new string('A', 64), new string('B', 64), scene, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsFalse(File.Exists(invalid));
            Assert.IsNotNull(await store.ReadAsync(new string('A', 64), CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_OwnedInvalidEvidenceIsRetainedUntouched()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var stageKey = new string('D', 64);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{stageKey}.json");
            byte[] bytes = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);

            await store.ReconcileAsync(
                new HashSet<string>([stageKey], StringComparer.Ordinal), CancellationToken.None).ConfigureAwait(false);

            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_TransientInspectionFailureRemainsVisibleAndDoesNotDeleteEvidence()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = CreateRoot();
        var target = string.Concat(root, "-target");
        try
        {
            using var store = CreateStore(root);
            var stageKey = new string('E', 64);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(target, "retained").ConfigureAwait(false);
            var path = Path.Combine(directory, $"{stageKey}.json");
            File.CreateSymbolicLink(path, target);

            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
                await store.ReconcileAsync(new HashSet<string>(), CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);

            Assert.IsTrue(File.Exists(path));
            Assert.AreEqual("retained", await File.ReadAllTextAsync(target).ConfigureAwait(false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            File.Delete(target);
        }
    }

    [TestMethod]
    public async Task ReconcileAsync_ActionablesDrainAcrossBatchesAndNewTempAfterZeroIsDiscovered()
    {
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root, maximumReconciliationEntries: 2);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            for (var index = 0; index < 5; index++)
                await File.WriteAllBytesAsync(Path.Combine(directory, $".{index}.tmp"), [1]).ConfigureAwait(false);

            ProjectedSceneStageReconciliationResult result;
            do
            {
                result = await store.ReconcileAsync(new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);
            } while (result.BacklogCount > 0);
            Assert.AreEqual(0, Directory.EnumerateFiles(directory, "*.tmp").Count());

            var later = Path.Combine(directory, ".later.tmp");
            await File.WriteAllBytesAsync(later, [1]).ConfigureAwait(false);
            var periodic = await store.ReconcileAsync(new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(File.Exists(later));
            Assert.AreEqual(0, periodic.BacklogCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadAsync_LinuxRejectsStageSymlinkWithoutFollowingTarget()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = CreateRoot();
        try
        {
            using var store = CreateStore(root);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(root, "target.json");
            await File.WriteAllTextAsync(target, "secret").ConfigureAwait(false);
            var stageKey = new string('2', 64);
            File.CreateSymbolicLink(Path.Combine(directory, $"{stageKey}.json"), target);

            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
                await store.ReadAsync(stageKey, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task StageAsync_ConcurrentStoreInstancesAuthenticateIdenticalAndRejectConflict()
    {
        var root = CreateRoot();
        try
        {
            var publishArrivals = 0;
            var publishersReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ValueTask WaitForConcurrentPublisher(CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref publishArrivals) == 2)
                {
                    publishersReady.TrySetResult(true);
                }
                return new ValueTask(publishersReady.Task.WaitAsync(cancellationToken));
            }
            Func<CancellationToken, ValueTask>? beforeNonLinuxPublish = OperatingSystem.IsLinux()
                ? null
                : WaitForConcurrentPublisher;

            using var first = CreateStore(root, beforeNonLinuxPublish: beforeNonLinuxPublish);
            using var second = CreateStore(root, beforeNonLinuxPublish: beforeNonLinuxPublish);
            var stageKey = new string('3', 64);
            var sceneId = new string('4', 64);
            var scene = await CreateSceneAsync(FixtureUtc, 10).ConfigureAwait(false);

            await Task.WhenAll(
                first.StageAsync(stageKey, sceneId, scene, CancellationToken.None).AsTask(),
                second.StageAsync(stageKey, sceneId, scene, CancellationToken.None).AsTask()).ConfigureAwait(false);
            var directory = Path.Combine(root, "staging", "projected-scenes");
            Assert.AreEqual(OperatingSystem.IsLinux() ? 0 : 2, publishArrivals);
            Assert.AreEqual(0, Directory.EnumerateFiles(directory, "*.tmp").Count());

            var changed = await CreateSceneAsync(FixtureUtc.AddSeconds(1), 10).ConfigureAwait(false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
                await second.StageAsync(stageKey, sceneId, changed, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.AreEqual(0, Directory.EnumerateFiles(directory, "*.tmp").Count());

            using var bounded = CreateStore(root, maximumFileCount: 1);
            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await bounded.StageAsync(new string('5', 64), new string('6', 64), changed, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void EnsureAncestorChainHasNoLinks_RejectsConfiguredRootAncestorSymlink()
    {
        var root = CreateRoot();
        try
        {
            var physical = Path.Combine(root, "physical");
            Directory.CreateDirectory(physical);
            var link = Path.Combine(root, "linked");
            Directory.CreateSymbolicLink(link, physical);

            Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
                ProjectedSceneStagingStore.EnsureAncestorChainHasNoLinks(link));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertPreviousCanonicalStageAsync(string root, StagedProjectedSceneDocument staged)
    {
        var previousOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var previousIdentity = CaptureContractJson.ComputeCanonicalJsonSha256(JsonSerializer.SerializeToElement(
            staged with { StageIdentitySha256 = string.Empty }, previousOptions));
        Assert.AreEqual(previousIdentity, staged.StageIdentitySha256);
        var previousBytes = JsonSerializer.SerializeToUtf8Bytes(
            CaptureContractJson.Canonicalize(JsonSerializer.SerializeToElement(staged, previousOptions)));
        var path = Path.Combine(root, "staging", "projected-scenes", $"{staged.StageKey}.json");
        var actualBytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        CollectionAssert.AreEqual(previousBytes, actualBytes);
    }

    private static ProjectedSceneStagingStore CreateStore(
        string root,
        int maximumFileCount = 128,
        int maximumReconciliationEntries = 512,
        Func<CancellationToken, ValueTask>? beforeNonLinuxPublish = null,
        ProjectedSceneStageLifecycleCoordinator? lifecycle = null)
    {
        var options = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = root,
            ProjectedSceneStaging = new ProjectedSceneStagingOptions
            {
                MaximumFileCount = maximumFileCount,
                MaximumTotalBytes = 128L * 1024 * 1024,
                MaximumReconciliationEntries = maximumReconciliationEntries
            }
        });
        return new ProjectedSceneStagingStore(
            options,
            lifecycle,
            beforeNonLinuxPublish: beforeNonLinuxPublish);
    }

    internal static async ValueTask<VisibleScene> CreateSceneAsync(
        DateTimeOffset utc, double rightAscensionHours, bool resolvedSun = false, int starCount = 1)
    {
        var catalog = new InMemoryCelestialCatalog(Enumerable.Range(0, starCount).Select(index =>
            new CelestialCatalogObject(index == 0 ? "test-star" : $"test-star-{index}", "Test Star", rightAscensionHours, 45, 1)));
        var builder = resolvedSun
            ? new VisibleSceneBuilder(catalog, null, new AstronomyEnginePlanetEphemeris())
            : new VisibleSceneBuilder(catalog);
        var scene = await builder.BuildAsync(new VisibleSceneRequest(
            utc, new ObserverLocation(35, -115, 1000),
            new EquidistantProjectionContext(32, 32, 25, 25, WidthPixels: 64, HeightPixels: 64),
            new CatalogQuery(6.5, Math.Max(10, starCount)),
            new CatalogMetadata("test", "1", new Uri("https://example.invalid/catalog"), new string('0', 64), "test", "1"),
            projectionVersion: "test-projection-v1",
            algorithmVersion: "test-astronomy-v1",
            solarSystemBodies: resolvedSun ? [SolarSystemBody.Sun] : null)).ConfigureAwait(false);
        return resolvedSun
            ? scene.WithResolvedBodies([new SolarDiskAppearance(SolarSystemBody.Sun, utc, new AltAzPoint(70, 0), 5, 0, 1, 0,
                149600000)])
            : scene;
    }

    private static string CreateRoot()
        => FileSystemTestPaths.CreatePhysicalTemporaryDirectory("skymonitor-tests");

    private static DateTimeOffset FixtureUtc { get; } = new(2026, 1, 15, 8, 0, 0, TimeSpan.Zero);
}
