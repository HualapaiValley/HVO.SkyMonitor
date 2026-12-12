using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing;

// Reuse the lineage fixture's actual graph services, lease/handler and completion.
public sealed partial class RollingCombinationWindowLineageTests
{
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(20);
    private static readonly int[] EmptyCheckpoint = [0, 0, 0];

    // Stabilize persisted times without substituting the monotonic clock used by timers.
    private sealed class EvidenceClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => FixtureUtc.AddHours(1);
    }

    [TestMethod]
    [TestCategory("Manual")]
    [DoNotParallelize]
    public async Task MeasureRollingPublicationAndIngress()
    {
        var output = Environment.GetEnvironmentVariable("HVO_ROLLING_OUTPUT");
        if (string.IsNullOrEmpty(output)) Assert.Inconclusive("Use docs/validation/issue-2499/measure.py.");
        var revision = Environment.GetEnvironmentVariable("HVO_ROLLING_REVISION")!;
        var trial = int.Parse(Environment.GetEnvironmentVariable("HVO_ROLLING_TRIAL")!, CultureInfo.InvariantCulture);
        var label = Environment.GetEnvironmentVariable("HVO_ROLLING_LABEL")!;
        var assembly = GetType().Assembly;
        Assert.AreEqual("Release", assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration);
        StringAssert.Contains(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion, revision, StringComparison.Ordinal);
        var cell = Environment.GetEnvironmentVariable("HVO_ROLLING_CELL")!.Split('-');
        var color = cell[0] == "W2";
        var publication = cell[1] == "raw";
        var sparse = cell[1] == "sparse";
        var size = int.Parse(cell[2], CultureInfo.InvariantCulture);
        var inputs = publication ? size : WindowSize;
        var frames = Enumerable.Range(0, WindowSize).Select(i => Frame(color, i)).ToArray();
        var hashes = frames.Select(f => PayloadChecksum.ComputeSha256(f.PixelData.Span)).ToArray();
        var average = ReferenceMean(frames);
        var root = CreateRoot();
        try
        {
            var config = RawConfiguration(root, frames[0], inputs);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSiloTestInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["CameraAgent:RawIngressRoot"] = root,
                    ["CameraAgent:RawIngressReserveBytes"] = "0"
                }).Build());
            services.AddSingleton<TimeProvider>(new EvidenceClock());
            using var provider = services.BuildServiceProvider();
            var ingress = provider.GetRequiredService<IRawCaptureIngress>();
            var telemetry = provider.GetRequiredService<RawIngressTelemetry>();
            var startup = RollingProbe.Current = new(frames[0].PixelData.Length);
            var start = RollingProbe.Start();
            await ingress.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            startup.End("initialize", start);
            Assert.AreEqual(1, startup.Reconciliations);
            var registry = await provider.GetRequiredService<ProcessingGraphOperationsCoordinator>()
                .EnsureConfiguredBasicAsync(config, CancellationToken.None).ConfigureAwait(false);
            using var store = CreateStore(root);
            using var journal = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "journal", "raw-ingress.db"), Pooling = false
            }.ToString());
            await journal.OpenAsync().ConfigureAwait(false);
            using var seed = new SqliteConnection("Data Source=:memory:");
            var history = new List<ReconstructionDescriptor>();
            if (!publication)
            {
                await seed.OpenAsync().ConfigureAwait(false);
                journal.BackupDatabase(seed);
                SeedHistory(seed, root, config, frames[0], hashes[0], size, sparse, history);
            }

            using var process = Process.GetCurrentProcess();
            var samples = new List<object>();
            var ownership = new List<object>();
            var checkpoints = new List<object>();
            var bucket = provider.GetRequiredService<SiloTestStore>();
            var versions = new HashSet<string>(StringComparer.Ordinal);
            var frameBytes = frames[0].PixelData.Length;
            var pageSize = GetPageSize(journal);
            RollingProbe? retry = null;
            for (var index = 0; index < 35; index++)
            {
                // In history mode keep one idle connection open across admission. A
                // last-close checkpoint would otherwise destroy the postcondition.
                WalState? restored = null;
                int[]? truncate = null;
                WalState? before = null;
                if (publication)
                {
                    await journal.CloseAsync().ConfigureAwait(false);
                }
                else
                {
                    seed.BackupDatabase(journal);
                    restored = ReadWal(journal);
                    truncate = ResetWal(journal);
                    before = ReadWal(journal);
                    Assert.AreEqual(new WalState(0, 0, 0), before);
                }
                var slot = index % WindowSize;
                var frame = frames[slot];
                var submission = Submission(frame, index);
                var probe = RollingProbe.Current = new(frame.PixelData.Length);
                var wait = telemetry.TotalLockWait;
                var locks = telemetry.LockWaitSamples;
                var flushes = telemetry.FileFlushCount;
                var syncs = telemetry.DirectorySyncCount;
                var cpu = process.TotalProcessorTime;
                var gen2 = GC.CollectionCount(2);
                var allocated = GC.GetTotalAllocatedBytes(precise: true);
                start = RollingProbe.Start();
                var receipt = await ingress.AcceptAsync(config, submission, CancellationToken.None).ConfigureAwait(false);
                var ingressMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var lockMs = (telemetry.TotalLockWait - wait).TotalMilliseconds;
                var lockSamples = telemetry.LockWaitSamples - locks;
                if (publication)
                {
                    probe.Stage = "admission";
                    await SiloInfrastructureFixture.SettleRawAdmissionsAsync(provider, CancellationToken.None).ConfigureAwait(false);
                    probe.Stage = "lane";
                    var lane = RollingProbe.Start();
                    await DrainOneAsync(provider, config).ConfigureAwait(false);
                    probe.End("lane", lane);
                }
                var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                var collections = GC.CollectionCount(2) - gen2;
                var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                flushes = telemetry.FileFlushCount - flushes;
                syncs = telemetry.DirectorySyncCount - syncs;
                process.Refresh();
                var workingSet = process.WorkingSet64;
                var peak = process.PeakWorkingSet64;
                var verification = RollingProbe.Current = new(frameBytes);
                if (!publication)
                {
                    var after = ReadWal(journal);
                    Assert.IsTrue(after.Frames is > 0 and < 1000);
                    Assert.AreEqual(0, after.Backfilled);
                    Assert.AreEqual(32L + (pageSize + 24L) * after.Frames, after.Bytes);
                    checkpoints.Add(new { index, restored, truncate, before, after });
                }

                Assert.IsNotNull(receipt);
                Assert.AreEqual(RawIngressOutcome.Committed, receipt.Outcome);
                Assert.AreEqual(registry.ActiveRevisionId, receipt.Manifest.CaptureGraphRevisionId);
                var raw = receipt.Manifest.Descriptor;
                Assert.AreEqual(hashes[slot], raw.Artifact.ChecksumSha256);
                Assert.AreEqual(publication ? index + 1 : size, raw.Capture.CaptureSequence);
                Assert.IsTrue(probe.Milliseconds.ContainsKey("refresh"));
                Assert.AreEqual(0, probe.Reconciliations + probe.RetryChecks + probe.KeyedHits);
                var expected = history.Append(raw).TakeLast(sparse ? 1 : inputs).ToArray();
                if (publication) await journal.OpenAsync().ConfigureAwait(false);
                VerifyFrozen(journal, raw, expected);
                Assert.AreEqual(expected.Length, probe.Selected);
                object? product = null;
                if (publication)
                {
                    history.Add(raw);
                    var node = await store.ReadNodeAsync(raw.Capture.CaptureId, RollingNodeId, CancellationToken.None)
                        .ConfigureAwait(false);
                    Assert.IsNotNull(node);
                    Assert.AreEqual(DurableProcessingNodeStatus.Completed, node.Status);
                    var published = node.Outputs.Single();
                    var observed = probe.Transfers.Where(t => t.Operation == "silo.get" && t.Stage == "frozen")
                        .Select(t => t.Sha256).ToArray();
                    CollectionAssert.AreEqual(expected.Select(d => d.Artifact.ChecksumSha256).ToArray(), observed);
                    Assert.AreEqual(1, probe.Transfers.Count(t => t.Stage == "primary" && t.Operation == "silo.get" &&
                        t.Sha256 == hashes[slot]));
                    Assert.AreEqual(1 + expected.Length, probe.DestinationArrays);
                    versions.Add(hashes[slot]);
                    versions.Add(published.Artifact.ChecksumSha256);
                    var retained = bucket.FrameVersions(frameBytes);
                    CollectionAssert.AreEquivalent(versions.ToArray(), retained);
                    if (index >= WindowSize)
                    {
                        product = await CheckOutputAsync(provider, published, expected,
                            inputs == 1 ? frame.PixelData : average).ConfigureAwait(false);
                    }
                    ownership.Add(new
                    {
                        index, retained, output = published.Artifact.ChecksumSha256, frozen = observed,
                        probe.DestinationArrays, probe.PutCapacities,
                        gets = probe.Transfers.Count(t => t.Operation == "fixture.get.copy"),
                        copies = probe.Transfers.Count(t => t.Operation == "rolling.copy"),
                        verificationGets = verification.Transfers.Count(t => t.Operation == "fixture.get.copy"),
                        verificationDestinations = verification.DestinationArrays
                    });
                }
                else if (index == 34)
                {
                    // Repeat a committed identity separately. Do not include this validation in fresh ingress.
                    retry = RollingProbe.Current = new(frame.PixelData.Length);
                    var existing = await ingress.AcceptAsync(config, submission, CancellationToken.None).ConfigureAwait(false);
                    Assert.AreEqual(RawIngressOutcome.Existing, existing?.Outcome);
                    Assert.AreEqual(1, retry.KeyedHits);
                    Assert.AreEqual(1, retry.RetryChecks);
                    Assert.AreEqual(0, retry.Queried);
                }
                if (index >= WindowSize)
                    samples.Add(new
                    {
                        index, elapsedMs, ingressMs, lockMs, lockSamples, bytes, collections, cpuMs,
                        workingSet, peak,
                        flushes, syncs, receipt.CommittedManifestSha256, receipt.Manifest.CaptureGraphRevisionId,
                        primary = raw.Artifact.ArtifactId, raw.Artifact.ChecksumSha256,
                        sources = expected.Select(source => new { source.Artifact.ArtifactId, source.Artifact.ChecksumSha256 }),
                        probe, product
                    });
            }
            var result = new
            {
                revision, cell, trial, label, seed = 2025, hashes, warmups = WindowSize, startup, retry,
                ownership, checkpoints, pageSize, sqlite = journal.ServerVersion,
                runtime = RuntimeInformation.FrameworkDescription, GCSettings.IsServerGC, samples
            };
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            await JsonSerializer.SerializeAsync(file, result).ConfigureAwait(false);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private sealed record WalState(int Frames, int Backfilled, long Bytes);

    private static int GetPageSize(SqliteConnection journal)
    {
        using var command = journal.CreateCommand();
        command.CommandText = "PRAGMA page_size;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static WalState ReadWal(SqliteConnection journal)
    {
        using var command = journal.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(NOOP);";
        using var reader = command.ExecuteReader();
        Assert.IsTrue(reader.Read());
        Assert.AreEqual(0, reader.GetInt32(0));
        return new(reader.GetInt32(1), reader.GetInt32(2), new FileInfo(journal.DataSource + "-wal").Length);
    }

    private static int[] ResetWal(SqliteConnection journal)
    {
        using var command = journal.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var reader = command.ExecuteReader();
        Assert.IsTrue(reader.Read());
        int[] result = [reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)];
        CollectionAssert.AreEqual(EmptyCheckpoint, result);
        return result;
    }

    private static CameraModuleConfig RawConfiguration(string root, CameraFrame frame, int windowSize)
    {
        var config = CreateConfiguration(root);
        var color = frame.PixelFormat == CameraPixelFormat.BayerRggb16;
        return config with
        {
            Module = new CameraModuleDescriptor("Test"),
            Rig = config.Rig with
            {
                Sensor = new SensorProfile(color ? "W2" : "W1", frame.Width, frame.Height, color ? 2.4 : 5.86,
                    color ? SensorColorMode.Color : SensorColorMode.Mono, frame.PixelFormat,
                    color ? SensorResponseMode.BayerRaw : SensorResponseMode.Monochrome),
                Pipeline = new PipelineExposureProfile(Exposure, Exposure, Exposure, 1, 1)
            },
            Pipeline = config.Pipeline with
            {
                Steps = [new CaptureProcessingStepConfig("RollingCombination", RollingNodeId,
                    Options: JsonSerializer.SerializeToElement(new { windowSize }), DependsOn: ["$raw"])]
            }
        };
    }

    // The #93 fixtures and per-source offsets, including the W2 14-bit wrap.
    private static CameraFrame Frame(bool color, int slot)
    {
        var (width, height) = color ? (3096, 2080) : (1936, 1216);
        var format = color ? CameraPixelFormat.BayerRggb16 : CameraPixelFormat.Mono16;
        var pixels = new byte[width * height * 2];
        var maximum = color ? 16383 : 65535;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sample = color ? 64 + 2025 + 31 * x + 17 * y + 997 * (2 * (y & 1) + (x & 1))
                    : 2025 + 257 * (y * width + x);
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(2 * (y * width + x)), (ushort)((sample + 113 * slot) & maximum));
            }
        }
        return new CameraFrame(FixtureUtc, width, height, format, pixels, new FrameMetadata(Exposure, 1, -10, "issue-2499"), width * 2)
        {
            Layout = new FrameLayoutDescriptor(width, height, width * 2, format, FrameByteOrder.LittleEndian,
                16, 16, FrameSamplePacking.ByteAligned, color ? ColorFilterArrayPattern.Rggb : ColorFilterArrayPattern.None,
                color ? 64 : 0, maximum, pixels.Length)
        };
    }

    private static byte[] ReferenceMean(CameraFrame[] frames)
    {
        var result = new byte[frames[0].PixelData.Length];
        for (var i = 0; i < result.Length; i += 2)
        {
            var sum = 0;
            foreach (var frame in frames)
                sum += BinaryPrimitives.ReadUInt16LittleEndian(frame.PixelData.Span[i..]);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(i), (ushort)(sum / frames.Length));
        }
        return result;
    }

    private static CaptureLoopSubmission Submission(CameraFrame frame, int index)
    {
        var utc = FixtureUtc.AddSeconds(index * 25);
        var setpoint = new CaptureSetpoint(Exposure, 1, null, -10);
        var request = new CaptureRequest(utc, TimeSpan.FromSeconds(25), CaptureMode.Still, setpoint);
        return new(request, new CaptureResult(frame with { TimestampUtc = utc }, setpoint, TimeSpan.Zero, CaptureMode.Still, false)
        {
            AcquisitionTiming = new CaptureAcquisitionTiming(utc, utc + Exposure, utc + Exposure)
        }, utc, TimeSpan.FromSeconds(25), TimeSpan.Zero);
    }

    // W3M metadata only. Exact cardinality includes the incoming row. Never run a
    // lane or startup recovery against the synthetic history (no historical objects).
    private static void SeedHistory(SqliteConnection seed, string root, CameraModuleConfig config,
        CameraFrame frame, string checksum, int size, bool sparse, List<ReconstructionDescriptor> history)
    {
        using var transaction = seed.BeginTransaction();
        using var command = seed.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO raw_capture_sequences VALUES ($agent, $last);
            """;
        command.Parameters.AddWithValue("$agent", config.AgentId);
        command.Parameters.AddWithValue("$last", size - 1);
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT INTO raw_capture_assignments VALUES ($capture, $artifact, $agent, $sequence);
            INSERT INTO raw_captures (capture_id, raw_artifact_id, agent_id, capture_sequence,
                descriptor_sha256, manifest_sha256, payload_sha256, payload_length,
                payload_relative_path, sidecar_relative_path, manifest_json, exposure_started_unix_ms,
                durable_ingress_unix_ms, committed_unix_ms, state, retention_hold)
            VALUES ($capture, $artifact, $agent, $sequence, $descriptor, $digest, $sha, $length,
                $path, $sidecar, $manifest, $started, $utc, $utc, 'committed', 0);
            """;
        for (var sequence = 1; sequence < size; sequence++)
        {
            var submission = Submission(frame, sequence - size);
            var (captureId, artifactId) = RawCaptureDescriptorFactory.CreateStableIds(config, submission);
            var descriptor = RawCaptureDescriptorFactory.Create(config, submission,
                new RawCaptureIdentity(config.AgentId!, sequence, captureId, artifactId), checksum, FixtureUtc);
            if (sparse && (size - sequence) % 4 != 0)
                descriptor = descriptor with { Controls = descriptor.Controls with { EffectiveGain = 2 } };
            var paths = RawIngressFileStore.GetPaths(root, artifactId);
            var manifest = new ArtifactManifestV2(ArtifactManifestV2.CurrentSchemaVersion, descriptor, paths.PayloadRelativePath);
            Assert.IsTrue(manifest.Validate().IsValid);
            var json = CaptureContractJson.Serialize(manifest);
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$agent", config.AgentId);
            command.Parameters.AddWithValue("$sha", checksum);
            command.Parameters.AddWithValue("$length", frame.PixelData.Length);
            command.Parameters.AddWithValue("$utc", FixtureUtc.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$capture", captureId.ToString("N"));
            command.Parameters.AddWithValue("$artifact", artifactId.ToString("N"));
            command.Parameters.AddWithValue("$sequence", sequence);
            command.Parameters.AddWithValue("$descriptor", CaptureContractJson.ComputeDescriptorSha256(descriptor));
            command.Parameters.AddWithValue("$digest", CaptureContractJson.ComputeManifestSha256(json));
            command.Parameters.AddWithValue("$path", paths.PayloadRelativePath);
            command.Parameters.AddWithValue("$sidecar", paths.SidecarRelativePath);
            command.Parameters.AddWithValue("$manifest", json);
            command.Parameters.AddWithValue("$started", descriptor.Timing.ExposureStartedUtc.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
            if (sequence >= size - WindowSize) history.Add(descriptor);
        }
        transaction.Commit();
    }

    private static void VerifyFrozen(SqliteConnection journal, ReconstructionDescriptor current,
        ReconstructionDescriptor[] expected)
    {
        using var command = journal.CreateCommand();
        command.CommandText = """
            SELECT i.window_position, i.artifact_id, i.descriptor_sha256, i.payload_sha256
            FROM processing_execution_inputs i JOIN processing_executions e USING(execution_id)
            WHERE e.execution_class = 'Live' AND e.capture_id = $capture AND i.node_id = 'rolling'
              AND i.selected_flag = 1 ORDER BY i.input_ordinal;
            """;
        command.Parameters.AddWithValue("$capture", current.Capture.CaptureId.ToString("N"));
        using var reader = command.ExecuteReader();
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.IsTrue(reader.Read());
            Assert.AreEqual(i - expected.Length + 1, reader.GetInt32(0));
            Assert.AreEqual(expected[i].Artifact.ArtifactId, Guid.Parse(reader.GetString(1)));
            Assert.AreEqual(CaptureContractJson.ComputeDescriptorSha256(expected[i]), reader.GetString(2));
            Assert.AreEqual(expected[i].Artifact.ChecksumSha256, reader.GetString(3));
        }
        Assert.IsFalse(reader.Read());
    }

    private static async Task<object> CheckOutputAsync(ServiceProvider provider, DurableProcessingOutput output,
        ReconstructionDescriptor[] sources, ReadOnlyMemory<byte> expected)
    {
        var ids = sources.Select(source => source.Artifact.ArtifactId).ToArray();
        CollectionAssert.AreEqual(ids, output.Artifact.SourceArtifactIds.ToArray());
        Assert.AreEqual(FrameArtifactRole.Combined, output.Artifact.Role);
        Assert.AreEqual(BuiltInProcessingRecipes.RollingMean, output.Artifact.Recipe.Name);
        Assert.AreEqual(Linear16ArithmeticMean.AlgorithmVersion, output.Algorithms.Single().Version);
        Assert.AreEqual(Exposure * ids.Length, output.TotalIntegration);
        Assert.AreEqual(sources[^1].Capture, output.Capture);
        Assert.AreEqual(ProcessingIdentity.CreateRecipeIdentity(output.Artifact.Recipe).IdentitySha256, output.RecipeIdentitySha256);
        Assert.AreEqual(ProcessingIdentity.CreateOutputIdentity(FrameArtifactRole.Combined, "rolling-mean",
            output.RecipeIdentitySha256, ids), output.OutputIdentitySha256);
        Assert.AreEqual(ProcessingIdentity.CreateArtifactId(output.OutputIdentitySha256), output.ArtifactId);
        var storage = provider.GetRequiredService<SiloArtifactStorage>();
        var pixels = await storage.ReadMemberAsync(output.ArtifactId, output.OutputIdentitySha256, expected.Length,
            output.Artifact.ChecksumSha256, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(pixels);
        Assert.IsTrue(expected.Span.SequenceEqual(pixels));
        var manifest = await storage.ReadMemberAsync(output.ArtifactId, SiloArtifactStorage.ProductEvidenceRevision,
            output.EvidenceJson.Length, SiloHash.Sha256(output.EvidenceJson), CancellationToken.None).ConfigureAwait(false);
        CollectionAssert.AreEqual(output.EvidenceJson, manifest);
        return new
        {
            output.ArtifactId, output.OutputIdentitySha256, output.RecipeIdentitySha256, output.Artifact.ChecksumSha256,
            manifestSha256 = SiloHash.Sha256(output.EvidenceJson)
        };
    }
}
