using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

/// <summary>
/// The Silo layout through the installer itself (#1966 review: Fable 2 and Sol F2), on a real temporary product root with a
/// scripted Docker CLI. A plan, fresh or of a completed instance, changes nothing and starts no container; an install
/// persists the first-boot pause and proves it from the database before CameraAgent first starts, and never starts
/// CameraAgent when it cannot; an installed instance's layout and inputs are never changed in place.
/// </summary>
public sealed partial class InstallerFlowTests
{
    [TestMethod]
    public void RegisteredStackDirectGzipBoundStopsSynchronousReadsAtLimit()
    {
        using var source = new MemoryStream([1, 2, 3, 4]);
        using var bounded = new DockerClient.BoundedReadStream(source, 3);
        var buffer = new byte[4];
        Assert.AreEqual(1, bounded.ReadByte());
        Assert.AreEqual(2, bounded.Read(buffer, 0, buffer.Length));
        Assert.ThrowsExactly<EndOfStreamException>(() => bounded.ReadByte());
        Assert.AreEqual(3L, source.Position);
    }

    [TestMethod]
    public async Task RegisteredStackDirectGzipBoundStopsAsynchronousReadsAtLimit()
    {
        using var source = new MemoryStream([1, 2, 3, 4]);
        using var bounded = new DockerClient.BoundedReadStream(source, 3);
        var buffer = new byte[4];
        Assert.AreEqual(1, await bounded.ReadAsync(buffer.AsMemory(0, 1)));
        Assert.AreEqual(2, await bounded.ReadAsync(buffer));
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => bounded.ReadAsync(buffer).AsTask());
        Assert.AreEqual(3L, source.Position);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(TarEntryFormat.Ustar, 0)]
    [DataRow(TarEntryFormat.Ustar, 1)]
    [DataRow(TarEntryFormat.Pax, 0)]
    [DataRow(TarEntryFormat.Pax, 1)]
    [DataRow(TarEntryFormat.Gnu, 0)]
    [DataRow(TarEntryFormat.Gnu, 1)]
    public async Task RegisteredStackDirectGzipProbeCountsPaddingAndExtendedHeaders(TarEntryFormat format, int over)
    {
        var (bytes, hex, configEnd) = GzipProbeArchive(format);
        var workspace = Directory.CreateTempSubdirectory("hvo-probe-");
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            var path = Path.Combine(workspace.FullName, "camera.tar.gz");
            await File.WriteAllBytesAsync(path, bytes);
            var root = Path.Combine(workspace.FullName, "product");
            var instanceId = Guid.NewGuid();
            var id = $"sha256:{hex}";
            var request = SiloRequest(root, RequireCatalogBundle(), instanceId) with
            {
                ImageReference = id,
                ImageArchive = path,
                ImageArchiveSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                StackPreset = "centered-registered-stack",
                Json = true
            };
            using var runner = new SiloInstallerRunner(id, root, instanceId, uncachedDigest: id);
            var docker = new DockerClient(runner) { DirectArchiveProbeLimit = configEnd - over };
            var services = ProgramServices.Production with
            {
                Parse = _ => new InstallDeploymentCommand(request),
                Install = async (install, token) =>
                {
                    await docker.PrepareDirectStackImageAsync(install, token);
                    throw new AssertFailedException("The incompatible image was accepted.");
                },
                Wizard = null
            };
            Console.SetError(error);
            var exit = await Program.RunAsync(["cameraagent", "install"], services, CancellationToken.None);
            Assert.AreEqual(3, exit, error.ToString());
            using var report = JsonDocument.Parse(error.ToString());
            Assert.AreEqual("refused", report.RootElement.GetProperty("errorCode").GetString());
            StringAssert.Contains(error.ToString(), "centered-registered-stack", StringComparison.Ordinal);
            if (over == 0) Assert.IsEmpty(runner.Mutations);
            else
            {
                // The probe is inconclusive. Docker's ordinary post-load label check must still refuse and clean up.
                Assert.HasCount(2, runner.Mutations);
                StringAssert.StartsWith(runner.Mutations[0], "image load ", StringComparison.Ordinal);
                Assert.AreEqual($"image rm --no-prune {id}", runner.Mutations[1]);
                Assert.IsEmpty(runner.Held);
            }
        }
        finally
        {
            Console.SetError(originalError);
            DeleteRoot(workspace.FullName);
        }
    }

    private static (byte[] Bytes, string Hex, long ConfigEnd) GzipProbeArchive(TarEntryFormat format)
    {
        var config = """{"architecture":"amd64","os":"linux","config":{"Labels":{}}}"""u8.ToArray();
        var hex = Convert.ToHexStringLower(SHA256.HashData(config));
        using var tar = new MemoryStream();
        long configEnd;
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            // One payload byte costs a full block. PAX and GNU also emit metadata hidden by GetNextEntryAsync.
            TarEntry prefix = format switch
            {
                TarEntryFormat.Pax => new PaxTarEntry(TarEntryType.RegularFile, new string('p', 150)),
                TarEntryFormat.Gnu => new GnuTarEntry(TarEntryType.RegularFile, new string('g', 150)),
                _ => new UstarTarEntry(TarEntryType.RegularFile, "prefix")
            };
            using var data = new MemoryStream([1]);
            prefix.DataStream = data;
            writer.WriteEntry(prefix);
            Assert.IsTrue(format == TarEntryFormat.Ustar ? tar.Position == 1024 : tar.Position > 1024);
            // The last byte needed for a conclusive probe precedes the config's padding and the manifest.
            configEnd = tar.Position + 512 + config.Length;
            using var payload = new MemoryStream(config);
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, $"{hex}.json") { DataStream = payload });
            using var manifest = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { Config = $"{hex}.json", RepoTags = Array.Empty<string>(), Layers = Array.Empty<string>() }
            }));
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "manifest.json") { DataStream = manifest });
        }
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(tar.GetBuffer(), 0, (int)tar.Length);
        return (compressed.ToArray(), hex, configEnd);
    }

    [TestMethod]
    [DataRow(TarEntryFormat.Ustar)]
    [DataRow(TarEntryFormat.Pax)]
    [DataRow(TarEntryFormat.Gnu)]
    public async Task RegisteredStackDirectGzipProbeStopsInsidePaddingOrMetadata(TarEntryFormat format)
    {
        var (bytes, hex, _) = GzipProbeArchive(format);
        using var archive = new MemoryStream(bytes);
        var runner = new ScriptedDocker((_, _) => null);
        // The 514th byte is padding in USTAR and part of the extended header data in PAX and GNU.
        var docker = new DockerClient(runner) { DirectArchiveProbeLimit = 514 };
        await docker.CheckDirectArchiveConfigAsync(archive, hex, CancellationToken.None);
        Assert.IsEmpty(runner.Calls);
    }

    [TestMethod]
    public async Task RegisteredStackDirectGzipProbePropagatesCancellationDuringDecompression()
    {
        var (bytes, hex, _) = GzipProbeArchive(TarEntryFormat.Pax);
        using var cancellation = new CancellationTokenSource();
        using var archive = new CancelDuringGzipRead(bytes, cancellation);
        var runner = new ScriptedDocker((_, _) => null);
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new DockerClient(runner).CheckDirectArchiveConfigAsync(archive, hex, cancellation.Token));
        Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        Assert.IsEmpty(runner.Calls);
    }

    private sealed class CancelDuringGzipRead(byte[] bytes, CancellationTokenSource source) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (Position > 2) await source.CancelAsync(); // Past the magic check, inside gzip.
            return read;
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task RegisteredStackDirectArchiveRefusesExactUnsupportedConfigWithoutLoading()
    {
        var bundle = RequireCatalogBundle();
        using var release = ReleaseFixture.Create();
        var platform = $"linux/{ReleaseAcquirer.HostImageArchitecture()}";
        var imageId = release.ConfigDigest(platform);
        var archive = release.ArchivePath(platform);
        var instanceId = Guid.NewGuid();
        var root = Path.Combine(release.Folder, "product");
        var request = SiloRequest(root, bundle, instanceId) with
        {
            ImageReference = imageId,
            ImageArchive = archive,
            ImageArchiveSha256 = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archive))),
            StackPreset = "centered-registered-stack"
        };
        using var runner = new SiloInstallerRunner(imageId, root, instanceId, uncachedDigest: imageId);

        var error = await Assert.ThrowsExactlyAsync<InstallerException>(() => CameraAgentInstaller.InstallAsync(
            request, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, CancellationToken.None,
            portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment()));

        Assert.IsTrue(error.IsRefusal, error.Message);
        StringAssert.Contains(error.Message, "centered-registered-stack", StringComparison.Ordinal);
        Assert.IsEmpty(runner.Mutations);
        Assert.IsFalse(Directory.Exists(runner.Paths.InstanceRoot));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, false, "exact")]
    [DataRow(false, true, "exact")]
    [DataRow(true, false, "exact")]
    [DataRow(true, true, "exact")]
    [DataRow(false, false, "post-load")]
    [DataRow(false, true, "post-load")]
    [DataRow(true, false, "post-load")]
    [DataRow(true, true, "post-load")]
    [DataRow(true, false, "tagged")]
    [DataRow(true, false, "collision")]
    public Task RegisteredStackDirectArchiveProtectsPreexistingSibling(bool gzip, bool siblingFirst, string scenario)
        => CheckDirectArchiveAsync(gzip, siblingFirst, scenario, json: true, cancel: false);

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public Task RegisteredStackDirectArchivePreservesUntaggedParent(bool json, bool cancel)
        => CheckDirectArchiveAsync(gzip: true, siblingFirst: false, "parent", json, cancel);

    private static async Task CheckDirectArchiveAsync(bool gzip, bool siblingFirst, string scenario, bool json, bool cancel)
    {
        var bundle = RequireCatalogBundle();
        var workspace = Directory.CreateTempSubdirectory("hvo-stack-");
        var root = Path.Combine(workspace.FullName, "product");
        var instanceId = Guid.NewGuid();
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            var archive = Path.Combine(workspace.FullName, gzip ? "camera.tgz" : "camera.tar");
            var images = new DirectArchiveImages(archive, gzip, siblingFirst, scenario);
            using var cancellation = new CancellationTokenSource();
            using var runner = new SiloInstallerRunner(images.RequestedId, root, instanceId,
                cancelDuringImport: cancel ? cancellation : null)
            { ArchiveImages = images };
            var before = images.Answer(["image", "ls"]).StandardOutput;
            var request = SiloRequest(root, bundle, instanceId) with
            {
                ImageReference = images.RequestedId,
                ImageArchive = archive,
                ImageArchiveSha256 = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archive))),
                StackPreset = "centered-registered-stack",
                Json = json
            };
            var services = ProgramServices.Production with
            {
                Parse = _ => new InstallDeploymentCommand(request),
                Install = (install, token) => CameraAgentInstaller.InstallAsync(
                    install, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, token,
                    portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment()),
                Wizard = null
            };
            Console.SetError(error);
            var exit = await Program.RunAsync(["cameraagent", "install"], services, cancellation.Token);
            var diagnostic = error.ToString();
            var early = scenario == "exact";
            var expectedExit = scenario switch { "parent" => cancel ? 130 : 3, "exact" => 3, _ => 1 };
            Assert.AreEqual(expectedExit, exit, diagnostic);
            if (json)
            {
                using var report = JsonDocument.Parse(diagnostic);
                Assert.AreEqual(exit switch { 3 => "refused", 130 => "canceled", _ => "installation-failed" },
                    report.RootElement.GetProperty("errorCode").GetString());
            }
            Assert.IsFalse(Directory.Exists(runner.Paths.InstanceRoot));
            Assert.IsFalse(File.Exists(runner.Paths.StatePath));

            async Task<string?> InspectAsync(string name)
            {
                var result = await runner.RunAsync("docker", ["image", "inspect", name], CancellationToken.None);
                if (result.ExitCode != 0) return null;
                using var inspect = JsonDocument.Parse(result.StandardOutput);
                return inspect.RootElement[0].GetProperty("Id").GetString();
            }

            if (scenario == "parent")
            {
                if (!cancel) StringAssert.Contains(diagnostic, "first-boot pause contract", StringComparison.Ordinal);
                Assert.HasCount(2, runner.Mutations);
                StringAssert.StartsWith(runner.Mutations[0], "image load ", StringComparison.Ordinal);
                Assert.AreEqual($"image rm --no-prune {(cancel ? images.RequestedId : "camera:new")}", runner.Mutations[1]);
                Assert.IsTrue(runner.Calls.FindLastIndex(args => args is ["image", "ls", ..]) >
                    runner.Calls.FindLastIndex(args => args is ["image", "rm", ..]));
                Assert.AreEqual(before, images.Answer(["image", "ls"]).StandardOutput);
                Assert.IsNotNull(images.ParentId);
                Assert.AreEqual(images.ParentId, await InspectAsync(images.ParentId));
                Assert.IsNull(await InspectAsync(images.RequestedId));
                Assert.IsNull(await InspectAsync("camera:new"));
                return;
            }

            StringAssert.Contains(diagnostic, early ? "centered-registered-stack" : "docker image ls --all --digests", StringComparison.Ordinal);
            Assert.AreEqual(images.SiblingId, await InspectAsync(DirectArchiveImages.DigestReference), "Lost the original repository digest.");
            Assert.AreEqual(images.SiblingId, await InspectAsync(images.SiblingId));
            if (early)
            {
                Assert.IsEmpty(runner.Mutations);
                Assert.IsNull(await InspectAsync("camera:extra"));
            }
            else
            {
                StringAssert.StartsWith(runner.Mutations[0], "image load ", StringComparison.Ordinal);
                if (scenario == "collision")
                {
                    // The load rebound a preexisting name. Never remove that name during cleanup.
                    Assert.HasCount(1, runner.Mutations);
                    Assert.AreEqual(images.RequestedId, await InspectAsync("camera:stable"));
                    return;
                }
                StringAssert.Contains(diagnostic, "protect a preexisting Docker image", StringComparison.Ordinal);
                Assert.HasCount(2, runner.Mutations);
                Assert.AreEqual("image rm --no-prune camera:new", runner.Mutations[1]);
                Assert.IsTrue(runner.Calls.FindLastIndex(args => args is ["image", "ls", ..]) >
                    runner.Calls.FindLastIndex(args => args is ["image", "rm", ..]), "Docker was not checked after cleanup.");
                Assert.AreEqual(images.SiblingId, await InspectAsync("camera:extra"));
                if (scenario == "tagged") Assert.AreEqual(images.SiblingId, await InspectAsync("camera:stable"));
            }
            Assert.IsNull(await InspectAsync(images.RequestedId));
            Assert.IsNull(await InspectAsync("camera:new"));
        }
        finally
        {
            Console.SetError(originalError);
            DeleteRoot(workspace.FullName);
        }
    }

    // The classic store can drop a repository digest and its image when the last tag is removed (Engine 26.1.5).
    private sealed class DirectArchiveImages
    {
        private static readonly string Digest = $"sha256:{new string('d', 64)}";
        public static readonly string DigestReference = $"camera@{Digest}";
        private readonly Dictionary<string, string> tags = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> loaded = new(StringComparer.Ordinal);
        private bool digestHeld = true;
        private bool parentHeld;
        private readonly Dictionary<string, string> requestedLabels = new(StringComparer.Ordinal);
        public string? ParentId { get; }
        public string RequestedId { get; }
        public string SiblingId { get; }

        public DirectArchiveImages(string path, bool gzip, bool siblingFirst, string scenario)
        {
            static byte[] Config(Dictionary<string, string> labels) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                architecture = "amd64",
                os = "linux",
                config = new { Labels = labels },
                rootfs = new { type = "layers", diff_ids = Array.Empty<string>() }
            });
            requestedLabels["name"] = "requested";
            if (scenario == "parent") requestedLabels[CameraConfiguration.StackLabel] = "centered-registered-stack";
            var requested = Config(requestedLabels);
            var sibling = Config(new() { ["name"] = "sibling" });
            RequestedId = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(requested))}";
            SiblingId = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(sibling))}";
            if (scenario is "tagged" or "collision") tags["camera:stable"] = SiblingId;

            using var file = File.Create(path);
            using var compressed = gzip ? new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true) : null;
            using var tar = new TarWriter((Stream?)compressed ?? file, TarEntryFormat.Ustar);
            var manifest = new JsonArray();
            void Write(string name, byte[] bytes)
            {
                using var data = new MemoryStream(bytes);
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
            void Add(string tag, string id, string configPath, byte[] bytes)
            {
                loaded.Add(tag, id);
                Write(configPath, bytes);
                manifest.Add(new JsonObject { ["Config"] = configPath, ["RepoTags"] = new JsonArray(tag), ["Layers"] = new JsonArray() });
            }
            void AddSibling() => Add("camera:extra", SiblingId, $"{SiblingId[7..]}.json", sibling);
            if (scenario == "parent")
            {
                // Only an untagged parent is held. The child supports the stack but lacks the first-boot label.
                digestHeld = false;
                parentHeld = true;
                var parent = Config(new() { ["name"] = "parent" });
                ParentId = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(parent))}";
                var parentPath = $"{ParentId[7..]}.json";
                Write(parentPath, parent);
                manifest.Add(new JsonObject { ["Config"] = parentPath, ["RepoTags"] = null, ["Layers"] = new JsonArray() });
            }
            if (siblingFirst) AddSibling();
            // A manifest can name a config by a path that does not reveal the image ID to the pre-load probe.
            Add(scenario == "collision" ? "camera:stable" : "camera:new", RequestedId,
                scenario is "exact" or "parent" ? $"{RequestedId[7..]}.json" : "requested.json", requested);
            if (ParentId is not null) manifest[^1]!["Parent"] = ParentId;
            else if (!siblingFirst && scenario != "collision") AddSibling();
            Write("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        }

        public ProcessResult Answer(string[] args)
        {
            if (args is ["image", "load", ..])
            {
                foreach (var (tag, id) in loaded) tags[tag] = id;
                return ScriptedDocker.Ok(string.Join('\n', loaded.Keys.Select(tag => $"Loaded image: {tag}")));
            }
            if (args is ["image", "ls", ..])
            {
                var rows = tags.Select(pair => JsonSerializer.Serialize(new
                {
                    ID = pair.Value,
                    Repository = "camera",
                    Tag = pair.Key["camera:".Length..],
                    Digest = pair.Value == SiblingId ? Digest : "<none>"
                })).ToList();
                if (parentHeld) rows.Add(LifecycleContractTests.FakeRunner.ListingLine(ParentId!, ParentId!));
                if (digestHeld && !tags.ContainsValue(SiblingId))
                    rows.Add(LifecycleContractTests.FakeRunner.ListingLine(SiblingId, DigestReference));
                return ScriptedDocker.Ok(string.Join('\n', rows));
            }
            if (args is ["image", "inspect", var name])
            {
                var id = parentHeld && name == ParentId ? ParentId :
                    digestHeld && (name == DigestReference || name == SiblingId) ? SiblingId :
                    tags.ContainsValue(name) ? name : tags.GetValueOrDefault(name);
                return id is null ? ScriptedDocker.NoSuch("image", name) :
                    ScriptedDocker.Ok(JsonSerializer.Serialize(new[] { new
                    {
                        Id = id, Architecture = "amd64", Os = "linux",
                        Config = new { Labels = id == RequestedId ? requestedLabels : null }
                    } }));
            }
            if (args is ["image", "rm", _] or ["image", "rm", "--no-prune", _])
            {
                // An interrupted load has not reported its tag yet. Docker also accepts the single-tag child by ID.
                var removed = args[^1] == RequestedId ? "camera:new" : args[^1];
                if (!tags.Remove(removed, out var removedId)) return ScriptedDocker.NoSuch("image", removed);
                if (removedId == SiblingId && !tags.ContainsValue(SiblingId)) digestHeld = false;
                if (removedId == RequestedId && !tags.ContainsValue(RequestedId) && args.Length == 3) parentHeld = false;
                return ScriptedDocker.Ok($"Untagged: {removed}");
            }
            throw new AssertFailedException(string.Join(' ', args));
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false, false, "absent", 3)]
    [DataRow(false, true, "absent", 3)]
    [DataRow(true, false, "absent", 3)]
    [DataRow(true, true, "absent", 3)]
    [DataRow(false, false, "present", 3)]
    [DataRow(true, true, "present", 3)]
    [DataRow(false, true, "dangling", 1)]
    [DataRow(false, false, "remove-fails", 1)]
    [DataRow(true, true, "remove-fails", 1)]
    [DataRow(false, true, "still-held", 1)]
    [DataRow(true, false, "listing-fails", 1)]
    [DataRow(false, true, "cancel", 130)]
    [DataRow(true, false, "cancel", 130)]
    public async Task RegisteredStackDirectImportRestoresDockerBeforeRefusal(bool archive, bool json, string scenario, int expectedExit)
    {
        var bundle = RequireCatalogBundle();
        var workspace = Directory.CreateTempSubdirectory("hvo-stack-");
        var root = Path.Combine(workspace.FullName, "product");
        var instanceId = Guid.NewGuid();
        var digest = $"example.test/cameraagent@sha256:{new string('e', 64)}";
        var reference = archive ? SiloCameraAgentImage : digest;
        var path = Path.Combine(workspace.FullName, "camera.tar");
        using var cancellation = new CancellationTokenSource();
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId, uncachedDigest: digest,
            cancelDuringImport: scenario == "cancel" ? cancellation : null)
        { CleanupScenario = scenario };
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            if (scenario == "present") runner.Held.UnionWith([SiloCameraAgentImage, reference]);
            if (scenario == "dangling") runner.Held.Add(SiloCameraAgentImage);
            var before = runner.Held.ToArray();
            byte[] bytes = [1, 2, 3];
            if (archive) await File.WriteAllBytesAsync(path, bytes);
            var request = SiloRequest(root, bundle, instanceId) with
            {
                ImageReference = reference,
                ImageArchive = archive ? path : null,
                ImageArchiveSha256 = archive ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : null,
                StackPreset = "centered-registered-stack",
                Json = json
            };
            var services = ProgramServices.Production with
            {
                Parse = _ => new InstallDeploymentCommand(request),
                Install = (install, token) => CameraAgentInstaller.InstallAsync(
                    install, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, token,
                    portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment()),
                Wizard = null
            };
            Console.SetError(error);
            var exit = await Program.RunAsync(["cameraagent", "install"], services, cancellation.Token);
            var diagnostic = error.ToString();
            Assert.AreEqual(expectedExit, exit, diagnostic);
            Assert.IsFalse(Directory.Exists(runner.Paths.InstanceRoot));
            Assert.IsFalse(File.Exists(runner.Paths.StatePath));
            if (json)
            {
                using var report = JsonDocument.Parse(diagnostic);
                Assert.AreEqual(exit switch { 3 => "refused", 130 => "canceled", _ => "installation-failed" },
                    report.RootElement.GetProperty("errorCode").GetString());
            }
            Assert.AreEqual(!json && exit == 3, diagnostic.Contains("Nothing was changed.", StringComparison.Ordinal));
            if (exit == 1)
                StringAssert.Contains(diagnostic, "remov", StringComparison.OrdinalIgnoreCase);
            else
                CollectionAssert.AreEquivalent(before, runner.Held.ToArray());
            if (scenario == "dangling")
            {
                CollectionAssert.Contains(runner.Held.ToArray(), SiloCameraAgentImage);
                Assert.AreEqual($"image pull {digest}", runner.Mutations.Single());
            }
            else if (scenario == "present") Assert.IsEmpty(runner.Mutations);
            else
            {
                StringAssert.StartsWith(runner.Mutations[0], archive ? "image load " : "image pull ", StringComparison.Ordinal);
                Assert.AreEqual($"image rm --no-prune {reference}", runner.Mutations[1]);
            }
        }
        finally
        {
            Console.SetError(originalError);
            DeleteRoot(workspace.FullName);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task RegisteredStackSiloInstallRefusesMissingCapabilityBeforeClaimAndAllowsCorrectedRetry(bool dryRun, bool needsPull)
    {
        var bundle = RequireCatalogBundle();
        var workspace = Directory.CreateTempSubdirectory("hvo-stack-");
        var root = Path.Combine(workspace.FullName, "product");
        var instanceId = Guid.NewGuid();
        var request = SiloRequest(root, bundle, instanceId);
        var digest = needsPull ? $"example.test/cameraagent@sha256:{new string('e', 64)}" : null;
        if (digest is not null) request = request with { ImageReference = digest };
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId, uncachedDigest: digest);
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, runner.CameraAgent);
        try
        {
            Task<InstallationResult> Install(InstallRequest install) => CameraAgentInstaller.InstallAsync(
                install, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, CancellationToken.None,
                portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment());

            const string preset = "centered-registered-stack";
            var error = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                Install(request with { StackPreset = preset, DryRun = dryRun }));
            StringAssert.Contains(error.Message, preset, StringComparison.Ordinal);
            Assert.IsFalse(File.Exists(runner.Paths.StatePath), "The incompatible preset claimed the instance UUID.");
            Assert.IsFalse(Directory.Exists(runner.Paths.InstanceRoot));
            Assert.IsTrue(error.IsRefusal);
            if (needsPull && !dryRun)
                CollectionAssert.AreEqual(new[] { $"image pull {digest}", $"image rm --no-prune {digest}" }, runner.Mutations);
            else
                Assert.IsEmpty(runner.Mutations);
            Assert.AreEqual(InstallationOutcome.Installed, (await Install(request)).Outcome);
        }
        finally
        {
            SiloCommands.ClientFactory = originalClient;
            DeleteRoot(workspace.FullName);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public void SiloRootCredentials_KeepCertificateParentsOwnerOnly()
    {
        var root = Directory.CreateTempSubdirectory("hvo-silo-credentials-");
        try
        {
            var certificates = Path.Combine(root.FullName, "certs");
            Directory.CreateDirectory(certificates);
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(certificates, ownerOnly | UnixFileMode.GroupWrite);

            SiloInstallation.EnsureRootCredential(root.FullName);

            Assert.AreEqual(ownerOnly, File.GetUnixFileMode(certificates));
            Assert.AreEqual(ownerOnly, File.GetUnixFileMode(Path.Combine(certificates, "CAs")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("amd64", false)]
    [DataRow("arm64", true)]
    public async Task OfflineSiloInstall_RefusesMissingNativeImageBeforeMutation(string architecture, bool foreignIndexCached)
    {
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var productRoot = Path.Combine(root, "product");
        var bundle = Path.Combine(root, "unused-catalog-bundle");
        var instanceId = Guid.NewGuid();
        var request = SiloRequest(productRoot, bundle, instanceId) with { NoDownload = true, Json = true };
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, productRoot, instanceId, daemonArchitecture: architecture)
        {
            CachedSiloImage = foreignIndexCached ? (SiloHarness.Amd64, SiloImagePin.IndexDigest) : null
        };
        var services = ProgramServices.Production with
        {
            Parse = _ => new InstallDeploymentCommand(request),
            Install = (install, token) => CameraAgentInstaller.InstallAsync(
                install, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, token,
                portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment()),
            Wizard = null
        };
        var originalError = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            // Host preflight measures the directory. An empty directory would fail catalog admission.
            Directory.CreateDirectory(bundle);
            var exit = await Program.RunAsync(["cameraagent", "install", "--no-download", "--json"], services, CancellationToken.None);

            Assert.AreEqual(3, exit, error.ToString());
            using var report = JsonDocument.Parse(error.ToString());
            Assert.AreEqual("refused", report.RootElement.GetProperty("errorCode").GetString());
            var message = report.RootElement.GetProperty("message").GetString()!;
            StringAssert.Contains(message, $"'docker pull --platform linux/{architecture} " +
                "docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329'", StringComparison.Ordinal);
            StringAssert.Contains(message, "--silo-image-archive /path/to/silo.tar", StringComparison.Ordinal);
            StringAssert.Contains(message, "Nothing was changed.", StringComparison.Ordinal);
            Assert.IsTrue(runner.Calls.Any(call => call is ["image", "inspect", "--platform", var platform, SiloImagePin.IndexDigest]
                && platform == $"linux/{architecture}"));

            error.GetStringBuilder().Clear();
            var textServices = services with { Parse = _ => new InstallDeploymentCommand(request with { Json = false }) };
            var textExit = await Program.RunAsync(["cameraagent", "install", "--no-download"], textServices, CancellationToken.None);
            Assert.AreEqual(3, textExit, error.ToString());
            StringAssert.EndsWith(error.ToString(), $"Installation refused: {message}{Environment.NewLine}", StringComparison.Ordinal);
            Assert.IsEmpty(runner.Mutations);
            Assert.IsFalse(Directory.Exists(productRoot));
        }
        finally
        {
            Console.SetError(originalError);
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OfflineSiloInstall_UsesPreloadedOrVerifiedStagedImageWithoutPulling(bool stageArchive)
    {
        var bundle = RequireCatalogBundle();
        var workspace = Directory.CreateTempSubdirectory("hvo-offline-silo-");
        var root = Path.Combine(workspace.FullName, "product");
        var instanceId = Guid.NewGuid();
        var request = SiloRequest(root, bundle, instanceId) with { NoDownload = true };
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId);
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, runner.CameraAgent);
        try
        {
            Func<string, SiloImagePin.PlatformImage, CancellationToken, Task<SiloImageSnapshot>>? stage = null;
            string? archiveHash = null;
            if (stageArchive)
            {
                var archive = SiloImageArchiveTests.Build();
                var path = Path.Combine(workspace.FullName, "silo-amd64.tar");
                SiloImageArchiveTests.WriteTar(path, archive.Entries);
                archiveHash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));
                request = request with { SiloImageArchive = path };
                runner.CachedSiloImage = null;
                stage = (suppliedPath, platform, token) =>
                {
                    Assert.AreEqual(path, suppliedPath);
                    Assert.AreEqual(SiloHarness.Amd64, platform);
                    // Use the real snapshot verifier with the fixture's digests in place of the upstream image bytes.
                    return SiloImageSnapshot.CreateAsync(suppliedPath, archive.Platform, token);
                };
            }

            var installed = await CameraAgentInstaller.InstallAsync(
                request, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, CancellationToken.None,
                portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment(),
                stageSiloImage: stage);

            Assert.AreEqual(InstallationOutcome.Installed, installed.Outcome);
            Assert.AreEqual(archiveHash, runner.LoadedSiloArchiveSha256);
            Assert.IsFalse(runner.Calls.Any(call => call is ["image", "pull", ..]));
        }
        finally
        {
            SiloCommands.ClientFactory = originalClient;
            DeleteRoot(workspace.FullName);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloInstall_PlansWithoutChange_ProvesThePauseBeforeCameraAgentStarts_AndPlansItsReRunReadOnly()
    {
        var bundle = RequireCatalogBundle();
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        var request = SiloRequest(root, bundle, instanceId);
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId);
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, runner.CameraAgent);
        try
        {
            Task<InstallationResult> Install(InstallRequest install) => CameraAgentInstaller.InstallAsync(
                install, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, CancellationToken.None,
                portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment());

            // A fresh plan names what the run creates beside CameraAgent, and changes nothing anywhere.
            var plan = await Install(request with { DryRun = true });
            Assert.AreEqual(InstallationOutcome.Planned, plan.Outcome);
            Assert.AreEqual(SiloRuntimeProfile.ComposeTemplateVersion, plan.ComposeTemplateVersion);
            var paths = runner.Paths;
            AssertPlanned(plan.Plan!, "folder", SiloRuntimeProfile.DataRoot(paths), DeploymentPlanAction.Create);
            AssertPlanned(plan.Plan!, "network", SiloRuntimeProfile.NetworkNameFor(instanceId), DeploymentPlanAction.Create);
            AssertPlanned(plan.Plan!, "container", SiloRuntimeProfile.ContainerNameFor(instanceId), DeploymentPlanAction.Create);
            AssertPlanned(plan.Plan!, "silo-store", SiloRuntimeProfile.BucketFor(instanceId), DeploymentPlanAction.Create);
            AssertPlanned(plan.Plan!, "first-boot-pause", "capture admission", DeploymentPlanAction.Create);
            Assert.IsEmpty(runner.Mutations, "A plan changes nothing on the daemon: " + string.Join("; ", runner.Mutations));
            Assert.IsFalse(Directory.Exists(paths.InstanceRoot), "A plan creates nothing on disk.");

            // The install binds the store, persists the pause and proves it, and only then starts CameraAgent.
            var installed = await Install(request);
            Assert.AreEqual(InstallationOutcome.Installed, installed.Outcome);
            var siloUp = runner.Events.IndexOf("silo-up");
            var seeded = runner.Events.IndexOf("first-boot-init");
            var started = runner.Events.IndexOf("cameraagent-up");
            Assert.IsTrue(siloUp >= 0 && seeded > siloUp && started > seeded, "Order: " + string.Join(", ", runner.Events));
            Assert.IsTrue(runner.CameraAgentAbsentAtSeed, "The pause is seeded while the CameraAgent service container does not exist.");
            Assert.IsTrue(runner.PauseInForceAtFirstStart, "The persisted pause is durable and in force before CameraAgent first starts.");
            var manifest = await CameraAgentLifecycleManager.ReadManifestAsync(paths.ManifestPath, CancellationToken.None, allowSiloLayout: true);
            Assert.IsNotNull(manifest.Silo);
            Assert.AreEqual(SiloRuntimeProfile.ComponentSchemaVersion, manifest.ComponentSchemaVersion);
            Assert.AreEqual(runner.FirstBootPauseId, manifest.Silo.FirstBootPauseId);
            Assert.AreEqual(SiloRuntimeProfile.BucketFor(instanceId), manifest.Silo.Bucket);

            // A completed instance's plan reports what the run verifies; it starts no probe or other container.
            var calls = runner.Calls.Count;
            var mutations = runner.Mutations.Count;
            var replan = await Install(request with { DryRun = true });
            Assert.AreEqual(InstallationOutcome.Planned, replan.Outcome);
            Assert.IsFalse(replan.Plan!.HasChanges);
            AssertPlanned(replan.Plan, "container", SiloRuntimeProfile.ContainerNameFor(instanceId), DeploymentPlanAction.Unchanged);
            AssertPlanned(replan.Plan, "silo-store", manifest.Silo.Bucket, DeploymentPlanAction.Unchanged);
            Assert.AreEqual(mutations, runner.Mutations.Count, "The plan changed nothing: " + string.Join("; ", runner.Mutations.Skip(mutations)));
            Assert.IsFalse(runner.Calls.Skip(calls).Any(static call => call is ["run", ..] or ["exec", ..]),
                "The plan ran no container: " + string.Join("; ", runner.Calls.Skip(calls).Select(static call => string.Join(' ', call))));

            // Other inputs, planned or run, and the other layout are refused before anything changes.
            foreach (var dryRun in new[] { true, false })
            {
                var other = await Assert.ThrowsAsync<InstallerException>(() => Install(request with { FriendlyName = "Renamed Camera", DryRun = dryRun }));
                Assert.IsTrue(other.IsRefusal, other.Message);
                StringAssert.Contains(other.Message, "never changes or upgrades it in place", StringComparison.Ordinal);
            }
            var layout = await Assert.ThrowsAsync<InstallerException>(() => Install(request with { StorageLayout = CameraAgentStorageLayout.Filesystem }));
            Assert.IsTrue(layout.IsRefusal, layout.Message);
            StringAssert.Contains(layout.Message, "storage layout is never changed in place", StringComparison.Ordinal);
            Assert.AreEqual(mutations, runner.Mutations.Count, "No refusal changed anything.");
        }
        finally
        {
            SiloCommands.ClientFactory = originalClient;
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("not-persisted")]
    [DataRow("not-in-force")]
    public async Task SiloInstall_NeverStartsCameraAgentWhenThePersistedPauseCannotBeProven(string seeded)
    {
        var bundle = RequireCatalogBundle();
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId) { Seed = seeded };
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, runner.CameraAgent);
        try
        {
            var failure = await Assert.ThrowsAsync<InstallerException>(() => CameraAgentInstaller.InstallAsync(
                SiloRequest(root, bundle, instanceId), runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid,
                CancellationToken.None, portAvailabilityProbe: new RecordingPortProbe().Probe,
                hostEnvironment: new FakeHostEnvironment()));

            StringAssert.Contains(failure.Message, "first-boot pause", StringComparison.Ordinal);
            CollectionAssert.Contains(runner.Events, "first-boot-init");
            CollectionAssert.DoesNotContain(runner.Events, "cameraagent-up", "CameraAgent never starts without a proven pause.");
        }
        finally
        {
            SiloCommands.ClientFactory = originalClient;
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// #1966 round 2 (Sol F1): an install interrupted after CameraAgent started, and run again with the same inputs, keeps
    /// the setting files the running process loaded. Docker keeps a container whose Compose model is unchanged, so a
    /// rewritten bucket or binding file would leave verification refusing a CameraAgent that was never restarted.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task SiloInstall_ResumedAfterCameraAgentStarted_KeepsTheSettingsTheRunningProcessLoaded()
    {
        var bundle = RequireCatalogBundle();
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        var request = SiloRequest(root, bundle, instanceId);
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId);
        runner.CameraAgent.FailReads = 1;
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, runner.CameraAgent);
        try
        {
            Task<InstallationResult> Install() => CameraAgentInstaller.InstallAsync(
                request, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid, CancellationToken.None,
                portAvailabilityProbe: new RecordingPortProbe().Probe, hostEnvironment: new FakeHostEnvironment());
            _ = await Assert.ThrowsAsync<InstallerException>(Install);
            Assert.IsTrue(runner.CameraAgentStarts > 0, "The interruption came after CameraAgent started.");
            var secrets = Path.Combine(runner.Paths.ConfigRoot, "secrets");
            string[] loaded = [.. SiloRuntimeProfile.BindingSettings(
                    (await CameraAgentLifecycleManager.ReadManifestAsync(runner.Paths.ManifestPath, CancellationToken.None, allowSiloLayout: true)).Silo!)
                .Keys.Append(SiloRuntimeProfile.EndpointSetting)];
            var changed = loaded.ToDictionary(setting => setting, setting => NativeLinux.GetChangeTimeUtc(Path.Combine(secrets, setting)));
            var starts = runner.CameraAgentStarts;

            var resumed = await Install();

            Assert.AreEqual(InstallationOutcome.Installed, resumed.Outcome);
            Assert.AreEqual(starts, runner.CameraAgentStarts, "The same inputs render the same model, so Docker kept CameraAgent running.");
            foreach (var setting in loaded)
                Assert.AreEqual(changed[setting], NativeLinux.GetChangeTimeUtc(Path.Combine(secrets, setting)), $"{setting} was rewritten.");
        }
        finally
        {
            SiloCommands.ClientFactory = originalClient;
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// #1966 round 5 (Sol R5-03): the bootstrap proves its data root this Silo's alone by the replacement's rules before it
    /// starts Silo. Another container that reaches the data root through a link, or through a named volume whose options
    /// bind it there (whatever type it declares), stops the install before Silo or CameraAgent starts.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow("link-to-the-data-root", "which is the data root, lies inside it or holds it")]
    [DataRow("bind-volume-of-the-data-root", "a bind of")]
    [DataRow("tmpfs-typed-bind-volume-of-the-data-root", "a bind of")]
    public async Task SiloInstall_NeverBootstrapsWhileAnotherContainerReachesItsDataRoot(string shape, string reason)
    {
        var bundle = RequireCatalogBundle();
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId);
        var dataRoot = SiloRuntimeProfile.DataRoot(runner.Paths);
        var originalClient = SiloCommands.ClientFactory;
        SiloCommands.ClientFactory = uri => new SiloFirstBootClient(uri, runner.CameraAgent);
        try
        {
            switch (shape)
            {
                case "link-to-the-data-root":
                    // The link names the data root the install creates; it resolves once the install has created it.
                    Directory.CreateDirectory(root);
                    var link = Path.Combine(root, "data-alias");
                    File.CreateSymbolicLink(link, dataRoot);
                    runner.Silo.AddOtherContainer(SiloHarness.BindMount(link));
                    break;
                case "bind-volume-of-the-data-root":
                    runner.Silo.AddOtherContainer(runner.Silo.LocalVolume("bound", ("type", "none"), ("o", "bind"), ("device", dataRoot)));
                    break;
                case "tmpfs-typed-bind-volume-of-the-data-root":
                    runner.Silo.AddOtherContainer(runner.Silo.LocalVolume("bound", ("type", "tmpfs"), ("o", "bind"), ("device", dataRoot)));
                    break;
            }

            var refused = await Assert.ThrowsAsync<InstallerException>(() => CameraAgentInstaller.InstallAsync(
                SiloRequest(root, bundle, instanceId), runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid,
                CancellationToken.None, portAvailabilityProbe: new RecordingPortProbe().Probe,
                hostEnvironment: new FakeHostEnvironment()));

            StringAssert.Contains(refused.Message, "Another container references the Silo data root", StringComparison.Ordinal);
            StringAssert.Contains(refused.Message, reason, StringComparison.Ordinal);
            Assert.IsTrue(refused.InnerException is InstallerException { IsRefusal: true } || refused.IsRefusal, "The bootstrap refused: " + refused);
            CollectionAssert.DoesNotContain(runner.Events, "silo-up", "Silo never starts on a data root another container reaches.");
            CollectionAssert.DoesNotContain(runner.Events, "cameraagent-up", "CameraAgent never starts.");
            Assert.IsFalse(runner.Mutations.Any(static mutation => mutation.StartsWith("store:", StringComparison.Ordinal)), "The store is never touched.");
        }
        finally
        {
            SiloCommands.ClientFactory = originalClient;
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// #1966 round 2 (Fable new finding 2): a CameraAgent image that does not declare the first-boot pause contract would
    /// ignore the seeded pause and admit captures, so a Silo-layout install refuses it before anything is created.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    [DataRow(null)]
    [DataRow("cameraagent-first-boot-pause-v0")]
    public async Task SiloInstall_RefusesACameraAgentImageWithoutTheFirstBootContract(string? contract)
    {
        var bundle = RequireCatalogBundle();
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId, contract);
        try
        {
            foreach (var dryRun in new[] { true, false })
            {
                var refused = await Assert.ThrowsAsync<InstallerException>(() => CameraAgentInstaller.InstallAsync(
                    SiloRequest(root, bundle, instanceId) with { DryRun = dryRun }, runner, _ => new InstallerOwnerClient(), RuntimeUid,
                    RuntimeGid, CancellationToken.None, portAvailabilityProbe: new RecordingPortProbe().Probe,
                    hostEnvironment: new FakeHostEnvironment()));
                Assert.IsTrue(refused.IsRefusal, refused.Message);
                StringAssert.Contains(refused.Message, "does not declare the first-boot pause contract", StringComparison.Ordinal);
            }
            Assert.IsEmpty(runner.Mutations, "Nothing changed on the daemon: " + string.Join("; ", runner.Mutations));
            Assert.IsFalse(Directory.Exists(runner.Paths.InstanceRoot), "Nothing was created on disk.");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [DataRow("low-headroom", "must keep")]
    [DataRow("non-ext4", "must be on a local ext4 filesystem")]
    public async Task SiloInstall_RefusesLowHeadroomOrNonExt4DataRootBeforeMutation(string condition, string expectedRefusal)
    {
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-silo-{Guid.NewGuid():N}");
        var bundle = Path.Combine(root, "unused-catalog-bundle");
        var instanceId = Guid.NewGuid();
        using var runner = new SiloInstallerRunner(SiloCameraAgentImage, root, instanceId);
        if (condition == "low-headroom")
        {
            const long GiB = 1024L * 1024 * 1024;
            runner.Silo.HeadroomProvider = static _ => new SiloHeadroom(5 * GiB, 100 * GiB, 10 * GiB);
        }
        else
        {
            runner.Silo.DataRootMountInfo = "31 1 0:47 / / rw,relatime - tmpfs tmpfs rw\n";
        }
        try
        {
            var refused = await Assert.ThrowsAsync<InstallerException>(() => CameraAgentInstaller.InstallAsync(
                SiloRequest(root, bundle, instanceId), runner, _ => new InstallerOwnerClient(), RuntimeUid,
                RuntimeGid, CancellationToken.None, portAvailabilityProbe: new RecordingPortProbe().Probe,
                hostEnvironment: new FakeHostEnvironment()));
            Assert.IsTrue(refused.IsRefusal, refused.Message);
            StringAssert.Contains(refused.Message, expectedRefusal, StringComparison.Ordinal);
            Assert.IsEmpty(runner.Mutations, "Nothing changed on the daemon: " + string.Join("; ", runner.Mutations));
            Assert.IsFalse(Directory.Exists(runner.Paths.InstanceRoot), "Nothing was created on disk.");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
    public async Task AnInstalledFilesystemInstance_IsNeverConvertedToTheSiloLayoutInPlace()
    {
        var bundle = RequireCatalogBundle();
        var root = Path.Combine(Path.GetTempPath(), $"hvo-installer-layout-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        var request = SiloRequest(root, bundle, instanceId) with { StorageLayout = CameraAgentStorageLayout.Filesystem };
        var runner = new InstallerProcessRunner(SiloCameraAgentImage, root, instanceId);
        try
        {
            _ = await CameraAgentInstaller.InstallAsync(request, runner, _ => new InstallerOwnerClient(), RuntimeUid, RuntimeGid,
                CancellationToken.None, portAvailabilityProbe: new RecordingPortProbe().Probe,
                hostEnvironment: new FakeHostEnvironment());
            var composeUps = runner.ComposeUpCount;
            var paths = InstallationPaths.Create(root, instanceId, ProductionCatalog.DefaultCatalogId);
            var manifest = await File.ReadAllBytesAsync(paths.ManifestPath);

            foreach (var dryRun in new[] { true, false })
            {
                var refused = await Assert.ThrowsAsync<InstallerException>(() => CameraAgentInstaller.InstallAsync(
                    request with { StorageLayout = CameraAgentStorageLayout.Silo, DryRun = dryRun }, runner, _ => new InstallerOwnerClient(),
                    RuntimeUid, RuntimeGid, CancellationToken.None, portAvailabilityProbe: new RecordingPortProbe().Probe,
                    hostEnvironment: new FakeHostEnvironment()));
                Assert.IsTrue(refused.IsRefusal, refused.Message);
                StringAssert.Contains(refused.Message, "storage layout is never changed in place", StringComparison.Ordinal);
            }
            Assert.AreEqual(composeUps, runner.ComposeUpCount);
            CollectionAssert.AreEqual(manifest, await File.ReadAllBytesAsync(paths.ManifestPath));
            Assert.IsFalse(Directory.Exists(SiloRuntimeProfile.DataRoot(paths)), "No Silo data root was created.");
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static readonly string SiloCameraAgentImage = $"sha256:{new string('d', 64)}";

    private static InstallRequest SiloRequest(string root, string bundle, Guid instanceId) => new()
    {
        AllowTestProductRoot = true,
        InstanceId = instanceId,
        FriendlyName = "Silo Camera",
        OwnerEmail = "owner@example.test",
        ProductRoot = root,
        CatalogBundle = bundle,
        ImageReference = SiloCameraAgentImage,
        Port = SelectFreePort()
    };

    private static void AssertPlanned(DeploymentPlan plan, string kind, string target, DeploymentPlanAction action)
    {
        var item = plan.Items.SingleOrDefault(item => item.Kind == kind && item.Target == target);
        Assert.IsNotNull(item, $"The plan names {kind} {target}: " + string.Join("; ", plan.Items.Select(static i => $"{i.Action} {i.Kind} {i.Target}")));
        Assert.AreEqual(action, item.Action, $"{kind} {target}");
    }

    /// <summary>
    /// The installer's Docker CLI for a Silo-layout instance: the filesystem flow's fake for the CameraAgent image, Compose
    /// and the daemon, and the Silo harness's answers for the Silo container, its network and its store. The pinned Silo
    /// image is already on the daemon (Docker's classic store). The first-boot initialization writes the pause as the app's
    /// schema transaction does; every call, and every call that changes something, is recorded in order.
    /// </summary>
    private sealed class SiloInstallerRunner : IProcessInputRunner, IDisposable
    {
        private const string MarkerVersion = "3a70979c-3128-47c3-8653-7cdc283f4f05";
        private const string FenceVersion = "4b81a8ad-4239-48d4-9764-8ded394f5f16";
        private readonly InstallerProcessRunner inner;
        private readonly SiloHarness silo;

        /// <param name="firstBootContract">The CameraAgent image's first-boot contract label, or none.</param>
        public SiloInstallerRunner(string imageId, string root, Guid instanceId,
            string? firstBootContract = SiloInstallation.FirstBootContract, string daemonArchitecture = "amd64",
            string? uncachedDigest = null, CancellationTokenSource? cancelDuringImport = null)
        {
            Paths = InstallationPaths.Create(root, instanceId, ProductionCatalog.DefaultCatalogId);
            var labels = new Dictionary<string, string>(ReleaseFixture.ContractLabels)
            {
                ["org.opencontainers.image.revision"] = new string('a', 40)
            };
            if (firstBootContract is not null) labels[SiloInstallation.FirstBootContractLabel] = firstBootContract;
            inner = new InstallerProcessRunner(imageId, root, instanceId)
            {
                Labels = labels,
                CancelDuringImport = cancelDuringImport,
                Held = uncachedDigest is null ? null : [],
                RepoDigests = uncachedDigest is null ? [] : [uncachedDigest],
                DockerInfo = SupportedDockerInfo.Replace("\"amd64\"", $"\"{daemonArchitecture}\"", StringComparison.Ordinal)
            };
            silo = new SiloHarness(Paths, instanceId, seed: false, architecture: daemonArchitecture).Defaults();
            silo.SiloImage = silo.Platform.ConfigDigest;
            silo.SiloManifest = null;
            silo.CameraAgentExists = false;
            silo.NetworkMembers.Remove(silo.CameraAgentId);
            CachedSiloImage = (silo.Platform, silo.Platform.ConfigDigest);
            CameraAgent = new FirstBootStatus(this);
        }

        public InstallationPaths Paths { get; }

        /// <summary>The Docker state the Silo checks see, which a test may add other containers and volumes to.</summary>
        public SiloHarness Silo => silo;

        public HashSet<string> Held => inner.Held!;
        public DirectArchiveImages? ArchiveImages { get; init; }
        public string? CleanupScenario { get; init; }
        public List<string[]> Calls { get; } = [];
        public List<string> Mutations { get; } = [];
        public List<string> Events { get; } = [];
        public FirstBootStatus CameraAgent { get; }
        public (SiloImagePin.PlatformImage Platform, string Id)? CachedSiloImage { get; set; }
        public string? LoadedSiloArchiveSha256 { get; private set; }

        /// <summary>What the first-boot initialization leaves: the pause (default), nothing, or a pause no longer in force.</summary>
        public string Seed { get; init; } = "persisted";

        public bool CameraAgentAbsentAtSeed { get; private set; }

        /// <summary>How many times CameraAgent's container started: Docker restarts it only when its Compose model changes.</summary>
        public int CameraAgentStarts { get; private set; }

        private string? runningModel;
        public bool PauseInForceAtFirstStart { get; private set; }
        public Guid FirstBootPauseId => Guid.Parse(File.ReadAllText(Path.Combine(Paths.ConfigRoot, "secrets", "CameraAgent__FirstBootPause__Id")));

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
            => RunCoreAsync(fileName, arguments, null, cancellationToken);

        public Task<ProcessResult> RunWithInputAsync(string fileName, IReadOnlyList<string> arguments, string standardInput, CancellationToken cancellationToken)
            => RunCoreAsync(fileName, arguments, standardInput, cancellationToken);

        private async Task<ProcessResult> RunCoreAsync(string fileName, IReadOnlyList<string> arguments, string? input, CancellationToken cancellationToken)
        {
            if (fileName != "docker" || arguments is ["context", "inspect", ..])
                return await inner.RunAsync(fileName, arguments, cancellationToken);
            string[] args = arguments.Count >= 2 && arguments[0] == "--host" ? [.. arguments.Skip(2)] : [.. arguments];
            Calls.Add(args);
            if (args is ["image", "inspect", .., var image] && (image == SiloImagePin.IndexDigest ||
                SiloImagePin.Platforms.Any(candidate => candidate.ConfigDigest == image || candidate.ManifestDigest == image)))
                return CachedSiloImage is { } cached && cached.Id == image
                    ? ScriptedDocker.Ok(new JsonArray(SiloImage(cached.Id, cached.Platform)))
                    : ScriptedDocker.NoSuch("image", image);
            if (ArchiveImages is not null && args is ["image", "inspect" or "load" or "rm" or "ls", ..])
            {
                if (args[1] is "load" or "rm") Mutations.Add(string.Join(' ', args));
                var result = ArchiveImages.Answer(args);
                if (args[1] == "load" && inner.CancelDuringImport is { } source)
                {
                    await source.CancelAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return result;
            }
            if (inner.Held is not null && args is ["image", "pull" or "load" or "rm" or "ls", ..])
            {
                if (args[1] != "ls") Mutations.Add(string.Join(' ', args));
                if (args[1] == "rm" && CleanupScenario is "remove-fails" or "still-held")
                    return new ProcessResult(CleanupScenario == "remove-fails" ? 1 : 0, string.Empty, "busy");
                if (args[1] == "ls" && CleanupScenario == "listing-fails" && inner.Removed.Count > 0)
                    return new ProcessResult(1, string.Empty, "unavailable");
                // The single-image fake has no ancestors and accepts only the positional image name.
                if (args is ["image", "rm", "--no-prune", var removed]) args = ["image", "rm", removed];
                return await inner.RunAsync(fileName, args, cancellationToken);
            }
            if (args is ["image", "load", "--input", var archivePath])
            {
                Mutations.Add(string.Join(' ', args));
                LoadedSiloArchiveSha256 = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archivePath, cancellationToken)));
                CachedSiloImage = (silo.Platform, silo.Platform.ConfigDigest);
                return ScriptedDocker.Ok(string.Empty);
            }
            if (args is ["compose", ..])
                return await ComposeAsync(args, cancellationToken);
            if (args is ["exec", "--interactive", _, "bash", "-s"] && input is not null)
            {
                Mutations.Add("store: " + (input.Contains("create_only", StringComparison.Ordinal) ? "bind" : "script"));
                return Store(input);
            }
            if (args is ["run", ..] && input is not null)
            {
                Mutations.Add("probe container");
                return Verified();
            }
            if (args is ["container", "inspect", var name] && (name == silo.Project || name == silo.CameraAgentId))
                return silo.CameraAgentExists ? await CameraAgentContainerAsync(cancellationToken) : ScriptedDocker.NoSuch("container", name);
            if (args is ["image", "pull" or "load" or "rm" or "tag", ..] or ["container", "rm" or "stop" or "start" or "create", ..] or
                ["network", "create" or "rm", ..])
                Mutations.Add(string.Join(' ', args));
            return silo.Answer(args, input) ?? await inner.RunAsync(fileName, arguments, cancellationToken);
        }

        private async Task<ProcessResult> ComposeAsync(string[] args, CancellationToken cancellationToken)
        {
            if (args.Contains("version", StringComparer.Ordinal) || args.Contains("config", StringComparer.Ordinal))
                return await inner.RunAsync("docker", args, cancellationToken);
            if (args.Contains("up", StringComparer.Ordinal) && args[^1] == SiloRuntimeProfile.ServiceName)
            {
                Mutations.Add("compose up silo");
                Events.Add("silo-up");
                return ScriptedDocker.Ok(string.Empty);
            }
            if (args.Contains("run", StringComparer.Ordinal) && args[^1] == "--hvo-initialize-first-boot-state")
            {
                Mutations.Add("compose run first-boot initialization");
                Events.Add("first-boot-init");
                CameraAgentAbsentAtSeed = !silo.CameraAgentExists;
                if (Seed != "not-persisted") SeedPause(inForce: Seed != "not-in-force");
                return ScriptedDocker.Ok("{\"outcome\":\"seeded\"}\n");
            }
            if (args.Contains("up", StringComparer.Ordinal))
            {
                Mutations.Add("compose up");
                if (!Events.Contains("cameraagent-up")) PauseInForceAtFirstStart = await PauseInForceAsync(cancellationToken);
                Events.Add("cameraagent-up");
                silo.CameraAgentExists = true;
                if (!silo.NetworkMembers.Contains(silo.CameraAgentId)) silo.NetworkMembers.Add(silo.CameraAgentId);
                // Docker keeps a running container whose Compose model (the file and its environment) is unchanged.
                var model = await File.ReadAllTextAsync(args[Array.IndexOf(args, "--file") + 1], cancellationToken) +
                            await File.ReadAllTextAsync(args[Array.IndexOf(args, "--env-file") + 1], cancellationToken);
                if (model != runningModel)
                {
                    runningModel = model;
                    CameraAgentStarts++;
                    silo.CameraAgentStarted = DateTimeOffset.UtcNow.AddSeconds(1);
                }
                return await inner.RunAsync("docker", args, cancellationToken);
            }
            Mutations.Add(string.Join(' ', args));
            return await inner.RunAsync("docker", args, cancellationToken);
        }

        private static JsonObject SiloImage(string id, SiloImagePin.PlatformImage platform) => new()
        {
            ["Id"] = id,
            ["Os"] = "linux",
            ["Architecture"] = platform.Architecture,
            ["Descriptor"] = id == platform.ConfigDigest ? null : new JsonObject { ["digest"] = platform.ManifestDigest },
            ["Config"] = new JsonObject
            {
                ["Labels"] = new JsonObject
                {
                    ["org.opencontainers.image.version"] = SiloImagePin.Release,
                    ["org.opencontainers.image.revision"] = SiloImagePin.SourceRevision,
                    ["org.opencontainers.image.licenses"] = SiloImagePin.License
                }
            }
        };

        /// <summary>The CameraAgent container as both the filesystem and the Silo verifications read it.</summary>
        private async Task<ProcessResult> CameraAgentContainerAsync(CancellationToken cancellationToken)
        {
            var answered = await inner.RunAsync("docker", ["container", "inspect", silo.Project], cancellationToken);
            var container = JsonNode.Parse(answered.StandardOutput)!.AsArray()[0]!.DeepClone().AsObject();
            var expected = silo.CameraAgentContainer();
            container["Id"] = expected["Id"]!.DeepClone();
            container["Name"] = expected["Name"]!.DeepClone();
            container["State"]!["StartedAt"] = expected["State"]!["StartedAt"]!.DeepClone();
            container["State"]!["Running"] = expected["State"]!["Running"]!.DeepClone();
            container["State"]!["Pid"] = expected["State"]!["Pid"]!.DeepClone();
            container["Config"]!["Env"] = expected["Config"]!["Env"]!.DeepClone();
            container["NetworkSettings"] = expected["NetworkSettings"]!.DeepClone();
            foreach (var mount in expected["Mounts"]!.AsArray()) container["Mounts"]!.AsArray().Add(mount!.DeepClone());
            return ScriptedDocker.Ok(new JsonArray(container));
        }

        /// <summary>The fresh store a new instance meets: empty, then a bucket and writer created, then the binding written.</summary>
        private ProcessResult Store(string script)
        {
            static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            if (script.Contains("create_only", StringComparison.Ordinal))
                return ScriptedDocker.Ok($"{{\"outcome\":\"bound\",\"markerVersionId\":\"{MarkerVersion}\",\"markerSha256\":\"{Sha(Bytes("instance.v1.json"))}\"," +
                                         $"\"fenceVersionId\":\"{FenceVersion}\",\"fenceSha256\":\"{Sha(Bytes("fence.json"))}\"}}\n");
            if (script.Contains("hvo-bootstrap: inventory", StringComparison.Ordinal))
            {
                var rootUser = File.ReadAllText(Path.Combine(SiloRuntimeProfile.RootSecretsDirectory(Paths), "root-user")).Trim();
                var keys = $"{{\"status\":\"success\",\"user\":\"{rootUser}\",\"stsKeys\":null,\"svcaccs\":null}}";
                return ScriptedDocker.Ok($"{{\"outcome\":\"inventory\",\"buckets\":\"\",\"objects\":\"\",\"versioning\":\"\",\"keys\":\"{B64(keys)}\"}}\n");
            }
            return ScriptedDocker.Ok($"{{\"outcome\":\"created\",\"versioning\":\"Enabled\",\"accessKey\":\"{SiloHarness.Access}\",\"secretKey\":\"{SiloHarness.Secret}\"}}\n");
        }

        /// <summary>The binding read back from CameraAgent's network: the marker and fence the bootstrap wrote.</summary>
        private ProcessResult Verified()
        {
            var marker = Bytes("instance.v1.json");
            var fence = Bytes("fence.json");
            return ScriptedDocker.Ok(
                $"{{\"outcome\":\"verified\",\"markerSha256\":\"{Sha(marker)}\",\"marker\":\"{Convert.ToBase64String(marker)}\"," +
                $"\"fenceVersionId\":\"{FenceVersion}\",\"fence\":\"{Convert.ToBase64String(fence)}\",\"endpoint\":\"{SiloRuntimeProfile.Endpoint}\"," +
                $"\"writerAccessKeyId\":\"{SiloHarness.Access}\",\"writerSecretSha256\":\"{Sha(Encoding.UTF8.GetBytes(SiloHarness.Secret))}\"}}\n");
        }

        private byte[] Bytes(string name) => File.ReadAllBytes(Path.Combine(SiloRuntimeProfile.BootstrapDirectory(Paths), name));

        private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        /// <summary>What CameraAgent's initialize-only run writes in its raw-ingress schema transaction.</summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
            Justification = "PRAGMA user_version takes no parameter; the value is an integer parsed from the image's label.")]
        private void SeedPause(bool inForce)
        {
            var database = CameraAgentStateLayout.RawIngressDatabasePath(Paths.StateRoot);
            var missing = new Stack<string>();
            for (var directory = Path.GetDirectoryName(database)!; !Directory.Exists(directory); directory = Path.GetDirectoryName(directory)!)
                missing.Push(directory);
            while (missing.Count > 0) SafeFileSystem.CreateOwnerDirectory(missing.Pop());
            var id = FirstBootPauseId;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            // The journal CameraAgent creates is at the raw-ingress schema its image declares, which the state preflight of a
            // resumed install checks; the installer reads only the two capture-control tables.
            var schema = int.Parse(ReleaseFixture.ContractLabels["io.hvo.skymonitor.raw-ingress-schema"], System.Globalization.CultureInfo.InvariantCulture);
            command.CommandText = $"PRAGMA user_version = {schema};" + """
                CREATE TABLE capture_control_state (state_key INTEGER PRIMARY KEY, state TEXT NOT NULL, version INTEGER NOT NULL);
                CREATE TABLE capture_control_commands (idempotency_key TEXT NOT NULL, actor TEXT NOT NULL, target_state TEXT NOT NULL,
                    expected_version INTEGER, status TEXT NOT NULL, result_state TEXT, result_version INTEGER, changed INTEGER NOT NULL);
                INSERT INTO capture_control_commands VALUES ($key, $actor, 'paused', 0, 'completed', 'paused', 1, 1);
                INSERT INTO capture_control_state VALUES (1, 'paused', 1);
                """;
            command.Parameters.AddWithValue("$key", $"installer:first-boot:{id:D}:pause");
            command.Parameters.AddWithValue("$actor", $"installer-first-boot:{id:D}");
            command.ExecuteNonQuery();
            if (!inForce)
            {
                using var later = connection.CreateCommand();
                later.CommandText = """
                    INSERT INTO capture_control_commands VALUES ('ui-resume', 'owner-1', 'running', 1, 'completed', 'running', 2, 1);
                    UPDATE capture_control_state SET state = 'running', version = 2 WHERE state_key = 1;
                    """;
                later.ExecuteNonQuery();
            }
        }

        private async Task<bool> PauseInForceAsync(CancellationToken cancellationToken)
        {
            try
            {
                await SiloInstallation.VerifyPersistedFirstBootPauseAsync(Paths.StateRoot, FirstBootPauseId, requireInForce: true, cancellationToken);
                return true;
            }
            catch (InstallerException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            CameraAgent.Dispose();
            silo.Dispose();
        }
    }

    /// <summary>CameraAgent's first-boot status route, answering as the app does for the pause the installer persisted.</summary>
    private sealed class FirstBootStatus(SiloInstallerRunner runner) : HttpMessageHandler
    {
        /// <summary>How many status reads fail (HTTP 500) before the route answers, to interrupt an install after CameraAgent started.</summary>
        public int FailReads { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri!.AbsolutePath != "/api/internal/deployment/lifecycle/first-boot")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (FailReads > 0)
            {
                FailReads--;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }
            var body = new JsonObject
            {
                ["id"] = runner.FirstBootPauseId.ToString("D"),
                ["seeded"] = true,
                ["inForce"] = true,
                ["resumed"] = false,
                ["state"] = "paused",
                ["version"] = 1
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            });
        }
    }
}
