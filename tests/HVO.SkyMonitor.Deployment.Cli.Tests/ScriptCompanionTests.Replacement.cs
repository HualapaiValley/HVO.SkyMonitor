using System.Text;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    private static readonly string Digest = new('A', 64);
    private static readonly Guid FirstBoot = Guid.Parse("bcc9426a-f979-4516-9dd2-2d71dfd43502");

    private static InstallRequest Request(string? digest) => new()
    {
        AllowTestProductRoot = true,
        ProductRoot = "/tmp/hvo-script-fixture",
        InstanceId = Instance,
        FriendlyName = "VirtualSky",
        StorageLayout = CameraAgentStorageLayout.Silo,
        Release = "/tmp/release",
        ScriptCompanionSha256 = digest
    };

    private static ComposeRendering Render(string? digest)
    {
        var request = Request(digest);
        var paths = InstallationPaths.Create(request.ProductRoot, Instance, ProductionCatalog.DefaultCatalogId);
        var silo = new SiloComposeInputs(SiloImagePin.Platforms[0].ManifestDigest, "linux/amd64",
            SiloRuntimeProfile.DataRoot(paths), FirstBoot);
        return ComposeDeployment.Render(request, paths, Instance, Guid.Parse("996df18f-d146-4fb5-9ba4-60568d739447"),
            1001, 1001, "sha256:" + new string('b', 64), "hyg-v4.4-p4-s3-r1", "/private/owner",
            "verification-token", "lifecycle-token", false, null, silo: silo);
    }

    private static Dictionary<string, byte[]> Archive(string template, string environment) => new(StringComparer.Ordinal)
    {
        [ScriptReplacement.ComposeEntry] = Encoding.UTF8.GetBytes(template),
        [ScriptReplacement.EnvironmentEntry] = Encoding.UTF8.GetBytes(environment)
    };

    [TestMethod]
    public void InstallIdentityNeverAdoptsChangedOrWithdrawnCompanionOnRetry()
    {
        var original = Request(Digest);
        var retained = CameraAgentInstaller.ComputeRequestSha256(original, Instance);
        Assert.IsTrue(CameraAgentInstaller.RequestIdentityMatches(retained, Request(Digest), Instance));
        Assert.IsFalse(CameraAgentInstaller.RequestIdentityMatches(retained, Request(new string('B', 64)), Instance));
        Assert.IsFalse(CameraAgentInstaller.RequestIdentityMatches(retained, Request(null), Instance));
        Assert.IsFalse(CameraAgentInstaller.RequestIdentityMatches(retained, original, Guid.NewGuid()));
        var none = CameraAgentInstaller.ComputeRequestSha256(Request(null), Instance);
        Assert.IsFalse(CameraAgentInstaller.RequestIdentityMatches(none, original, Instance));
        Assert.ThrowsExactly<InstallUsageException>(() => (original with { Release = null }).Validate());
        Assert.ThrowsExactly<InstallUsageException>(() => (original with { ScriptCompanionSha256 = "../file" }).Validate());
    }

    [TestMethod]
    public void ReplacementRetainsDefaultCaptureSettingsPauseMountsAndAuthorizationByteForByte()
    {
        var standard = Render(null);
        var active = Render(Digest);
        Assert.IsNull(standard.Files.ScriptCompanionSha256);
        Assert.AreEqual(Digest, active.Files.ScriptCompanionSha256);
        Assert.AreEqual(standard.ConfigurationJson, active.ConfigurationJson);
        Assert.AreEqual(standard.EnvironmentText, active.EnvironmentText);
        Assert.AreEqual(standard.Settings.Count, active.Settings.Count);
        foreach (var (name, value) in standard.Settings) Assert.AreEqual(value, active.Settings[name]);
        Assert.AreEqual(FirstBoot.ToString("D"), active.Settings["CameraAgent__FirstBootPause__Id"]);
        Assert.IsNull(ScriptReplacement.Plan(Archive(standard.ComposeText, standard.EnvironmentText), Instance, null));

        var restored = ScriptDeployment.WithoutAttachment(active.ComposeText, Instance, Digest);
        Assert.AreEqual(standard.ComposeText, restored);
        Assert.DoesNotContain(Digest, restored, StringComparison.Ordinal);
        Assert.DoesNotContain(ScriptPackage.Root, restored, StringComparison.Ordinal);
        Assert.DoesNotContain("HVO_SCRIPT_COMPANION", restored, StringComparison.Ordinal);
        Assert.DoesNotContain("/run/hvo-script-", restored, StringComparison.Ordinal);
        Assert.DoesNotContain("registrations.json", active.ComposeText, StringComparison.Ordinal);
        Assert.DoesNotContain("/client/key", active.ComposeText, StringComparison.Ordinal);
        Assert.AreEqual(active.ComposeText, ScriptDeployment.Attach(restored, Instance, Digest));
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptDeployment.Attach(active.ComposeText, Instance, Digest));
    }

    [TestMethod]
    public void ReplacementRetriesOnlyTheAuthenticatedCopyAndNeverTouchesSiteStateOrArchive()
    {
        var active = Render(Digest);
        var standard = Render(null);
        var archived = Archive(active.ComposeText, active.EnvironmentText);
        var replacement = ScriptReplacement.Plan(archived, Instance, Digest);
        Assert.IsNotNull(replacement);
        var fixture = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(fixture.FullName, "config", "compose", "compose.yml");
            var environment = Path.Combine(fixture.FullName, "config", "compose", "instance.env");
            var history = Path.Combine(fixture.FullName, "history");
            var owner = Path.Combine(fixture.FullName, "owner-settings");
            SafeFileSystem.WriteTextAtomic(path, active.ComposeText);
            SafeFileSystem.WriteTextAtomic(environment, active.EnvironmentText);
            SafeFileSystem.WriteTextAtomic(history, "retained attempts");
            SafeFileSystem.WriteTextAtomic(owner, "retained authorization");
            var files = active.Files with { ComposeFile = path, EnvironmentFile = environment };
            ScriptReplacement.VerifyRetained(files, Instance, Digest);
            Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.VerifyRetained(files, Guid.NewGuid(), Digest));
            Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.VerifyRetained(files, Instance, new string('B', 64)));
            Assert.AreEqual(active.ComposeText, File.ReadAllText(path));
            replacement.Prepare(fixture.FullName, static (value, _) => value).Invoke();
            var after = NativeLinux.GetNodeIdentity(path);
            Assert.AreEqual(standard.ComposeText, File.ReadAllText(path));
            replacement.Prepare(fixture.FullName, static (value, _) => value).Invoke();
            Assert.AreEqual(after, NativeLinux.GetNodeIdentity(path), "A retry rewrote the completed replacement.");
            Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.VerifyRetained(files, Instance, Digest));
            Assert.AreEqual(active.EnvironmentText, File.ReadAllText(environment));
            Assert.AreEqual("retained attempts", File.ReadAllText(history));
            Assert.AreEqual("retained authorization", File.ReadAllText(owner));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(active.ComposeText), archived[ScriptReplacement.ComposeEntry]);

            var altered = active.ComposeText.Replace("/run/hvo-script-ipc", "/different", StringComparison.Ordinal);
            SafeFileSystem.WriteTextAtomic(path, altered);
            var before = NativeLinux.GetNodeIdentity(path);
            Assert.ThrowsExactly<InstallerException>(() => replacement.Prepare(fixture.FullName, static (value, _) => value).Invoke());
            Assert.AreEqual(before, NativeLinux.GetNodeIdentity(path));
            Assert.AreEqual(altered, File.ReadAllText(path));
            SafeFileSystem.WriteTextAtomic(path, active.ComposeText);
            SafeFileSystem.WriteTextAtomic(environment, active.EnvironmentText + "HVO_SCRIPT_COMPANION=foreign\n");
            Assert.ThrowsExactly<InstallerException>(() => replacement.Prepare(fixture.FullName, static (value, _) => value).Invoke());
            Assert.AreEqual(active.ComposeText, File.ReadAllText(path));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [TestMethod]
    public void RecoveryChecksBothRollbackFilesBeforeChangingEitherAndResumesPartialPublication()
    {
        var active = Render(Digest);
        var detached = Render(null);
        var archive = Archive(active.ComposeText, active.EnvironmentText);
        archive[ScriptReplacement.RollbackEntry] = Encoding.UTF8.GetBytes(active.ComposeText);
        Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(archive, Instance, Digest, hasPrevious: true));
        archive[ScriptReplacement.RollbackEnvironmentEntry] = Encoding.UTF8.GetBytes(active.EnvironmentText);
        Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(archive, Instance, Digest));
        var replacement = ScriptReplacement.Plan(archive, Instance, Digest, hasPrevious: true);
        Assert.IsNotNull(replacement);
        var fixture = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(fixture.FullName, "config", "compose", "compose.yml");
            var environment = Path.Combine(fixture.FullName, "config", "compose", "instance.env");
            var rollback = ScriptReplacement.RollbackFiles(fixture.FullName, active.Files);
            SafeFileSystem.WriteTextAtomic(path, active.ComposeText);
            SafeFileSystem.WriteTextAtomic(environment, active.EnvironmentText);
            SafeFileSystem.WriteTextAtomic(rollback.ComposeFile, active.ComposeText);
            SafeFileSystem.WriteTextAtomic(rollback.EnvironmentFile, active.EnvironmentText + "HVO_SCRIPT_COMPANION=stale\n");
            var before = NativeLinux.GetNodeIdentity(path);
            Assert.ThrowsExactly<InstallerException>(() => replacement.Prepare(fixture.FullName, Keep).Invoke());
            Assert.AreEqual(before, NativeLinux.GetNodeIdentity(path));
            Assert.AreEqual(active.ComposeText, File.ReadAllText(path));
            SafeFileSystem.WriteTextAtomic(rollback.EnvironmentFile, active.EnvironmentText);
            ScriptReplacement.VerifyRetained(rollback, Instance, Digest);
            SafeFileSystem.WriteTextAtomic(path, detached.ComposeText);
            var published = NativeLinux.GetNodeIdentity(path);
            replacement.Prepare(fixture.FullName, Keep).Invoke();
            Assert.AreEqual(published, NativeLinux.GetNodeIdentity(path));
            Assert.AreEqual(detached.ComposeText, File.ReadAllText(rollback.ComposeFile));
            Assert.AreEqual(active.EnvironmentText, File.ReadAllText(rollback.EnvironmentFile));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(active.ComposeText), archive[ScriptReplacement.RollbackEntry]);
        }
        finally { fixture.Delete(recursive: true); }

        static string Keep(string environment, bool _) => environment;
    }

    [TestMethod]
    public void ReplacementPreservesUnrelatedLookalikesButRejectsSwappedOrNestedMounts()
    {
        var standard = Render(null);
        var template = standard.ComposeText
            .Replace("    environment:\n", "    environment:\n      HVO_SCRIPT_COMPANION_SITE: preserved\n", StringComparison.Ordinal)
            .Replace("    volumes:\n", "    volumes:\n      - /var/lib/hvo-script-site:/run/hvo-script-client-notes:ro\n",
                StringComparison.Ordinal);
        var attached = ScriptDeployment.Attach(template, Instance, Digest);
        Assert.AreEqual(template, ScriptDeployment.WithoutAttachment(attached, Instance, Digest));
        Assert.AreEqual(template, ScriptDeployment.WithoutAttachment(template, Instance, null));
        Assert.Contains("HVO_SCRIPT_COMPANION_SITE: preserved", template, StringComparison.Ordinal);
        Assert.Contains("/var/lib/hvo-script-site:/run/hvo-script-client-notes:ro", template, StringComparison.Ordinal);
        var root = ScriptPackage.DirectoryFor(Instance);
        foreach (var malformed in new[]
        {
            attached.Replace("target: /run/hvo-script-client\n", "target: /run/hvo-script-client-notes\n", StringComparison.Ordinal),
            attached.Replace(root + "/ipc\n", root + "/ipc-site\n", StringComparison.Ordinal),
            attached.Replace(root + "/client\n", root + "/ipc\n", StringComparison.Ordinal),
            attached + "      - /site/cache:/run/hvo-script-ipc/cache:ro\n",
            attached + "      - " + root + "/client/key:/site/key:ro\n",
            attached + "      - /var/lib/hvo-script:/site:ro\n"
        })
        {
            Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(
                Archive(malformed, standard.EnvironmentText), Instance, Digest));
        }
    }

    [TestMethod]
    public void ForeignPartialOrConflictingArchiveIsRefusedBeforeAnyReplacementWrite()
    {
        var active = Render(Digest);
        var original = active.ComposeText;
        var environment = active.EnvironmentText;
        var archive = Archive(original, environment);
        Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(archive, Instance, null));
        Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(archive, Guid.NewGuid(), Digest));
        Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(archive, Instance, new string('B', 64)));
        Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(Archive(original, environment +
            "HVO_SCRIPT_COMPANION=foreign\n"), Instance, Digest));
        foreach (var altered in new[]
        {
            Render(null).ComposeText,
            original.Replace("HVO_SCRIPT_COMPANION", "REPLACED", StringComparison.Ordinal),
            original.Replace("create_host_path: false", "create_host_path: true", StringComparison.Ordinal),
            original.Replace("/run/hvo-script-client", "/run/not-client", StringComparison.Ordinal),
            original.Replace("/run/hvo-script-ipc", "/run/foreign", StringComparison.Ordinal),
            original.Replace("read_only: true", "read_only: false", StringComparison.Ordinal),
            original + "      HVO_SCRIPT_COMPANION: foreign\n",
            original + "      - /var/lib/hvo-script/other:/run/other:ro\n",
            original + original
        })
        {
            Assert.ThrowsExactly<InstallerException>(() => ScriptReplacement.Plan(Archive(altered, environment), Instance, Digest));
        }
    }
}
