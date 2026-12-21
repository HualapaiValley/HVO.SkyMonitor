using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Deployment;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

/// <summary>
/// The installer's configuration-default registry (Refs #1779). Each shipped generation still writes exactly what it
/// shipped, so the instances it installed are recognised; the newest entry is what the installer writes now, and a change
/// to that output without a new named entry fails here; each entry describes its change truthfully; no generation moves
/// the rig profile or schedule identity; and the CameraAgent image declares the generations whose adoption needs it.
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class CameraConfigurationDefaultsTests
{
    /// <summary>
    /// What to do when a frozen identity no longer matches: the installer recognises completed instances by these
    /// outputs, so a change to what it writes must be a new generation, not an edit of a shipped one.
    /// </summary>
    internal const string AddAGeneration =
        "CameraConfiguration.Generate changed what a shipped configuration-default generation writes. Instances installed " +
        "under it would no longer be recognised and their re-runs would be refused. Keep every shipped generation's output " +
        "unchanged: add a new named entry at the end of CameraConfigurationDefaults.Shipped, with an operator-facing " +
        "description of the change (and RequiresImageSupport if the CameraAgent image must support it), produce the new " +
        "output only for that generation, and freeze its hash in CameraConfigurationDefaultsTests.FrozenGenerations and its " +
        "output in tests/fixtures/installer-configuration-defaults.";

    /// <summary>
    /// Each shipped filesystem generation's frozen canonical identity with omitted lighting, oldest first.
    /// </summary>
    internal static readonly (string Id, string Sha256)[] FrozenGenerations =
    [
        // The value IlluminationModeTests froze before the cloud steps (Refs #1722) re-froze it, i.e. what every earlier installer wrote.
        ("installer-defaults-1", "0912c3133d740f00f91232d8fbed24a280b5e345f525268d560e00d36997dabd"),
        ("installer-defaults-2", "4b668bf691defcf0a5ce57f9e68adb9851d82110dae42e2e3b9812b9acd661a1"),
        ("installer-defaults-3", "eb284750a4ba6368eaef87bf8e2dfdb5f71aa25ba776cb1d2b3a9b519f601f2e"),
        ("installer-defaults-4", "c2ffaf2cfce3046430ccfb9c3f8b82cd34fab37d4442722b0046bf8f84aa6b92"),
        ("installer-defaults-5", "44115df51195122d87b18d42c8476c4a8a5782f071fede25df96c46175d12262"),
        ("installer-defaults-6", "8cf08536cf7a5dafc81df8db8f9057a6672be55da02b9cddd9f1192071563886")
    ];

    /// <summary>The canonical identity of the newest frozen filesystem generation.</summary>
    internal static string CurrentFrozenSha256 => FrozenGenerations[^1].Sha256;

    private static InstallRequest FrozenRequest => IlluminationModeTests.Request(null) with { StorageLayout = CameraAgentStorageLayout.Filesystem };

    /// <summary>The application identity the frozen fixtures were written for.</summary>
    internal static readonly Guid FixtureIdentity = Guid.Parse("5afd133a-ddd2-4d1a-975b-a957c29784a5");

    private static readonly Guid ApplicationIdentity = Guid.Parse("65c0dd43-6490-4f10-b972-0f68c79e45a8");

    private static readonly string?[] Lighting = [null, "LegacyScalarSolar", "SolarDriven", "ControlledNight"];

    [TestMethod]
    public void LatestDefaultsVersion_MatchesTheNewestShippedGeneration()
    {
        Assert.AreEqual(CameraConfigurationDefaultsVersion.LatestGeneration, CameraConfigurationDefaults.Shipped[^1].Number);
        Assert.AreEqual(CameraConfigurationDefaultsVersion.LatestId, CameraConfigurationDefaults.Current.Id);
    }

    [TestMethod]
    public void TheFrozenDefaultConfigurationHash_IsTheNewestRegistryEntry()
    {
        CollectionAssert.AreEqual(
            FrozenGenerations.Select(static generation => generation.Id).ToArray(),
            CameraConfigurationDefaults.Shipped.Select(static generation => generation.Id).ToArray(),
            "Every shipped generation, and only those, has a frozen identity, in order. " + AddAGeneration);
        Assert.AreSame(CameraConfigurationDefaults.Shipped[^1], CameraConfigurationDefaults.Current);
        Assert.AreEqual(FrozenGenerations[^1].Id, CameraConfigurationDefaults.Current.Id);

        // What the installer writes now is the newest entry's output, and that output is still the frozen one.
        var written = CameraConfiguration.Generate(FrozenRequest, ApplicationIdentity);
        Assert.AreEqual(CurrentFrozenSha256, written.Sha256, AddAGeneration);
        Assert.AreEqual(
            CameraConfigurationDefaults.Current.Generate(FrozenRequest, ApplicationIdentity),
            written);
        foreach (var (id, sha256) in FrozenGenerations)
        {
            var generation = CameraConfigurationDefaults.Shipped.Single(candidate => candidate.Id == id);
            Assert.AreEqual(sha256, generation.Generate(FrozenRequest, ApplicationIdentity).Sha256,
                $"{id}: {AddAGeneration}");
        }
    }

    [TestMethod]
    public void EveryShippedGeneration_StillWritesItsFrozenFixtureByteForByte()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "installer-configuration-defaults");
        CollectionAssert.AreEqual(
            CameraConfigurationDefaults.Shipped.Select(static generation => $"{generation.Id}.camera-module.json").ToArray(),
            Directory.EnumerateFiles(folder, "*.camera-module.json").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray(),
            "Every shipped generation, and only those, has a frozen fixture. " + AddAGeneration);
        foreach (var generation in CameraConfigurationDefaults.Shipped)
        {
            var fixture = File.ReadAllText(Path.Combine(folder, $"{generation.Id}.camera-module.json"));
            var request = generation.Number >= 3
                ? FrozenRequest with { StorageLayout = CameraAgentStorageLayout.Silo }
                : FrozenRequest;
            var written = generation.Generate(request, FixtureIdentity);

            Assert.AreEqual(fixture, written.Json + "\n", $"{generation.Id}: {AddAGeneration}");
            Assert.AreEqual(written.Sha256, CanonicalSha256(fixture));
            Assert.AreSame(generation, CameraConfigurationDefaults.Recognize(
                request, FixtureIdentity, CanonicalSha256(fixture), written.RigProfileSha256, written.ScheduleSha256)?.Generation);
        }
    }

    [TestMethod]
    public void TheCloudGeneration_IsDescribedExactlyAsItsPlanItemNamesIt()
    {
        var cloud = CameraConfigurationDefaults.Shipped.Single(static generation => generation.Id == "installer-defaults-2");

        Assert.AreEqual("pipeline: 11 → 13 steps (adds CloudAssessment, CloudPresentation)", cloud.Change);
        Assert.IsTrue(cloud.RequiresImageSupport, "the cloud steps need an image that includes the change of Refs #1777");
        Assert.IsNull(CameraConfigurationDefaults.Shipped[0].Change);
        Assert.IsFalse(CameraConfigurationDefaults.Shipped[0].RequiresImageSupport);
    }

    [TestMethod]
    public void ThePresentationGeneration_ShipsOnlyTheCurrentPresentationKinds()
    {
        var presentation = CameraConfigurationDefaults.Shipped[2];
        Assert.AreEqual("installer-defaults-3", presentation.Id);
        Assert.IsTrue(presentation.RequiresImageSupport);
        Assert.AreEqual("presentation: replaces the scene and environment layers with Scene Style and Frame Facts", presentation.Change);

        using var configuration = JsonDocument.Parse(presentation.Generate(IlluminationModeTests.Request(null), FixtureIdentity).Json);
        var kinds = configuration.RootElement.GetProperty("pipeline").GetProperty("steps").EnumerateArray()
            .Select(static step => step.GetProperty("type").GetString()).ToArray();
        CollectionAssert.Contains(kinds, "SceneStylePresentationLayerV1");
        CollectionAssert.Contains(kinds, "FrameFactsPresentationLayerV1");
        foreach (var retired in new[] { "ScenePresentationLayer", "EnvironmentPresentationLayer", "Annotation", "projected-annotation-v5" })
            CollectionAssert.DoesNotContain(kinds, retired);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void RegisteredStackAcceptsTheMigratedInstallerPipeline(int generation)
    {
        var request = new InstallRequest { FriendlyName = "Migrated Silo", StorageLayout = CameraAgentStorageLayout.Silo };
        var historical = CameraConfiguration.Generate(request, ApplicationIdentity, generation);
        var migrated = CameraAgentLifecycleManager.RecognizeMigratedPresentation(historical);
        var document = JsonNode.Parse(migrated.Json)!.AsObject();
        var pipeline = document["pipeline"]!;
        var steps = pipeline["steps"]!.AsArray();
        JsonNode? FindStep(string id) => steps.SingleOrDefault(step => step!["id"]!.GetValue<string>() == id);

        Assert.AreEqual("reject-enabled-dependent-v1", pipeline["dependencyPolicy"]!.GetValue<string>());
        Assert.AreEqual("SceneStylePresentationLayerV1", FindStep("ScenePresentation")!["type"]!.GetValue<string>());
        var facts = FindStep("EnvironmentPresentation")!;
        Assert.AreEqual("FrameFactsPresentationLayerV1", facts["type"]!.GetValue<string>());
        Assert.IsFalse(facts["options"]!.AsObject().ContainsKey("widthPixels"));
        Assert.IsFalse(facts["options"]!.AsObject().ContainsKey("heightPixels"));
        var cloud = FindStep("CloudPresentation");
        if (generation == 2)
        {
            Assert.IsNotNull(cloud);
            Assert.AreEqual("CloudPresentationLayer", cloud["type"]!.GetValue<string>());
            Assert.AreEqual(1936, cloud["options"]!["widthPixels"]!.GetValue<int>());
            Assert.AreEqual(1216, cloud["options"]!["heightPixels"]!.GetValue<int>());
            Assert.IsTrue(JsonNode.DeepEquals(new JsonArray("CloudAssessment"), cloud["dependsOn"]));
        }
        else
        {
            Assert.IsNull(cloud);
        }

        CameraConfiguration.ApplyRegisteredStack(document);

        var expected = CameraConfiguration.Generate(request with { StackPreset = CenteredExposureProfile.RegisteredStack },
            ApplicationIdentity, generation);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected.Json), document));
    }

    [TestMethod]
    public void RegisteredStackRefusesEditedMigratedPresentation()
    {
        var request = new InstallRequest { FriendlyName = "Migrated Silo", StorageLayout = CameraAgentStorageLayout.Silo };
        var historical = CameraConfiguration.Generate(request, ApplicationIdentity, 2);
        var migrated = CameraAgentLifecycleManager.RecognizeMigratedPresentation(historical);
        var document = JsonNode.Parse(migrated.Json)!.AsObject();
        var facts = document["pipeline"]!["steps"]!.AsArray()
            .Single(step => step!["id"]!.GetValue<string>() == "EnvironmentPresentation")!;
        facts["options"]!["topLeftTemplate"] = "Operator template";
        var before = document.DeepClone();

        var error = Assert.ThrowsExactly<InstallerException>(() => CameraConfiguration.ApplyRegisteredStack(document));

        Assert.IsTrue(error.IsRefusal);
        Assert.IsTrue(JsonNode.DeepEquals(before, document));
    }

    [TestMethod]
    public void TheDependencyPolicyGeneration_ChangesOnlyThePolicyAndRequiresImageSupport()
    {
        var presentation = CameraConfigurationDefaults.Shipped[2];
        var current = CameraConfigurationDefaults.Shipped[3];
        var historical = JsonNode.Parse(presentation.Generate(FrozenRequest, FixtureIdentity).Json)!;
        var configuration = JsonNode.Parse(current.Generate(FrozenRequest, FixtureIdentity).Json)!;

        Assert.AreEqual("installer-defaults-4", current.Id);
        Assert.IsTrue(current.RequiresImageSupport);
        Assert.AreEqual("processing graph: optional inputs can be disabled independently", current.Change);
        Assert.AreEqual("reject-enabled-dependent-v1", historical["pipeline"]!["dependencyPolicy"]!.GetValue<string>());
        Assert.AreEqual("reject-enabled-hard-dependent-v1", configuration["pipeline"]!["dependencyPolicy"]!.GetValue<string>());
        historical["pipeline"]!["dependencyPolicy"] = "reject-enabled-hard-dependent-v1";
        Assert.IsTrue(JsonNode.DeepEquals(historical, configuration));
    }

    [TestMethod]
    public void TheNightlyPreviewGenerationAddsAStillSourceWithoutChangingThePresentationPreview()
    {
        var request = FrozenRequest with { StorageLayout = CameraAgentStorageLayout.Silo };
        var previous = JsonNode.Parse(CameraConfigurationDefaults.Shipped[3].Generate(request, FixtureIdentity).Json)!;
        var current = JsonNode.Parse(CameraConfigurationDefaults.Shipped[4].Generate(request, FixtureIdentity).Json)!;
        var steps = current["pipeline"]!["steps"]!.AsArray();
        var preview = steps.Single(node => node?["id"]?.GetValue<string>() == "NightlyPreview")!;
        Assert.AreEqual("Preview", preview["type"]!.GetValue<string>());
        Assert.AreEqual("durable-local", preview["publication"]!["persistence"]!.GetValue<string>());
        Assert.AreEqual("$raw", preview["dependsOn"]!.AsArray().Single()!.GetValue<string>());
        Assert.IsNotNull(preview["options"]!["fixedTransfer"]);
        Assert.IsTrue(steps.Remove(preview));
        Assert.IsTrue(JsonNode.DeepEquals(previous, current));
    }

    /// <summary>A generation that describes a pipeline change describes the one its output makes.</summary>
    [TestMethod]
    public void EachPipelineChange_IsTheOneItsOutputMakes()
    {
        for (var index = 1; index < CameraConfigurationDefaults.Shipped.Count; index++)
        {
            var previous = CameraConfigurationDefaults.Shipped[index - 1];
            var generation = CameraConfigurationDefaults.Shipped[index];
            var before = StepIds(previous.Generate(IlluminationModeTests.Request(null), FixtureIdentity).Json);
            var after = StepIds(generation.Generate(IlluminationModeTests.Request(null), FixtureIdentity).Json);
            if (!generation.Change!.StartsWith("pipeline:", StringComparison.Ordinal))
            {
                CollectionAssert.AreEqual(before, after, $"{generation.Id} changes the pipeline but does not say so");
                continue;
            }
            var added = after.Except(before).ToArray();
            var removed = before.Except(after).ToArray();
            var changes = new List<string>();
            if (added.Length > 0) changes.Add($"adds {string.Join(", ", added)}");
            if (removed.Length > 0) changes.Add($"removes {string.Join(", ", removed)}");
            Assert.AreEqual($"pipeline: {before.Length} → {after.Length} steps ({string.Join("; ", changes)})", generation.Change);
        }
    }

    [TestMethod]
    public void NoGeneration_MovesTheRigProfileOrScheduleIdentity_AndEachChangesTheConfiguration()
    {
        foreach (var mode in Lighting)
        {
            var request = IlluminationModeTests.Request(mode);
            var outputs = CameraConfigurationDefaults.Shipped.Select(generation => generation.Generate(request, ApplicationIdentity)).ToArray();
            foreach (var output in outputs)
            {
                Assert.AreEqual(outputs[0].RigProfileSha256, output.RigProfileSha256);
                Assert.AreEqual(outputs[0].ScheduleSha256, output.ScheduleSha256);
                Assert.AreEqual(outputs[0].RigProfileName, output.RigProfileName);
                Assert.AreEqual(outputs[0].RigProfileVersion, output.RigProfileVersion);
                Assert.AreEqual(outputs[0].ScheduleSchemaVersion, output.ScheduleSchemaVersion);
                Assert.AreEqual(outputs[0].ScheduleState, output.ScheduleState);
            }
            Assert.AreEqual(outputs.Length, outputs.Select(static output => output.Sha256).Distinct(StringComparer.Ordinal).Count(),
                "a generation that writes what an earlier one wrote is not a change");
        }
    }

    [TestMethod]
    public void Recognize_NamesTheGenerationAndLightingOfEveryShippedIdentity()
    {
        foreach (var generation in CameraConfigurationDefaults.Shipped)
        {
            foreach (var mode in Lighting)
            {
                var written = generation.Generate(IlluminationModeTests.Request(mode), ApplicationIdentity);
                // The lighting asked for now does not decide: the configuration records the installed lighting.
                foreach (var asked in Lighting)
                {
                    var recognized = CameraConfigurationDefaults.Recognize(
                        IlluminationModeTests.Request(asked), ApplicationIdentity, written.Sha256, written.RigProfileSha256, written.ScheduleSha256);

                    Assert.IsNotNull(recognized, $"{generation.Id} / {mode ?? "omitted"}");
                    Assert.AreSame(generation, recognized.Generation);
                    Assert.AreEqual(mode, recognized.IlluminationMode);
                    Assert.AreEqual(written, recognized.Configuration);
                }
            }
        }
    }

    [TestMethod]
    public void Recognize_DoesNotRecognizeAnIdentityNoGenerationWritesForTheseAnswers()
    {
        var written = CameraConfigurationDefaults.Current.Generate(IlluminationModeTests.Request(null), ApplicationIdentity);
        var edited = JsonNode.Parse(written.Json)!.AsObject();
        edited["module"]!["options"]!["seed"] = 2026;
        var editedSha256 = CanonicalSha256(edited.ToJsonString());

        // An edited configuration, another instance's configuration, and a recorded rig or schedule identity that
        // no generation writes are each unknown.
        Assert.IsNull(CameraConfigurationDefaults.Recognize(
            IlluminationModeTests.Request(null), ApplicationIdentity, editedSha256, written.RigProfileSha256, written.ScheduleSha256));
        Assert.IsNull(CameraConfigurationDefaults.Recognize(
            IlluminationModeTests.Request(null), Guid.NewGuid(), written.Sha256, written.RigProfileSha256, written.ScheduleSha256));
        Assert.IsNull(CameraConfigurationDefaults.Recognize(
            IlluminationModeTests.Request(null), ApplicationIdentity, written.Sha256, new string('0', 64), written.ScheduleSha256));
        Assert.IsNull(CameraConfigurationDefaults.Recognize(
            IlluminationModeTests.Request(null), ApplicationIdentity, written.Sha256, written.RigProfileSha256, new string('0', 64)));
    }

    /// <summary>Whitespace and property order are not a configuration change: the canonical identity ignores them.</summary>
    [TestMethod]
    public void Reformatting_KeepsTheCanonicalIdentity()
    {
        var written = CameraConfigurationDefaults.Current.Generate(IlluminationModeTests.Request(null), ApplicationIdentity);
        var compact = JsonNode.Parse(written.Json)!.ToJsonString();
        var reordered = new JsonObject(JsonNode.Parse(written.Json)!.AsObject().Reverse()
            .Select(static property => KeyValuePair.Create(property.Key, property.Value?.DeepClone()))).ToJsonString();

        Assert.AreNotEqual(written.Json, compact);
        Assert.AreEqual(written.Sha256, CanonicalSha256(compact));
        Assert.AreEqual(written.Sha256, CanonicalSha256(reordered));
    }

    [TestMethod]
    public void Use_RefusesARegistryThatIsNotNumberedInOrderOrDoesNotDescribeItsChanges()
    {
        var first = CameraConfigurationDefaults.Shipped[0];
        var second = CameraConfigurationDefaults.Shipped[1];

        Assert.ThrowsExactly<ArgumentException>(() => CameraConfigurationDefaults.Use([]));
        Assert.ThrowsExactly<ArgumentException>(() => CameraConfigurationDefaults.Use([second]));
        Assert.ThrowsExactly<ArgumentException>(() => CameraConfigurationDefaults.Use([first, second with { Change = " " }]));
        Assert.ThrowsExactly<ArgumentException>(() => CameraConfigurationDefaults.Use([first with { Change = "x" }, second]));
        Assert.ThrowsExactly<ArgumentException>(() => CameraConfigurationDefaults.Use([first, second, second]));
        CameraConfigurationDefaults.Validate(CameraConfigurationDefaults.Shipped);
        Assert.AreSame(CameraConfigurationDefaults.Shipped, CameraConfigurationDefaults.Known);
    }

    [TestMethod]
    public async Task Use_ReplacesTheRegistryOnlyForTheCallingFlowAndOnlyUntilDisposed()
    {
        static async Task<string> UnderTheFirstGenerationAsync()
        {
            using var scope = CameraConfigurationDefaults.Use([CameraConfigurationDefaults.Shipped[0]]);
            await Task.Yield();
            return CameraConfiguration.Generate(FrozenRequest, ApplicationIdentity).Sha256;
        }

        Assert.AreEqual(FrozenGenerations[0].Sha256, await UnderTheFirstGenerationAsync());
        // The replacement never leaks back into the flow that called it, nor outlives its scope.
        Assert.AreSame(CameraConfigurationDefaults.Shipped, CameraConfigurationDefaults.Known);
        using (CameraConfigurationDefaults.Use([CameraConfigurationDefaults.Shipped[0]]))
        {
            Assert.AreEqual("installer-defaults-1", CameraConfigurationDefaults.Current.Id);
        }
        Assert.AreSame(CameraConfigurationDefaults.Shipped, CameraConfigurationDefaults.Known);
        Assert.AreEqual(CurrentFrozenSha256, CameraConfiguration.Generate(FrozenRequest, ApplicationIdentity).Sha256);
    }

    [TestMethod]
    [DataRow("installer-defaults-6", 6)]
    [DataRow("installer-defaults-5", 5)]
    [DataRow("installer-defaults-4", 4)]
    [DataRow("installer-defaults-3", 3)]
    [DataRow("installer-defaults-2", 2)]
    [DataRow("installer-defaults-1", 1)]
    [DataRow("installer-defaults-10", 10)]
    [DataRow("installer-defaults-02", 0)]
    [DataRow("installer-defaults-0", 0)]
    [DataRow("installer-defaults-", 0)]
    [DataRow("installer-defaults--2", 0)]
    [DataRow("installer-defaults-+2", 0)]
    [DataRow("installer-defaults-2 ", 0)]
    [DataRow("Installer-defaults-2", 0)]
    [DataRow("2", 0)]
    [DataRow("", 0)]
    [DataRow(null, 0)]
    public void DeclaredByImage_ReadsOnlyAGenerationName(string? label, int expected)
        => Assert.AreEqual(expected, CameraConfigurationDefaults.DeclaredByImage(label));

    [TestMethod]
    public void RequiredImageGeneration_IsTheNewestAdoptedGenerationThatNeedsTheImage()
    {
        var shipped = CameraConfigurationDefaults.Shipped;
        var later = new CameraConfigurationGeneration(5, "test-only change", false, shipped[3].Generate);

        Assert.AreEqual(0, CameraConfigurationDefaults.RequiredImageGeneration([]));
        Assert.AreEqual(2, CameraConfigurationDefaults.RequiredImageGeneration([shipped[1]]));
        Assert.AreEqual(2, CameraConfigurationDefaults.RequiredImageGeneration([shipped[1], later]));
        Assert.AreEqual(0, CameraConfigurationDefaults.RequiredImageGeneration([later]));
        Assert.AreEqual(3, CameraConfigurationDefaults.RequiredImageGeneration([shipped[1], shipped[2], later]));
        Assert.AreEqual(4, CameraConfigurationDefaults.RequiredImageGeneration([shipped[1], shipped[2], shipped[3], later]));
        Assert.AreEqual(5, CameraConfigurationDefaults.RequiredImageGeneration([shipped[3], later with { RequiresImageSupport = true }]));
        Assert.AreEqual(
            "pipeline: 11 → 13 steps (adds CloudAssessment, CloudPresentation); test-only change",
            CameraConfigurationDefaults.Describe([shipped[1], later]));
        CollectionAssert.AreEqual(shipped.Skip(1).ToArray(), CameraConfigurationDefaults.AdoptedAfter(shipped[0]).ToArray());
        CollectionAssert.AreEqual(shipped.Skip(2).ToArray(), CameraConfigurationDefaults.AdoptedAfter(shipped[1]).ToArray());
        CollectionAssert.AreEqual(shipped.Skip(3).ToArray(), CameraConfigurationDefaults.AdoptedAfter(shipped[2]).ToArray());
        CollectionAssert.AreEqual(shipped.Skip(4).ToArray(), CameraConfigurationDefaults.AdoptedAfter(shipped[3]).ToArray());
        CollectionAssert.AreEqual(new[] { shipped[5] }, CameraConfigurationDefaults.AdoptedAfter(shipped[4]).ToArray());
        Assert.AreEqual(6, CameraConfigurationDefaults.RequiredImageGeneration(CameraConfigurationDefaults.AdoptedAfter(shipped[4])));
        Assert.IsEmpty(CameraConfigurationDefaults.AdoptedAfter(shipped[5]));
    }

    /// <summary>
    /// The CameraAgent image declares the newest generation it runs, which must cover every generation whose adoption
    /// needs the image and must not claim one this installer does not know.
    /// </summary>
    [TestMethod]
    public void TheCameraAgentImage_DeclaresEveryGenerationWhoseAdoptionNeedsIt()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HVO.SkyMonitor.v9.slnx")))
            directory = directory.Parent;
        var dockerfile = File.ReadAllText(Path.Combine(
            directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found."),
            "src", "HVO.SkyMonitor.CameraAgent", "Dockerfile"));
        var declared = Regex.Matches(
                dockerfile, "^\\s*(?:LABEL\\s+)?io\\.hvo\\.skymonitor\\.configuration-defaults=\"([^\"]*)\"",
                RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5))
            .Select(static match => match.Groups[1].Value)
            .ToArray();

        Assert.HasCount(1, declared, "the CameraAgent image declares io.hvo.skymonitor.configuration-defaults once");
        var number = CameraConfigurationDefaults.DeclaredByImage(declared[0]);
        Assert.IsGreaterThanOrEqualTo(CameraConfigurationDefaults.RequiredImageGeneration(CameraConfigurationDefaults.Shipped), number,
            "the image must declare every generation whose adoption needs it");
        Assert.IsLessThanOrEqualTo(CameraConfigurationDefaults.Current.Number, number,
            "the image must not declare a generation this installer does not know");
    }

    internal static string[] StepIds(string configurationJson)
    {
        using var document = JsonDocument.Parse(configurationJson);
        return [.. document.RootElement.GetProperty("pipeline").GetProperty("steps").EnumerateArray()
            .Select(static step => step.GetProperty("id").GetString()!)];
    }

    /// <summary>The canonical identity of <paramref name="json"/>, as the installer and CameraAgent compute it.</summary>
    internal static string CanonicalSha256(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Convert.ToHexStringLower(Convert.FromHexString(CaptureContractJson.ComputeCanonicalJsonSha256(document.RootElement)));
    }
}
