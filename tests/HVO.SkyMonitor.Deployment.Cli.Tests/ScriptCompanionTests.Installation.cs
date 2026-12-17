using System.Runtime.InteropServices;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    [TestMethod]
    public void RuntimeStatusRequiresOneIdentityNoCapabilitiesAndNoSupplementaryAuthority()
    {
        string[] status =
        [
            "Uid:\t123\t123\t123\t123", "Gid:\t456\t456\t456\t456", "Groups:\t456 ", "NoNewPrivs:\t1",
            "CapEff:\t0000000000000000", "CapPrm:\t0000000000000000", "CapInh:\t0000000000000000", "CapAmb:\t0000000000000000"
        ];
        Assert.IsTrue(ScriptIdentity.SafeStatus(status, "123", "456"));
        Assert.IsFalse(ScriptIdentity.SafeStatus(status, "124", "456"));
        foreach (var index in Enumerable.Range(0, status.Length))
        {
            var changed = (string[])status.Clone();
            changed[index] = changed[index].TrimEnd() + "1";
            Assert.IsFalse(ScriptIdentity.SafeStatus(changed, "123", "456"));
            Assert.IsFalse(ScriptIdentity.SafeStatus(status.Where((_, i) => i != index), "123", "456"));
        }
    }

    [TestMethod]
    public void DedicatedServiceOverheadNeedsEffectiveControllerLimits()
    {
        Assert.IsTrue(ScriptIdentity.ServiceLimits("201326592", "0", "64", "50000 100000"));
        Assert.IsFalse(ScriptIdentity.ServiceLimits("max", "0", "64", "50000 100000"));
        Assert.IsFalse(ScriptIdentity.ServiceLimits("201326592", "max", "64", "50000 100000"));
        Assert.IsFalse(ScriptIdentity.ServiceLimits("201326592", "0", "max", "50000 100000"));
        Assert.IsFalse(ScriptIdentity.ServiceLimits("201326592", "0", "64", "50001 100000"));
        Assert.IsFalse(ScriptIdentity.ServiceLimits("201326592", "0", "64", "max 100000"));
    }

    [TestMethod]
    public void EachSupportedAbiHasFourDistinctPinnedToolsAndTheFixedServiceUsesNoPrivilegedLauncher()
    {
        var x64 = ScriptPackage.Tools(Architecture.X64).ToArray();
        var arm = ScriptPackage.Tools(Architecture.Arm64).ToArray();
        string[] expected = ["bwrap", "busybox", "prlimit", "systemd-run"];
        CollectionAssert.AreEqual(expected, x64.Select(tool => tool.Name).ToArray());
        CollectionAssert.AreEqual(x64.Select(tool => tool.Name).ToArray(), arm.Select(tool => tool.Name).ToArray());
        Assert.AreEqual(8, x64.Concat(arm).Select(tool => tool.Digest).Distinct(StringComparer.Ordinal).Count());
        Assert.IsTrue(x64.Concat(arm).All(tool => tool.Digest.Length == 64 && tool.Digest.All(char.IsAsciiHexDigitLower)));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => ScriptPackage.Tools(Architecture.Arm));
        var digest = new string('F', 64);
        var unit = ScriptProvisioning.Unit(Instance, digest);
        Assert.Contains($"ExecStart=/var/lib/hvo-script/{Instance:N}/service/hvo-script internal-script-companion {Instance:N} {digest}", unit, StringComparison.Ordinal);
        Assert.Contains("NoNewPrivileges=yes", unit, StringComparison.Ordinal);
        Assert.Contains("KillMode=control-group", unit, StringComparison.Ordinal);
        Assert.Contains("MemoryMax=192M", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("docker", unit, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/bin/sh", unit, StringComparison.Ordinal);
        var launch = LinuxCustomScriptSandbox.BuildStartInfo(new() { Id = "example", Content = ":" });
        Assert.AreEqual(Path.Combine(AppContext.BaseDirectory, "tools", "systemd-run"), launch.FileName);
        Assert.Contains("--user", launch.ArgumentList);
        Assert.Contains("--slice=app.slice", launch.ArgumentList);
        Assert.Contains("--property=TasksMax=16", launch.ArgumentList);
        Assert.Contains("--property=MemorySwapMax=0", launch.ArgumentList);
        Assert.Contains("--property=CPUQuota=50%", launch.ArgumentList);
    }

    [TestMethod]
    public void BindingRequiresCurrentBuildArchitectureGenerationAndCompleteInventory()
    {
        var digest = new string('E', 64);
        var registration = new CustomScriptRegistration { Id = "example", Content = ":" };
        var original = new ScriptBinding(Instance, Guid.NewGuid(), ScriptBinding.CurrentBuild!, "sha256:" + new string('1', 64),
            CustomScriptSyscallPolicy.Native.Identity, digest, digest, 1001, 1002, 1101, 1102, digest, [ScriptSlot.From(registration)]);
        Assert.AreEqual(registration.Target, Parse(original).Slots.Single().Target);
        Reject(original with { Instance = Guid.NewGuid() });
        Reject(original with { Generation = Guid.Empty });
        Reject(original with { Policy = "foreign" });
        Reject(original with { Build = "unknown" });
        Reject(original with { ImageDigest = digest });
        Reject(original with { ServiceUid = original.ClientUid });
        Reject(original with { ServiceGid = original.ClientGid });
        Reject(original with { ClientUid = 0 });
        Reject(original with { Slots = [] });
        Reject(original with { Slots = [original.Slots[0], original.Slots[0]] });
        Reject(original with { Slots = [original.Slots[0] with { TimeoutSeconds = 301 }] });
        Reject(original with { Slots = [original.Slots[0] with { Target = "wrong." + digest }] });

        static ScriptBinding Parse(ScriptBinding value)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ScriptBinding.Strict);
            return ScriptBinding.Parse(bytes, Instance, ScriptBinding.Hash(bytes));
        }

        static void Reject(ScriptBinding value) => Assert.ThrowsExactly<InvalidDataException>(() => Parse(value));
    }

    [TestMethod]
    public void OnlyTheMatchingNativeReleasePackageMachineAndClientCanReuseTheBinding()
    {
        var platform = "linux/" + ReleaseAcquirer.HostImageArchitecture();
        var installer = PathPrograms.Runtime;
        var build = ScriptBinding.CurrentBuild!;
        var parts = build.Split('+');
        var machine = new string('A', 64);
        var package = new string('B', 64);
        var manifestDigest = "sha256:" + new string('c', 64);
        var archive = new OfflineArchive("fixture.tar", platform, 128, new string('1', 64),
            manifestDigest, "sha256:" + new string('2', 64));
        var image = new ReleaseImage("example.invalid/image", "fixture", "sha256:" + new string('3', 64), [platform], [archive]);
        var manifest = new ReleaseManifest(parts[0], [])
        {
            Commit = parts[1],
            CameraAgent = image,
            Assets = [new("hvo-sky-install-" + installer, "installer", installer, 512, new string('b', 64))]
        };
        var selection = new ReleaseImageSelection("fixture", parts[0], parts[1], "2026-12-12T00:00:00Z", platform,
            image.DigestReference, [image.Digest, archive.ManifestDigest, archive.ConfigDigest]);
        var release = new AcquiredImage(new(manifest, new string('4', 64), new string('5', 64)), selection,
            ReleaseImageSource.Registry, image.DigestReference, null, null);
        var binding = new ScriptBinding(Instance, Guid.NewGuid(), build, manifestDigest, CustomScriptSyscallPolicy.Native.Identity,
            package, machine, 1001, 1002, 1101, 1102, new string('6', 64),
            [ScriptSlot.From(new CustomScriptRegistration { Id = "example", Content = ":" })]);
        ScriptDeployment.VerifyRelease(binding, release, 1001, 1002, machine);
        ScriptDeployment.VerifyRelease(binding, release with { Source = ReleaseImageSource.Archive }, 1001, 1002, machine);
        Refuse(null);
        Refuse(release with { Image = selection with { Platform = "linux/arm" } });
        Refuse(release with { Image = selection with { Commit = new string('f', 40) } });
        Refuse(release with { Image = selection with { Version = "stale" } });
        Refuse(release with { Image = selection with { DigestReference = "example.invalid/different" } });
        Refuse(release with
        {
            VerifiedRelease = release.VerifiedRelease with
            {
                Manifest = manifest with { Commit = new string('f', 40) }
            }
        });
        Refuse(release with
        {
            VerifiedRelease = release.VerifiedRelease with
            {
                Manifest = manifest with { CameraAgent = image with { OfflineArchives = [] } }
            }
        });
        var noPackage = release with { VerifiedRelease = release.VerifiedRelease with { Manifest = manifest with { Assets = [] } } };
        Assert.ThrowsExactly<InstallerException>(() => ScriptDeployment.VerifyRelease(binding, noPackage, 1001, 1002, machine));
        Refuse(release, binding with { ClientUid = 1201 });
        Refuse(release, binding with { ClientGid = 1202 });
        Refuse(release, binding with { ImageDigest = archive.ConfigDigest });
        Refuse(release, binding with { PackageSha256 = machine });
        Refuse(release, binding with { MachineSha256 = package });

        void Refuse(AcquiredImage? candidate, ScriptBinding? identity = null)
            => Assert.ThrowsExactly<InvalidDataException>(() =>
                ScriptDeployment.VerifyRelease(identity ?? binding, candidate, 1001, 1002, machine));
    }

    [TestMethod]
    public void ComposeBindsOnlyStableReadOnlyDirectoriesAndNoHostControlOrRegistration()
    {
        const string template = "services:\n  cameraagent:\n    environment:\n      HVO_KEY_PER_FILE_DIRECTORY: /run/hvo-secrets\n    volumes:\n";
        var digest = new string('A', 64);
        var text = ScriptDeployment.Attach(template, Instance, digest);
        Assert.Contains($"HVO_SCRIPT_COMPANION: \"{Instance:N}/{digest}\"", text, StringComparison.Ordinal);
        Assert.Contains($"source: /var/lib/hvo-script/{Instance:N}/client", text, StringComparison.Ordinal);
        Assert.Contains($"source: /var/lib/hvo-script/{Instance:N}/ipc", text, StringComparison.Ordinal);
        Assert.AreEqual(2, text.Split("read_only: true", StringSplitOptions.None).Length - 1);
        Assert.AreEqual(2, text.Split("create_host_path: false", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("service/", text, StringComparison.Ordinal);
        Assert.DoesNotContain("docker.sock", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/run/user", text, StringComparison.Ordinal);
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptDeployment.Attach(template, Instance, "../other"));
    }

    [TestMethod]
    [DataRow("HVO_SCRIPT_COMPANION=", "HVO_SCRIPT_COMPANION=stale")]
    [DataRow("\"RW\":false", "\"RW\":true")]
    [DataRow("1001:1002", "0:0")]
    [DataRow("ALL", "NET_RAW")]
    [DataRow("no-new-privileges:true", "seccomp:unconfined")]
    [DataRow("\"CapAdd\":null", "\"CapAdd\":[\"SYS_ADMIN\"]")]
    [DataRow("\"Privileged\":false", "\"Privileged\":true")]
    [DataRow("hvo-script-ipc", "docker.sock")]
    [DataRow("/identity", "/other")]
    [DataRow("/app/data/raw", "/run/docker.sock")]
    [DataRow("/config/secrets", "/run/user/1000")]
    [DataRow("RW\":true", "RW\":false")]
    [DataRow("/client\"", "/service\"")]
    public void DockerInspectionRejectsChangedAttachmentOrPrivilege(string original, string replacement)
    {
        var digest = new string('A', 64);
        var paths = InstallationPaths.Create("/tmp/hvo-fixture", Instance, "stars");
        var json = $$$"""
            {"Config":{"User":"1001:1002","Env":["HVO_SCRIPT_COMPANION={{{Instance:N}}}/{{{digest}}}"]},
             "HostConfig":{"ReadonlyRootfs":true,"Privileged":false,"CapDrop":["ALL"],"CapAdd":null,
              "GroupAdd":null,"Devices":[],"SecurityOpt":["no-new-privileges:true"]},
             "Mounts":[
              {"Type":"bind","Destination":"/run/hvo-secrets","RW":false,"Source":"{{{paths.ConfigRoot}}}/secrets"},
              {"Type":"bind","Destination":"/app/cameraagent.deploy.json","RW":false,"Source":"{{{paths.ConfigRoot}}}/camera-module.json"},
              {"Type":"bind","Destination":"/app/catalog","RW":false,"Source":"{{{paths.CatalogRoot}}}"},
              {"Type":"bind","Destination":"/app/App_Data","RW":true,"Source":"{{{paths.StateRoot}}}/identity"},
              {"Type":"bind","Destination":"/app/DataProtection-Keys","RW":true,"Source":"{{{paths.StateRoot}}}/data-protection"},
              {"Type":"bind","Destination":"/app/data/provisioning","RW":true,"Source":"{{{paths.StateRoot}}}/provisioning"},
              {"Type":"bind","Destination":"/app/data/raw","RW":true,"Source":"{{{paths.StateRoot}}}/raw"},
              {"Type":"bind","Destination":"/app/data/archive","RW":true,"Source":"{{{paths.StateRoot}}}/archive"},
              {"Type":"bind","Destination":"/run/hvo-script-client","RW":false,"Source":"/var/lib/hvo-script/{{{Instance:N}}}/client"},
              {"Type":"bind","Destination":"/run/hvo-script-ipc","RW":false,"Source":"/var/lib/hvo-script/{{{Instance:N}}}/ipc"}]}
            """;
        var parsed = JsonSerializer.Deserialize<JsonElement>(json);
        ScriptDeployment.Verify(parsed, paths, digest, 1001, 1002);
        Assert.ThrowsExactly<InstallerException>(() => ScriptDeployment.Verify(parsed, paths, null, 1001, 1002));
        var changed = json.Replace(original, replacement, StringComparison.Ordinal);
        Assert.ThrowsExactly<InstallerException>(() => ScriptDeployment.Verify(
            JsonSerializer.Deserialize<JsonElement>(changed), paths, digest, 1001, 1002));
    }
}
