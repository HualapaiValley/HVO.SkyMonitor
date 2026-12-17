using System.Text.Json;
using System.Text.Json.Nodes;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    private static readonly string[] CompanionSiteEnvironment = ["HVO_SCRIPT_COMPANION_SITE=preserved"];
    private static readonly string[] CompanionCapDrop = ["ALL"];
    private static readonly string[] CompanionSecurityOptions = ["no-new-privileges:true"];

    [TestMethod]
    public void CompanionCannotAttachOrRebindThroughAnotherServicesVolumeSection()
    {
        const string template = "services:\n  cameraagent:\n    environment:\n      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n    volumes:\n";
        var attached = ScriptDeployment.Attach(template, Instance, Digest);
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptDeployment.Attach(MoveVolumes(template), Instance, Digest));
        var moved = Archive(MoveVolumes(attached), "HVO_SITE=fixture\n");
        var refusal = Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(moved, Instance, Digest));
        Assert.IsTrue(refusal.IsRefusal);

        static string MoveVolumes(string source) =>
            source.Replace("    volumes:\n", "  silo:\n    volumes:\n", StringComparison.Ordinal);
    }

    [TestMethod]
    public void CompanionOptOutRejectsEitherReservedEndpointOrServiceSourceEvenWithoutASelector()
    {
        var paths = InstallationPaths.Create("/fixture", Instance, "stars");
        Check("/site", "/run/hvo-script-client.backup", false);
        Check("/var/lib/hvo-script-archive", "/run/hvo-script-ipc-site", false);
        Check("/site", "/run/hvo-script-client/key", true);
        Check("/site", "/run/hvo-script-ipc", true);
        Check(ScriptPackage.DirectoryFor(Instance) + "/client", "/elsewhere", true);

        void Check(string source, string destination, bool refuse)
        {
            var container = JsonSerializer.SerializeToElement(new
            {
                Config = new { Env = CompanionSiteEnvironment },
                Mounts = new[] { new { Source = source, Destination = destination } }
            });
            if (refuse)
            {
                var failure = Assert.ThrowsExactly<InstallerException>(() => ScriptDeployment.Verify(container, paths, null, 1001, 1002));
                Assert.IsTrue(failure.IsRefusal);
                Assert.AreEqual("An unregistered script companion is attached to CameraAgent.", failure.Message);
            }
            else ScriptDeployment.Verify(container, paths, null, 1001, 1002);
        }
    }

    [TestMethod]
    public void CompanionInspectionRetainsTheOptionalCatalogAndOneTemporaryMountWithoutExtraAuthority()
    {
        const string sky = "/fixture/deep-sky";
        var paths = InstallationPaths.Create("/fixture", Instance, "stars");
        var root = ScriptPackage.DirectoryFor(Instance);
        var selector = $"HVO_SCRIPT_COMPANION={Instance:N}/{Digest}";
        var model = JsonSerializer.SerializeToNode(new
        {
            Config = new { User = "1001:1002", Env = new[] { selector } },
            HostConfig = new
            {
                ReadonlyRootfs = true,
                Privileged = false,
                CapDrop = CompanionCapDrop,
                CapAdd = Array.Empty<string>(),
                Devices = Array.Empty<string>(),
                GroupAdd = Array.Empty<string>(),
                SecurityOpt = CompanionSecurityOptions
            },
            Mounts = new object[]
            {
                Bind(root + "/client", "/run/hvo-script-client"),
                Bind(root + "/ipc", "/run/hvo-script-ipc"),
                Bind(paths.ConfigRoot + "/secrets", "/run/hvo-secrets"),
                Bind(paths.ConfigRoot + "/camera-module.json", "/app/cameraagent.deploy.json"),
                Bind(paths.CatalogRoot, "/app/catalog"),
                Bind(paths.StateRoot + "/identity", "/app/App_Data", true),
                Bind(paths.StateRoot + "/data-protection", "/app/DataProtection-Keys", true),
                Bind(paths.StateRoot + "/provisioning", "/app/data/provisioning", true),
                Bind(paths.StateRoot + "/raw", "/app/data/raw", true),
                Bind(paths.StateRoot + "/archive", "/app/data/archive", true),
                Bind(sky, "/app/deep-sky-catalog"),
                new { Type = "tmpfs", Destination = "/tmp" }
            }
        })!;
        Verify(model);
        Assert.ThrowsExactly<InstallerException>(() =>
            ScriptDeployment.Verify(model.Deserialize<JsonElement>(), paths, Digest, 1001, 1002));
        foreach (var mode in new[] { "PidMode", "IpcMode", "NetworkMode" })
            Reject(copy => copy["HostConfig"]![mode] = "host");
        Reject(copy => copy["AppArmorProfile"] = "unconfined");
        Reject(copy => copy["HostConfig"]!["GroupAdd"] = new JsonArray("additional"));
        Reject(copy => copy["HostConfig"]!["Devices"] = new JsonArray(new JsonObject()));
        Reject(copy => copy["HostConfig"]!["ReadonlyRootfs"] = false);
        Reject(copy => copy["Config"]!["Env"]!.AsArray().Add(selector));
        Reject(copy => copy["Config"]!.AsObject().Remove("Env"));
        Reject(copy => copy["Mounts"]!.AsArray().Remove(Mount(copy, "/run/hvo-script-client")));
        Reject(copy => copy["Mounts"]!.AsArray().Add(Mount(copy, "/run/hvo-script-client").DeepClone()));
        Reject(copy => copy["Mounts"]!.AsArray().Add(Mount(copy, "/tmp").DeepClone()));
        Reject(copy => Mount(copy, "/app/deep-sky-catalog")["RW"] = true);
        Reject(copy => Mount(copy, "/run/hvo-script-ipc").Remove("Source"));

        static object Bind(string source, string destination, bool writable = false) =>
            new { Type = "bind", Source = source, Destination = destination, RW = writable };

        static JsonObject Mount(JsonNode container, string destination) => container["Mounts"]!.AsArray()
            .OfType<JsonObject>().Single(mount => mount["Destination"]!.GetValue<string>() == destination);

        void Verify(JsonNode container) =>
            ScriptDeployment.Verify(container.Deserialize<JsonElement>(), paths, Digest, 1001, 1002, sky);

        void Reject(Action<JsonNode> change)
        {
            var altered = model.DeepClone();
            change(altered);
            var failure = Assert.ThrowsExactly<InstallerException>(() => Verify(altered));
            Assert.IsTrue(failure.IsRefusal);
        }
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(4_194_305L)]
    public void CompanionRejectsAnEmptyOrOversizedRetainedEnvironmentBeforeReplacement(long size)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var active = Render(Digest);
            var files = active.Files with
            {
                ComposeFile = Path.Combine(root.FullName, "compose.yml"),
                EnvironmentFile = Path.Combine(root.FullName, "instance.env")
            };
            SafeFileSystem.WriteTextAtomic(files.ComposeFile, active.ComposeText);
            SafeFileSystem.WriteTextAtomic(files.EnvironmentFile, active.EnvironmentText);
            ScriptReplacement.VerifyRetained(files, Instance, Digest);
            using (var stream = File.OpenWrite(files.EnvironmentFile)) stream.SetLength(size);
            var failure = Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.VerifyRetained(files, Instance, Digest));
            Assert.IsTrue(failure.IsRefusal);
            Assert.AreEqual(size, new FileInfo(files.EnvironmentFile).Length);
            Assert.AreEqual(active.ComposeText, File.ReadAllText(files.ComposeFile));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void CompanionReplacementDoesNotRepairInvalidEncodingOrTrustReintroducedSelectors()
    {
        var active = Render(Digest);
        foreach (var entry in new[] { ScriptReplacement.ComposeEntry, ScriptReplacement.EnvironmentEntry })
        {
            var damaged = Archive(active.ComposeText, active.EnvironmentText);
            damaged[entry] = [.. damaged[entry], 0xff];
            var failure = Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(damaged, Instance, Digest));
            Assert.IsTrue(failure.IsRefusal);
            Assert.AreEqual("The script attachment differs from the authenticated installation.", failure.Message);
        }

        var archive = Archive(active.ComposeText, active.EnvironmentText);
        var plan = ScriptReplacement.Plan(archive, Instance, Digest);
        Assert.IsNotNull(plan);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var compose = Path.Combine(root.FullName, "config", "compose", "compose.yml");
            var environment = Path.Combine(root.FullName, "config", "compose", "instance.env");
            SafeFileSystem.WriteTextAtomic(compose, active.ComposeText);
            SafeFileSystem.WriteTextAtomic(environment, active.EnvironmentText);
            var before = NativeLinux.GetNodeIdentity(compose);
            Assert.ThrowsExactly<InstallerException>(() => plan.Prepare(root.FullName,
                static (text, _) => text + "hvo_script_companion=withdrawn\n").Invoke());
            Assert.AreEqual(before, NativeLinux.GetNodeIdentity(compose));
            Assert.AreEqual(active.ComposeText, File.ReadAllText(compose));
            Assert.AreEqual(active.EnvironmentText, File.ReadAllText(environment));
        }
        finally { root.Delete(recursive: true); }
    }
}
